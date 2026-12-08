using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace RoX.MethodMultiplexing
{
    /// <summary>
    /// Declaration-level rules for method multiplexing. A method is eligible only
    /// when every rule here proves the move into a shared switch is behaviour
    /// preserving; anything unrecognised is refused.
    /// </summary>
    internal static class MethodMuxEligibility
    {
        // Members the compiler (or a synthesized record/struct member) binds by name
        // rather than through an identifier the reference scan can see: foreach,
        // await, using, fixed, deconstruction, collection initializers, query
        // expressions, interpolated-string handlers and index/range patterns.
        private static readonly HashSet<string> CompilerPatternNames = new(StringComparer.Ordinal)
        {
            "GetEnumerator", "GetAsyncEnumerator", "MoveNext", "MoveNextAsync",
            "Dispose", "DisposeAsync", "GetAwaiter", "GetResult", "OnCompleted",
            "UnsafeOnCompleted", "Add", "Deconstruct", "GetPinnableReference", "Slice",
            "Select", "SelectMany", "Where", "OrderBy", "OrderByDescending", "ThenBy",
            "ThenByDescending", "GroupBy", "Join", "GroupJoin", "Cast",
            "AppendLiteral", "AppendFormatted", "PrintMembers", "Finalize",
            "Equals", "GetHashCode", "ToString",
        };

        private static readonly SymbolDisplayFormat SignatureFormat = new(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers
                | SymbolDisplayMiscellaneousOptions.UseSpecialTypes
                | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        /// <summary>
        /// Tuple element names, <c>dynamic</c> versus <c>object</c> and nullable
        /// annotations are all part of the text, so only genuinely identical
        /// signatures share a key.
        /// </summary>
        internal static string GetSignature(IMethodSymbol method)
        {
            var returnType = method.ReturnsVoid
                ? "void"
                : method.ReturnType.ToDisplayString(SignatureFormat);
            return returnType
                + "("
                + string.Join(",", method.Parameters.Select(p => p.Type.ToDisplayString(SignatureFormat)))
                + ")";
        }

        internal static bool HasConditionalDirectives(SyntaxNode node)
        {
            if (!node.ContainsDirectives)
                return false;

            foreach (var trivia in node.DescendantTrivia(descendIntoTrivia: true))
            {
                if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia)
                    || trivia.IsKind(SyntaxKind.ElifDirectiveTrivia)
                    || trivia.IsKind(SyntaxKind.ElseDirectiveTrivia)
                    || trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsInUnsafeTypeContext(TypeDeclarationSyntax declaration)
        {
            return declaration.AncestorsAndSelf()
                .OfType<TypeDeclarationSyntax>()
                .Any(type => type.Modifiers.Any(SyntaxKind.UnsafeKeyword));
        }

        /// <summary>
        /// Returns the first rule the declaration violates, or <c>null</c> when the
        /// declaration alone gives no reason to refuse it.
        /// </summary>
        internal static MethodMuxRefusalReason? GetDeclarationRefusal(
            MethodDeclarationSyntax method,
            IMethodSymbol symbol,
            Compilation compilation,
            CancellationToken cancellationToken)
        {
            foreach (var modifier in method.Modifiers)
            {
                switch (modifier.Kind())
                {
                    case SyntaxKind.PrivateKeyword:
                    case SyntaxKind.StaticKeyword:
                        break;
                    case SyntaxKind.PublicKeyword:
                    case SyntaxKind.InternalKeyword:
                    case SyntaxKind.ProtectedKeyword:
                        return MethodMuxRefusalReason.NotPrivate;
                    case SyntaxKind.AsyncKeyword:
                        return MethodMuxRefusalReason.Async;
                    case SyntaxKind.UnsafeKeyword:
                        return MethodMuxRefusalReason.Unsafe;
                    case SyntaxKind.ExternKeyword:
                        return MethodMuxRefusalReason.Extern;
                    case SyntaxKind.PartialKeyword:
                        return MethodMuxRefusalReason.Partial;
                    default:
                        return MethodMuxRefusalReason.UnsupportedModifier;
                }
            }

            if (symbol.DeclaredAccessibility != Accessibility.Private)
                return MethodMuxRefusalReason.NotPrivate;

            if (method.ExplicitInterfaceSpecifier != null
                || symbol.MethodKind != MethodKind.Ordinary
                || !symbol.ExplicitInterfaceImplementations.IsEmpty
                || symbol.IsImplicitlyDeclared
                || symbol.DeclaringSyntaxReferences.Length != 1
                || symbol.IsExtensionMethod)
            {
                return MethodMuxRefusalReason.NotOrdinaryMethod;
            }

            if (method.TypeParameterList != null || symbol.IsGenericMethod)
                return MethodMuxRefusalReason.Generic;

            if (symbol.IsAsync)
                return MethodMuxRefusalReason.Async;
            if (symbol.IsExtern)
                return MethodMuxRefusalReason.Extern;
            if (symbol.PartialDefinitionPart != null || symbol.PartialImplementationPart != null)
                return MethodMuxRefusalReason.Partial;
            if (symbol.IsAbstract || symbol.IsVirtual || symbol.IsOverride || symbol.IsSealed)
                return MethodMuxRefusalReason.UnsupportedModifier;

            if (method.AttributeLists.Count > 0
                || !symbol.GetAttributes().IsEmpty
                || !symbol.GetReturnTypeAttributes().IsEmpty
                || symbol.IsConditional)
            {
                return MethodMuxRefusalReason.HasAttributes;
            }

            if (symbol.IsVararg)
                return MethodMuxRefusalReason.UnsupportedParameter;

            if (method.ParameterList.Parameters.Count != symbol.Parameters.Length)
                return MethodMuxRefusalReason.UnsupportedParameter;

            for (var i = 0; i < symbol.Parameters.Length; i++)
            {
                var syntax = method.ParameterList.Parameters[i];
                var parameter = symbol.Parameters[i];
                if (syntax.Type == null
                    || syntax.Modifiers.Count > 0
                    || syntax.AttributeLists.Count > 0
                    || syntax.Default != null
                    || parameter.RefKind != RefKind.None
                    || parameter.IsParams
                    || parameter.IsOptional
                    || parameter.HasExplicitDefaultValue
                    || parameter.ScopedKind != ScopedKind.None
                    || !parameter.GetAttributes().IsEmpty)
                {
                    return MethodMuxRefusalReason.UnsupportedParameter;
                }
            }

            if (symbol.ReturnsByRef
                || symbol.ReturnsByRefReadonly
                || (!symbol.ReturnsVoid && !IsSupportedType(symbol.ReturnType))
                || symbol.Parameters.Any(parameter => !IsSupportedType(parameter.Type)))
            {
                return MethodMuxRefusalReason.UnsupportedSignatureType;
            }

            // A static method named Main is an entry-point candidate even when this
            // compilation happens to be a library or selects a different one.
            if ((symbol.IsStatic && symbol.Name == "Main")
                || SymbolEqualityComparer.Default.Equals(
                    compilation.GetEntryPoint(cancellationToken),
                    symbol))
            {
                return MethodMuxRefusalReason.EntryPoint;
            }

            if (CompilerPatternNames.Contains(symbol.Name))
                return MethodMuxRefusalReason.CompilerPatternName;

            // Covers the method's own leading trivia and everything inside it, so a
            // removed declaration can never take a directive with it.
            if (method.ContainsDirectives)
                return MethodMuxRefusalReason.PreprocessorDirective;

            if (method.ContainsDiagnostics
                || (method.Body == null) == (method.ExpressionBody == null))
            {
                return MethodMuxRefusalReason.UnsupportedBody;
            }

            var bodyNode = (SyntaxNode?)method.Body ?? method.ExpressionBody!;
            foreach (var node in bodyNode.DescendantNodes())
            {
                switch (node.Kind())
                {
                    case SyntaxKind.YieldReturnStatement:
                    case SyntaxKind.YieldBreakStatement:
                        if (IsOwnedByMethodBody(node, bodyNode))
                            return MethodMuxRefusalReason.Iterator;
                        break;
                    case SyntaxKind.UnsafeStatement:
                    case SyntaxKind.FixedStatement:
                    case SyntaxKind.PointerType:
                    case SyntaxKind.FunctionPointerType:
                    case SyntaxKind.AddressOfExpression:
                    case SyntaxKind.PointerIndirectionExpression:
                    case SyntaxKind.PointerMemberAccessExpression:
                        return MethodMuxRefusalReason.Unsafe;
                    case SyntaxKind.AwaitExpression:
                        if (IsOwnedByMethodBody(node, bodyNode))
                            return MethodMuxRefusalReason.Async;
                        break;
                }
            }

            if (LooksLikeVmStub(method))
                return MethodMuxRefusalReason.VmStub;

            return null;
        }

        /// <summary>
        /// The VM pass replaces a virtualized body with a single call that passes the
        /// generated <c>_bc_N</c> bytecode and <c>_key_N</c> key tables to the
        /// interpreter (see <c>MethodStubInfo.BuildExecCallExpression</c>).
        /// </summary>
        internal static bool LooksLikeVmStub(MethodDeclarationSyntax method)
        {
            if (method.Body is not { Statements.Count: 1 } body)
                return false;

            foreach (var invocation in body.Statements[0].DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var arguments = invocation.ArgumentList.Arguments;
                if (arguments.Count >= 2
                    && IsTableAccess(arguments[0].Expression, "_bc_")
                    && IsTableAccess(arguments[1].Expression, "_key_"))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsTableAccess(ExpressionSyntax expression, string prefix)
        {
            return expression is MemberAccessExpressionSyntax access
                && access.Name.Identifier.ValueText.StartsWith(prefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// Checks that need a bound body. They run last, and only for methods that
        /// survived every cheaper rule and have at least one direct call site.
        /// </summary>
        internal static MethodMuxRefusalReason? GetBodyRefusal(
            MuxCandidate candidate,
            CancellationToken cancellationToken)
        {
            var method = candidate.Declaration;
            var model = candidate.Model;

            if (model.GetDiagnostics(method.Span, cancellationToken)
                .Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            {
                return MethodMuxRefusalReason.CompileErrors;
            }

            var operation = model.GetOperation(method, cancellationToken);
            if (operation == null)
                return MethodMuxRefusalReason.UnsupportedBody;

            foreach (var descendant in operation.Descendants())
            {
                if (ObservesMethodIdentity(descendant))
                    return MethodMuxRefusalReason.ObservesMethodIdentity;
            }

            if (method.Body != null)
            {
                var flow = model.AnalyzeControlFlow(method.Body);
                if (flow == null || !flow.Succeeded)
                    return MethodMuxRefusalReason.UnsupportedControlFlow;

                // A value-returning body whose end is reachable is already invalid;
                // a void body whose end is reachable needs an explicit return so its
                // switch section cannot fall through.
                if (flow.EndPointIsReachable && !candidate.Symbol.ReturnsVoid)
                    return MethodMuxRefusalReason.UnsupportedControlFlow;

                candidate.NeedsTrailingReturn = flow.EndPointIsReachable;
            }
            else
            {
                var expression = method.ExpressionBody!.Expression;
                candidate.NeedsTrailingReturn = candidate.Symbol.ReturnsVoid
                    && expression is not ThrowExpressionSyntax;
            }

            return null;
        }

        private static bool ObservesMethodIdentity(IOperation operation)
        {
            switch (operation)
            {
                case IInvocationOperation invocation:
                    if (invocation.TargetMethod.Name == "GetCurrentMethod"
                        && invocation.TargetMethod.ContainingType?.Name == "MethodBase")
                    {
                        return true;
                    }

                    return HasCallerMemberName(invocation.TargetMethod);

                case IObjectCreationOperation creation:
                    if (creation.Constructor == null)
                        return false;
                    if (creation.Constructor.ContainingType?.Name is "StackTrace" or "StackFrame")
                        return true;
                    return HasCallerMemberName(creation.Constructor);

                default:
                    return false;
            }
        }

        private static bool HasCallerMemberName(IMethodSymbol method)
        {
            foreach (var parameter in method.Parameters)
            {
                foreach (var attribute in parameter.GetAttributes())
                {
                    if (attribute.AttributeClass?.Name == "CallerMemberNameAttribute")
                        return true;
                }
            }

            return false;
        }

        // yield/await inside a nested lambda or local function belongs to that
        // function, not to the method being considered.
        private static bool IsOwnedByMethodBody(SyntaxNode node, SyntaxNode bodyNode)
        {
            for (var current = node.Parent; current != null && current != bodyNode; current = current.Parent)
            {
                if (current is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    return false;
            }

            return true;
        }

        private static bool IsSupportedType(ITypeSymbol type)
        {
            switch (type)
            {
                case IArrayTypeSymbol array:
                    return IsSupportedType(array.ElementType);
                case IDynamicTypeSymbol:
                    return true;
                case INamedTypeSymbol named:
                    if (named.TypeKind == TypeKind.Error
                        || named.IsRefLikeType
                        || named.IsAnonymousType)
                    {
                        return false;
                    }

                    foreach (var argument in named.TypeArguments)
                    {
                        if (!IsSupportedType(argument))
                            return false;
                    }

                    return named.ContainingType == null || IsSupportedType(named.ContainingType);
                default:
                    // Pointers, function pointers and type parameters.
                    return false;
            }
        }
    }
}
