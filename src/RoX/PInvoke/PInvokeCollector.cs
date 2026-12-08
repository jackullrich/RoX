using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace RoX.PInvoke
{
    internal sealed class PInvokeParam
    {
        public string TypeDisplay { get; init; } = "";
        public string Name { get; init; } = "";
        public RefKind RefKind { get; init; }
        public string? MarshalAsAttribute { get; init; }
    }

    internal sealed class CollectedPInvoke
    {
        public DocumentId DocumentId { get; set; } = null!;
        public int SpanStart { get; init; }
        public int SpanEnd { get; init; }

        // DllImport attribute data
        public string DllName { get; init; } = "";
        public string EntryPoint { get; init; } = "";
        public System.Runtime.InteropServices.CallingConvention CallingConvention { get; init; }
            = System.Runtime.InteropServices.CallingConvention.Winapi;
        public System.Runtime.InteropServices.CharSet CharSet { get; init; }
            = System.Runtime.InteropServices.CharSet.None;
        public bool SetLastError { get; init; }
        public bool ExactSpelling { get; init; }

        // Method signature
        public string OriginalMethodName { get; init; } = "";
        public string ReturnTypeDisplay { get; init; } = "";
        public string? ReturnMarshalAsAttribute { get; init; }
        public bool ReturnsVoid { get; init; }
        public List<PInvokeParam> Parameters { get; init; } = new();
        public string ContainingTypeDisplay { get; init; } = "";

        /// <summary>
        /// Whether the signature names a pointer type. The generated delegate and
        /// wrapper repeat the signature in another class, where it needs its own
        /// <c>unsafe</c> modifier.
        /// </summary>
        public bool UsesPointers { get; init; }

        // Computed
        public bool IsKernel32 => DllName.Equals("kernel32", System.StringComparison.OrdinalIgnoreCase)
                               || DllName.Equals("kernel32.dll", System.StringComparison.OrdinalIgnoreCase);

        // Assigned in Phase 2
        public string DelegateTypeName { get; set; } = "";
        public string CachedFieldName { get; set; } = "";
        public string WrapperMethodName { get; set; } = "";

        /// <summary>
        /// Unique key for deduplication. ABI and marshaling metadata are part of
        /// a native signature even when the managed parameter types are identical.
        /// </summary>
        public string UniqueKey =>
            $"{DllName}::{EntryPoint}|cc={CallingConvention}|cs={CharSet}|sle={SetLastError}|exact={ExactSpelling}"
            + $"({string.Join(",", Parameters.Select(p => $"{p.RefKind}{p.TypeDisplay}:{p.MarshalAsAttribute}"))})"
            + $"->{ReturnTypeDisplay}:{ReturnMarshalAsAttribute}";
    }

    internal sealed class PInvokeCollector : CSharpSyntaxWalker
    {
        private readonly SemanticModel _model;
        private readonly DocumentId? _documentId;
        private readonly ObfuscationTargetPolicy? _targetPolicy;

        private static readonly SymbolDisplayFormat QualifiedFormat = new(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.ExpandNullable);

        public List<CollectedPInvoke> Collected { get; } = new();

        public PInvokeCollector(SemanticModel model)
            : this(model, documentId: null, targetPolicy: null)
        {
        }

        internal PInvokeCollector(
            SemanticModel model,
            DocumentId? documentId,
            ObfuscationTargetPolicy? targetPolicy)
        {
            _model = model;
            _documentId = documentId;
            _targetPolicy = targetPolicy;
        }

        public override void VisitMethodDeclaration(MethodDeclarationSyntax node)
        {
            base.VisitMethodDeclaration(node);

            // Must be static extern with [DllImport]
            if (!node.Modifiers.Any(SyntaxKind.ExternKeyword))
                return;
            if (!node.Modifiers.Any(SyntaxKind.StaticKeyword))
                return;

            var symbol = _model.GetDeclaredSymbol(node);
            if (symbol == null)
                return;

            // Find DllImportAttribute
            var dllImportAttr = symbol.GetAttributes()
                .FirstOrDefault(a => a.AttributeClass?.Name == "DllImportAttribute");
            if (dllImportAttr == null)
                return;

            if (_targetPolicy != null
                && !_targetPolicy.IsSelected(
                    _documentId,
                    symbol,
                    featureCliName: "pinvoke",
                    enabledByDefault: true))
            {
                return;
            }

            // Extract DLL name (first constructor argument)
            if (dllImportAttr.ConstructorArguments.Length == 0)
                return;
            var dllName = dllImportAttr.ConstructorArguments[0].Value as string;
            if (string.IsNullOrEmpty(dllName))
                return;

            // Extract named arguments
            var namedArgs = dllImportAttr.NamedArguments.ToDictionary(na => na.Key, na => na.Value);

            var entryPoint = symbol.Name; // default
            if (namedArgs.TryGetValue("EntryPoint", out var ep) && ep.Value is string epStr)
                entryPoint = epStr;

            var callingConvention = System.Runtime.InteropServices.CallingConvention.Winapi;
            if (namedArgs.TryGetValue("CallingConvention", out var cc) && cc.Value is int ccVal)
                callingConvention = (System.Runtime.InteropServices.CallingConvention)ccVal;

            // Skip VarArgs — can't represent with delegates
            if (callingConvention == System.Runtime.InteropServices.CallingConvention.FastCall)
            { /* allow but unusual */ }

            var charSet = System.Runtime.InteropServices.CharSet.None;
            if (namedArgs.TryGetValue("CharSet", out var cs) && cs.Value is int csVal)
                charSet = (System.Runtime.InteropServices.CharSet)csVal;

            var setLastError = false;
            if (namedArgs.TryGetValue("SetLastError", out var sle) && sle.Value is bool sleVal)
                setLastError = sleVal;

            var exactSpelling = false;
            if (namedArgs.TryGetValue("ExactSpelling", out var es) && es.Value is bool esVal)
                exactSpelling = esVal;

            // The resolver is emitted at namespace scope, so every signature type
            // must be referenceable from there (including nested containing types).
            if (!IsUsableSignatureType(symbol.ReturnType))
                return;

            var returnType = symbol.ReturnsVoid
                ? "void"
                : FormatSignatureType(symbol.ReturnType);

            string? returnMarshalAs = null;
            var returnMarshalAttr = symbol.GetReturnTypeAttributes()
                .FirstOrDefault(a => a.AttributeClass?.Name == "MarshalAsAttribute");
            if (returnMarshalAttr != null)
                returnMarshalAs = ExtractMarshalAsText(returnMarshalAttr, isReturn: true);

            // Collect parameters
            var parameters = new List<PInvokeParam>();
            foreach (var p in symbol.Parameters)
            {
                if (!IsUsableSignatureType(p.Type))
                    return;

                // Extract [MarshalAs] attribute if present
                string? marshalAs = null;
                var marshalAttr = p.GetAttributes()
                    .FirstOrDefault(a => a.AttributeClass?.Name == "MarshalAsAttribute");
                if (marshalAttr != null)
                {
                    marshalAs = ExtractMarshalAsText(marshalAttr, isReturn: false);
                }

                parameters.Add(new PInvokeParam
                {
                    TypeDisplay = FormatSignatureType(p.Type),
                    Name = p.Name,
                    RefKind = p.RefKind,
                    MarshalAsAttribute = marshalAs
                });
            }

            var containingType = symbol.ContainingType.ToDisplayString(QualifiedFormat);

            Collected.Add(new CollectedPInvoke
            {
                // DocumentId is set by the orchestrator after collection
                SpanStart = node.SpanStart,
                SpanEnd = node.Span.End,
                DllName = dllName,
                EntryPoint = entryPoint,
                CallingConvention = callingConvention,
                CharSet = charSet,
                SetLastError = setLastError,
                ExactSpelling = exactSpelling,
                OriginalMethodName = symbol.Name,
                ReturnTypeDisplay = returnType,
                ReturnMarshalAsAttribute = returnMarshalAs,
                ReturnsVoid = symbol.ReturnsVoid,
                Parameters = parameters,
                ContainingTypeDisplay = containingType,
                UsesPointers = ContainsPointer(symbol.ReturnType)
                    || symbol.Parameters.Any(parameter => ContainsPointer(parameter.Type))
            });
        }

        /// <summary>
        /// Formats a signature type. The qualified format spells the target of
        /// <c>void*</c> as <c>global::System.Void</c>, which C# rejects (CS0673).
        /// </summary>
        private static string FormatSignatureType(ITypeSymbol type)
        {
            return type switch
            {
                IPointerTypeSymbol pointer => FormatSignatureType(pointer.PointedAtType) + "*",
                IArrayTypeSymbol { IsSZArray: true, ElementType: IPointerTypeSymbol } array
                    => FormatSignatureType(array.ElementType) + "[]",
                { SpecialType: SpecialType.System_Void } => "void",
                _ => type.ToDisplayString(QualifiedFormat),
            };
        }

        private static bool ContainsPointer(ITypeSymbol type)
        {
            return type switch
            {
                IPointerTypeSymbol => true,
                IFunctionPointerTypeSymbol => true,
                IArrayTypeSymbol array => ContainsPointer(array.ElementType),
                _ => false,
            };
        }

        private static bool IsUsableSignatureType(ITypeSymbol type)
        {
            return type switch
            {
                IArrayTypeSymbol array => IsUsableSignatureType(array.ElementType),
                IPointerTypeSymbol pointer => IsUsableSignatureType(pointer.PointedAtType),
                IFunctionPointerTypeSymbol => false,
                IDynamicTypeSymbol => false,
                ITypeParameterSymbol => false,
                INamedTypeSymbol named => IsUsableNamedType(named),
                _ => type.TypeKind != TypeKind.Error,
            };
        }

        private static bool IsUsableNamedType(INamedTypeSymbol type)
        {
            if (type.IsAnonymousType || type.TypeKind == TypeKind.Error)
                return false;

            if (type.TypeArguments.Any(argument => !IsUsableSignatureType(argument)))
                return false;

            for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
            {
                if (current.DeclaredAccessibility is not (
                    Accessibility.Public
                    or Accessibility.Internal
                    or Accessibility.ProtectedOrInternal
                    or Accessibility.NotApplicable))
                {
                    return false;
                }
            }

            return true;
        }

        private static string ExtractMarshalAsText(AttributeData attr, bool isReturn)
        {
            var target = isReturn ? "return: " : string.Empty;

            if (attr.ConstructorArguments.Length == 0)
                return $"[{target}global::System.Runtime.InteropServices.MarshalAs(global::System.Runtime.InteropServices.UnmanagedType.I4)]";

            var parts = new List<string>
            {
                FormatTypedConstant(attr.ConstructorArguments[0])
            };

            foreach (var na in attr.NamedArguments)
                parts.Add($"{na.Key} = {FormatTypedConstant(na.Value)}");

            return $"[{target}global::System.Runtime.InteropServices.MarshalAs({string.Join(", ", parts)})]";
        }

        private static string FormatTypedConstant(TypedConstant constant)
        {
            if (constant.IsNull)
                return "null";

            if (constant.Kind == TypedConstantKind.Array)
            {
                return "new[] { "
                    + string.Join(", ", constant.Values.Select(FormatTypedConstant))
                    + " }";
            }

            if (constant.Kind == TypedConstantKind.Type && constant.Value is ITypeSymbol typeSymbol)
                return $"typeof({typeSymbol.ToDisplayString(QualifiedFormat)})";

            if (constant.Kind == TypedConstantKind.Enum && constant.Type != null)
            {
                var numericValue = System.Convert.ToInt64(constant.Value, CultureInfo.InvariantCulture);
                var enumType = constant.Type.ToDisplayString();
                string? memberName = enumType switch
                {
                    "System.Runtime.InteropServices.UnmanagedType" =>
                        System.Enum.GetName(
                            typeof(System.Runtime.InteropServices.UnmanagedType),
                            System.Convert.ToInt32(constant.Value, CultureInfo.InvariantCulture)),
                    "System.Runtime.InteropServices.VarEnum" =>
                        System.Enum.GetName(
                            typeof(System.Runtime.InteropServices.VarEnum),
                            System.Convert.ToInt32(constant.Value, CultureInfo.InvariantCulture)),
                    _ => null,
                };

                var qualifiedType = constant.Type.ToDisplayString(QualifiedFormat);
                return memberName != null
                    ? $"{qualifiedType}.{memberName}"
                    : $"({qualifiedType}){numericValue.ToString(CultureInfo.InvariantCulture)}";
            }

            return constant.Value switch
            {
                string value => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, quote: true),
                char value => Microsoft.CodeAnalysis.CSharp.SymbolDisplay.FormatLiteral(value, quote: true),
                bool value => value ? "true" : "false",
                float value => value.ToString("R", CultureInfo.InvariantCulture) + "F",
                double value => value.ToString("R", CultureInfo.InvariantCulture) + "D",
                decimal value => value.ToString(CultureInfo.InvariantCulture) + "M",
                uint value => value.ToString(CultureInfo.InvariantCulture) + "U",
                long value => value.ToString(CultureInfo.InvariantCulture) + "L",
                ulong value => value.ToString(CultureInfo.InvariantCulture) + "UL",
                System.IFormattable value => value.ToString(null, CultureInfo.InvariantCulture),
                _ => throw new System.InvalidOperationException(
                    $"Unsupported MarshalAs attribute value: {constant.Value}"),
            };
        }
    }
}
