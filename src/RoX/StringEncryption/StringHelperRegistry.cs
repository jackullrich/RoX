using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace RoX.StringEncryption
{
    internal enum CompareProxyMode
    {
        BinaryEquals,
        BinaryNotEquals,
        InstanceEquals,
        LiteralEquals
    }

    internal sealed class SinkProxyTarget
    {
        public string ContainingTypeDisplay { get; init; } = "";
        public string MethodName { get; init; } = "";
        public string ReturnTypeDisplay { get; init; } = "void";
        public bool ReturnsVoid { get; init; }
        public bool IsStatic { get; init; }
        public int LiteralParameterIndex { get; init; }
        public List<string> ParameterTypeDisplays { get; init; } = new();
    }

    internal sealed class StringHelperSlot
    {
        public int Id { get; init; }
        public string MethodName { get; init; } = "";
        public string NestedClassName { get; init; } = "";
        public StringShapePlan Plan { get; init; }
        public byte[] EncryptedPayload { get; init; } = Array.Empty<byte>();
        public byte[] MaskedKey { get; init; } = Array.Empty<byte>();
        public uint FeedbackSeed { get; init; }
        public uint ConstantMask { get; init; }
        public uint SaltA { get; init; }
        public uint SaltB { get; init; }
        public uint PreA { get; init; }
        public uint PreB { get; init; }
        public uint PostA { get; init; }
        public uint PostB { get; init; }
        public CompareProxyMode CompareMode { get; init; }
        public SinkProxyTarget? SinkTarget { get; init; }
    }

    internal sealed class StringRewriteScope
    {
        public int Id { get; }
        public ContextShape Shape { get; }
        public string AName { get; }
        public string BName { get; }
        public string CtxName { get; }
        public uint InitialA { get; }
        public uint InitialB { get; }
        public uint A { get; set; }
        public uint B { get; set; }
        public bool Used { get; set; }

        public StringRewriteScope(int id, ContextShape shape, uint a, uint b)
        {
            Id = id;
            Shape = shape;
            InitialA = a;
            InitialB = b;
            A = a;
            B = b;
            AName = "__rox_sa" + id.ToString(CultureInfo.InvariantCulture);
            BName = "__rox_sb" + id.ToString(CultureInfo.InvariantCulture);
            CtxName = "__rox_sc" + id.ToString(CultureInfo.InvariantCulture);
        }

        public IReadOnlyList<StatementSyntax> BuildDeclarations(string helperClassName)
        {
            if (Shape == ContextShape.Struct)
            {
                var text = "global::" + helperClassName + ".Ctx " + CtxName
                    + " = global::" + helperClassName + ".C(" + Hex(InitialA) + ", " + Hex(InitialB) + ");";
                return new[] { ParseDeclaration(text) };
            }

            return new[]
            {
                ParseDeclaration("uint " + AName + " = " + Hex(InitialA) + ";"),
                ParseDeclaration("uint " + BName + " = " + Hex(InitialB) + ";")
            };
        }

        private static StatementSyntax ParseDeclaration(string text)
        {
            // The following source statement can own leading conditional directives.
            // Keep generated state declarations on complete lines so a directive never
            // becomes attached to the declaration's semicolon.
            return ((StatementSyntax)SyntaxFactory.ParseStatement(text))
                .WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed);
        }

        public string BuildRefArguments()
        {
            return Shape == ContextShape.Struct
                ? "ref " + CtxName
                : "ref " + AName + ", ref " + BName;
        }

        private static string Hex(uint value)
        {
            return "0x" + value.ToString("X8", CultureInfo.InvariantCulture) + "u";
        }
    }

    internal sealed class StringHelperRegistry
    {
        private static readonly SymbolDisplayFormat QualifiedFormat = new(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.ExpandNullable);

        private readonly List<StringHelperSlot> _slots = new();
        private readonly Dictionary<string, int> _sinkTemplateIds = new(StringComparer.Ordinal);
        private readonly CipherPipeline[] _families;
        private readonly StringEncryptionOptions _options;
        private readonly int _tokenMask;
        private int _nextSlotId;
        private int _nextScopeId;

        public string ClassName { get; }
        public IReadOnlyList<StringHelperSlot> Slots => _slots;

        public StringHelperRegistry(StringEncryptionOptions options)
        {
            _options = options;
            _tokenMask = options.Profile == StringEncryptionProfile.Pooled ? RNG.NextInt32(1, int.MaxValue) : 0;
            ClassName = "RoX" + RNG.NextString(14);
            _families = Enumerable.Range(0, 4)
                .Select(_ => CipherPipeline.Generate())
                .ToArray();
        }

        public StringRewriteScope CreateScope()
        {
            var id = _nextScopeId++;
            var shape = id % 2 == 0 ? ContextShape.TwoLocals : ContextShape.Struct;
            return new StringRewriteScope(id, shape, RNG.NextUInt32(), RNG.NextUInt32());
        }

        public ExpressionSyntax BuildStringExpression(string plainText, StringRewriteScope? scope, bool forceDirect = false)
        {
            var useState = !forceDirect
                && scope != null
                && RNG.Roll(_options.StateProbability);

            var slot = CreateReturnSlot(plainText, useState ? scope : null);
            return ParseExpression(BuildInvocationText(slot, useState ? scope : null));
        }

        public ExpressionSyntax BuildCharExpression(string plainText, StringRewriteScope? scope, bool forceDirect = false)
        {
            var expression = BuildStringExpression(plainText, scope, forceDirect);
            return SyntaxFactory.ElementAccessExpression(
                expression,
                SyntaxFactory.BracketedArgumentList(
                    SyntaxFactory.SingletonSeparatedList(
                        SyntaxFactory.Argument(
                            SyntaxFactory.LiteralExpression(
                                SyntaxKind.NumericLiteralExpression,
                                SyntaxFactory.Literal(0))))));
        }

        public InvocationExpressionSyntax BuildStringFormatInvocation(
            string formatString,
            IReadOnlyList<ExpressionSyntax> arguments,
            StringRewriteScope? scope)
        {
            var allArgs = new List<ArgumentSyntax>
            {
                SyntaxFactory.Argument(BuildStringExpression(formatString, scope))
            };
            allArgs.AddRange(arguments.Select(SyntaxFactory.Argument));

            return SyntaxFactory.InvocationExpression(
                SyntaxFactory.MemberAccessExpression(
                    SyntaxKind.SimpleMemberAccessExpression,
                    SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.StringKeyword)),
                    SyntaxFactory.IdentifierName("Format")),
                SyntaxFactory.ArgumentList(SyntaxFactory.SeparatedList(allArgs)));
        }

        public ExpressionSyntax BuildCompareExpression(
            string plainText,
            ExpressionSyntax otherExpression,
            CompareProxyMode mode,
            StringRewriteScope? scope)
        {
            var useState = scope != null && RNG.Roll(_options.StateProbability);
            var slot = CreateCompareSlot(plainText, mode, useState ? scope : null);
            var args = new List<string> { otherExpression.WithoutTrivia().ToString() };
            return ParseExpression(BuildInvocationText(slot, useState ? scope : null, args));
        }

        public ExpressionSyntax BuildSinkInvocation(
            SinkProxyTarget target,
            string plainText,
            IReadOnlyList<ExpressionSyntax> forwardedExpressions,
            StringRewriteScope? scope)
        {
            var useState = scope != null && RNG.Roll(_options.StateProbability);
            var slot = CreateSinkSlot(plainText, target, useState ? scope : null);
            var args = forwardedExpressions
                .Select(expr => expr.WithoutTrivia().ToString())
                .ToList();
            return ParseExpression(BuildInvocationText(slot, useState ? scope : null, args));
        }

        public CompilationUnitSyntax GenerateHelperUnit()
        {
            var code = StringHelperSyntaxGen.GenerateHelperCode(ClassName, _families, _slots, _options.Profile == StringEncryptionProfile.Pooled, _tokenMask);
            return CSharpSyntaxTree.ParseText(code).GetCompilationUnitRoot().NormalizeWhitespace();
        }

        public static bool TryCreateSinkTarget(
            SemanticModel model,
            InvocationExpressionSyntax node,
            out SinkProxyTarget target,
            out int literalArgumentIndex,
            out ExpressionSyntax? instanceExpression)
        {
            target = new SinkProxyTarget();
            literalArgumentIndex = -1;
            instanceExpression = null;

            var method = model.GetSymbolInfo(node).Symbol as IMethodSymbol;
            if (method == null || !IsEligibleSinkMethod(node, method))
                return false;

            if (node.ArgumentList.Arguments.Count != method.Parameters.Length)
                return false;

            for (var i = 0; i < node.ArgumentList.Arguments.Count; i++)
            {
                var arg = node.ArgumentList.Arguments[i];
                if (arg.Expression is LiteralExpressionSyntax literal
                    && literal.IsKind(SyntaxKind.StringLiteralExpression)
                    && !StringEncryptionFilter.ShouldSkip(literal)
                    && method.Parameters[i].Type.SpecialType == SpecialType.System_String)
                {
                    if (literalArgumentIndex >= 0)
                        return false;

                    literalArgumentIndex = i;
                }
            }

            if (literalArgumentIndex < 0)
                return false;

            if (!method.IsStatic)
            {
                if (node.Expression is MemberAccessExpressionSyntax memberAccess)
                {
                    if (memberAccess.Expression is BaseExpressionSyntax)
                        return false;

                    instanceExpression = memberAccess.Expression;
                }
                else
                {
                    instanceExpression = SyntaxFactory.ThisExpression();
                }
            }

            target = new SinkProxyTarget
            {
                ContainingTypeDisplay = method.ContainingType.ToDisplayString(QualifiedFormat),
                MethodName = method.Name,
                ReturnTypeDisplay = method.ReturnsVoid
                    ? "void"
                    : method.ReturnType.ToDisplayString(QualifiedFormat),
                ReturnsVoid = method.ReturnsVoid,
                IsStatic = method.IsStatic,
                LiteralParameterIndex = literalArgumentIndex,
                ParameterTypeDisplays = method.Parameters
                    .Select(parameter => parameter.Type.ToDisplayString(QualifiedFormat))
                    .ToList()
            };
            return true;
        }

        private StringHelperSlot CreateReturnSlot(string plainText, StringRewriteScope? scope)
        {
            var id = _nextSlotId++;
            var plan = CreatePlan(id, scope == null ? CallsiteShape.DirectReturn : CallsiteShape.StateReturn, scope);
            return CreateSlot(id, plainText, plan, scope, CompareProxyMode.BinaryEquals, null);
        }

        private StringHelperSlot CreateCompareSlot(
            string plainText,
            CompareProxyMode mode,
            StringRewriteScope? scope)
        {
            var id = _nextSlotId++;
            var plan = CreatePlan(id, CallsiteShape.CompareProxy, scope);
            return CreateSlot(id, plainText, plan, scope, mode, null);
        }

        private StringHelperSlot CreateSinkSlot(
            string plainText,
            SinkProxyTarget target,
            StringRewriteScope? scope)
        {
            var id = _nextSlotId++;
            var plan = CreatePlan(id, CallsiteShape.SinkProxy, scope);
            return CreateSlot(id, plainText, plan, scope, CompareProxyMode.BinaryEquals, target);
        }

        private StringHelperSlot CreateSlot(
            int id,
            string plainText,
            StringShapePlan plan,
            StringRewriteScope? scope,
            CompareProxyMode compareMode,
            SinkProxyTarget? sinkTarget)
        {
            var keySize = RNG.NextInt32(4, 17);
            var key = new byte[keySize];
            RNG.NextBytes(key);

            var feedbackSeed = _options.Profile == StringEncryptionProfile.Pooled ? RNG.NextUInt32() : 0u;
            var encrypted = _options.Profile == StringEncryptionProfile.Pooled
                ? StringPoolPlan.Encrypt(plainText, key, feedbackSeed, _families[plan.FamilyId])
                : _families[plan.FamilyId].Encrypt(plainText, key);
            var saltA = RNG.NextUInt32();
            var saltB = RNG.NextUInt32();
            var preA = RNG.NextUInt32();
            var preB = RNG.NextUInt32();
            var postA = RNG.NextUInt32();
            var postB = RNG.NextUInt32();
            var constantMask = RNG.NextUInt32();

            var maskA = scope?.A ?? constantMask;
            var maskB = scope?.B ?? (constantMask ^ 0xA5A5A5A5u);

            if (scope != null && (plan.Mutation == MutationShape.PreMutate || plan.Mutation == MutationShape.Both))
            {
                ApplyMutation(ref maskA, ref maskB, preA, preB);
                scope.A = maskA;
                scope.B = maskB;
            }

            var mask = ComputeMask(maskA, maskB, saltA, saltB, plan.Key);
            var maskedKey = MaskKey(key, mask);

            if (scope != null && (plan.Mutation == MutationShape.PostMutate || plan.Mutation == MutationShape.Both))
            {
                var a = scope.A;
                var b = scope.B;
                ApplyMutation(ref a, ref b, postA, postB);
                scope.A = a;
                scope.B = b;
            }

            if (scope != null)
                scope.Used = true;

            var templateNames = BuildTemplateNames(plan, sinkTarget);
            var slot = new StringHelperSlot
            {
                Id = id,
                MethodName = templateNames.MethodName,
                NestedClassName = templateNames.NestedClassName,
                Plan = plan,
                EncryptedPayload = encrypted,
                FeedbackSeed = feedbackSeed,
                MaskedKey = maskedKey,
                ConstantMask = constantMask,
                SaltA = saltA,
                SaltB = saltB,
                PreA = preA,
                PreB = preB,
                PostA = postA,
                PostB = postB,
                CompareMode = compareMode,
                SinkTarget = sinkTarget
            };
            _slots.Add(slot);
            return slot;
        }

        private StringShapePlan CreatePlan(int id, CallsiteShape callsite, StringRewriteScope? scope)
        {
            var context = scope?.Shape ?? ContextShape.None;
            var mutation = context == ContextShape.None
                ? MutationShape.None
                : (MutationShape)((id % 3) + 1);

            return new StringShapePlan(
                callsite,
                context,
                (KeyShape)(id % 4),
                mutation,
                (PayloadShape)(id % 3),
                (HelperShape)(id % 3),
                id % _families.Length);
        }

        private (string MethodName, string NestedClassName) BuildTemplateNames(
            StringShapePlan plan,
            SinkProxyTarget? sinkTarget)
        {
            var suffix = ((int)plan.Helper).ToString(CultureInfo.InvariantCulture)
                + ((int)plan.Context).ToString(CultureInfo.InvariantCulture);

            string methodName;
            if (plan.Callsite == CallsiteShape.SinkProxy)
            {
                if (sinkTarget == null)
                    throw new InvalidOperationException("Sink proxy templates require a sink target.");

                methodName = "_x" + GetSinkTemplateId(sinkTarget).ToString(CultureInfo.InvariantCulture)
                    + "_" + suffix;
            }
            else if (plan.Callsite == CallsiteShape.CompareProxy)
            {
                methodName = "_q" + suffix;
            }
            else
            {
                methodName = "_r" + suffix;
            }

            return (methodName, "_n" + methodName.Substring(1));
        }

        private int GetSinkTemplateId(SinkProxyTarget target)
        {
            var key = BuildSinkTargetKey(target);
            if (_sinkTemplateIds.TryGetValue(key, out var id))
                return id;

            id = _sinkTemplateIds.Count;
            _sinkTemplateIds.Add(key, id);
            return id;
        }

        private static string BuildSinkTargetKey(SinkProxyTarget target)
        {
            return string.Join(
                "|",
                target.ContainingTypeDisplay,
                target.MethodName,
                target.ReturnTypeDisplay,
                target.ReturnsVoid ? "1" : "0",
                target.IsStatic ? "1" : "0",
                target.LiteralParameterIndex.ToString(CultureInfo.InvariantCulture),
                string.Join(",", target.ParameterTypeDisplays));
        }

        private string BuildInvocationText(
            StringHelperSlot slot,
            StringRewriteScope? scope,
            List<string>? explicitArgs = null)
        {
            var target = slot.Plan.Helper == HelperShape.NestedClass
                ? "global::" + ClassName + "." + slot.NestedClassName + "." + slot.MethodName
                : "global::" + ClassName + "." + slot.MethodName;

            var args = new List<string>
            {
                (slot.Id ^ _tokenMask).ToString(CultureInfo.InvariantCulture)
            };

            if (slot.Plan.Context != ContextShape.None && scope != null)
                args.Add(scope.BuildRefArguments());

            if (explicitArgs != null)
                args.AddRange(explicitArgs);

            return target + "(" + string.Join(", ", args) + ")";
        }

        private static ExpressionSyntax ParseExpression(string text)
        {
            return SyntaxFactory.ParseExpression(text);
        }

        internal static byte[] MaskKey(byte[] key, uint mask)
        {
            var masked = new byte[key.Length];
            for (var i = 0; i < key.Length; i++)
                masked[i] = (byte)(key[i] ^ (byte)(mask >> ((i & 3) << 3)));
            return masked;
        }

        internal static void ApplyMutation(ref uint a, ref uint b, uint add, uint xor)
        {
            unchecked
            {
                a = Mix(a + add);
                b = Mix((b ^ xor) + a);
            }
        }

        internal static uint ComputeMask(uint a, uint b, uint saltA, uint saltB, KeyShape shape)
        {
            unchecked
            {
                return shape switch
                {
                    KeyShape.XorChain => Mix(a ^ saltA) ^ Mix(b + saltB),
                    KeyShape.AddRotateXor => RotateLeft(a + saltA, 7) ^ Mix(b ^ saltB),
                    KeyShape.MbaMask => Mix((a + saltA) ^ (b - saltB)) + ((a & 7u) - (a & 7u)),
                    KeyShape.SplitLane => Mix(((a & 0xFFFFu) << 16) | (b & 0xFFFFu)) ^ saltA ^ RotateLeft(saltB, 11),
                    _ => Mix(a ^ b ^ saltA ^ saltB)
                };
            }
        }

        private static uint Mix(uint x)
        {
            unchecked
            {
                x ^= x >> 16;
                x *= 0x7FEB352Du;
                x ^= x >> 15;
                x *= 0x846CA68Bu;
                x ^= x >> 16;
                return x;
            }
        }

        private static uint RotateLeft(uint value, int shift)
        {
            return (value << shift) | (value >> (32 - shift));
        }

        private static bool IsEligibleSinkMethod(InvocationExpressionSyntax node, IMethodSymbol method)
        {
            if (method.MethodKind != MethodKind.Ordinary)
                return false;

            if (method.IsGenericMethod || method.IsExtensionMethod)
                return false;

            // The sink helper takes the receiver by value. For a struct that is a
            // copy, so a method that changes the receiver (a builder's Append) would
            // change the copy and the caller would see nothing. Readonly members
            // cannot change it and stay eligible, as in delegate-proxy.
            if (!method.IsStatic && method.ContainingType.IsValueType && !method.IsReadOnly)
                return false;

            if (!IsCallableAccessibility(method.DeclaredAccessibility))
                return false;

            if (!IsUsableType(method.ContainingType))
                return false;

            if (!method.ReturnsVoid && !IsUsableType(method.ReturnType))
                return false;

            if (method.Parameters.Any(parameter =>
                    parameter.RefKind != RefKind.None
                    || parameter.IsParams
                    || !IsUsableType(parameter.Type)))
                return false;

            if (node.ArgumentList.Arguments.Any(argument => argument.NameColon != null))
                return false;

            if (node.Expression is MemberBindingExpressionSyntax)
                return false;

            if (node.Ancestors().OfType<ConditionalAccessExpressionSyntax>()
                .Any(ca => ca.WhenNotNull.Span.Contains(node.Span)))
                return false;

            return true;
        }

        private static bool IsCallableAccessibility(Accessibility accessibility)
        {
            return accessibility is Accessibility.Public
                or Accessibility.Internal
                or Accessibility.ProtectedOrInternal;
        }

        private static bool IsUsableType(ITypeSymbol type)
        {
            return type switch
            {
                IArrayTypeSymbol array => IsUsableType(array.ElementType),
                IPointerTypeSymbol => false,
                IFunctionPointerTypeSymbol => false,
                IDynamicTypeSymbol => false,
                INamedTypeSymbol named => IsUsableNamedType(named),
                ITypeParameterSymbol => false,
                _ => type.TypeKind != TypeKind.Error,
            };
        }

        private static bool IsUsableNamedType(INamedTypeSymbol type)
        {
            if (type.IsAnonymousType || type.TypeKind == TypeKind.Error)
                return false;

            if (ContainsTypeParameter(type))
                return false;

            for (INamedTypeSymbol? current = type; current != null; current = current.ContainingType)
            {
                if (!IsTypeAccessibility(current.DeclaredAccessibility))
                    return false;
            }

            return true;
        }

        private static bool IsTypeAccessibility(Accessibility accessibility)
        {
            return accessibility is Accessibility.Public
                or Accessibility.Internal
                or Accessibility.ProtectedOrInternal
                or Accessibility.NotApplicable;
        }

        private static bool ContainsTypeParameter(ITypeSymbol type)
        {
            if (type.TypeKind == TypeKind.TypeParameter)
                return true;

            if (type is INamedTypeSymbol named)
                return named.TypeArguments.Any(ContainsTypeParameter);

            if (type is IArrayTypeSymbol array)
                return ContainsTypeParameter(array.ElementType);

            return false;
        }
    }
}
