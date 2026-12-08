using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;

namespace RoX.Poly
{
    public static class ScopeCollector
    {
        private const int MaxLocals = 20;
        private const int MaxMembers = 15;

        public static ScopeContext? Collect(SemanticModel model, SyntaxNode targetNode)
        {
            var ctx = new ScopeContext
            {
                IsStatic = IsInStaticContext(targetNode)
            };

            CollectLocalsAndParameters(model, targetNode, ctx);
            CollectTypeMembers(model, targetNode, ctx);

            return ctx.HasAnyContext ? ctx : null;
        }

        private static bool IsInStaticContext(SyntaxNode node)
        {
            foreach (var ancestor in node.Ancestors())
            {
                if (ancestor is MethodDeclarationSyntax method)
                    return method.Modifiers.Any(SyntaxKind.StaticKeyword);
                if (ancestor is ConstructorDeclarationSyntax ctor)
                    return ctor.Modifiers.Any(SyntaxKind.StaticKeyword);
                if (ancestor is LocalFunctionStatementSyntax localFunc)
                    return localFunc.Modifiers.Any(SyntaxKind.StaticKeyword);
            }
            return false;
        }

        private static void CollectLocalsAndParameters(
            SemanticModel model, SyntaxNode targetNode, ScopeContext ctx)
        {
            // Collect parameters from containing method
            var containingMethod = targetNode.Ancestors()
                .OfType<BaseMethodDeclarationSyntax>().FirstOrDefault();

            if (containingMethod is MethodDeclarationSyntax methodDecl
                && methodDecl.ParameterList != null)
            {
                foreach (var param in methodDecl.ParameterList.Parameters)
                {
                    if (ctx.Locals.Count >= MaxLocals) break;

                    var sym = model.GetDeclaredSymbol(param) as IParameterSymbol;
                    if (sym == null) continue;
                    if (sym.RefKind is RefKind.Ref or RefKind.Out) continue;
                    if (!IsUsableType(sym.Type)) continue;

                    ctx.Locals.Add(MakeVariable(sym.Name, sym.Type));
                }
            }

            // Collect local variables declared before the target statement. Only those
            // that are *definitely assigned* where the junk will be injected are usable:
            // reading a declared-but-unassigned local is a hard CS0165 error even inside a
            // dead opaque-predicate branch, because the compiler doesn't know the branch is
            // unreachable (and masking the value with `& 0` still counts as a read).
            int targetSpanStart = targetNode.SpanStart;
            var definitelyAssigned = TryGetDefinitelyAssignedLocals(model, targetNode);

            foreach (var ancestor in targetNode.Ancestors())
            {
                if (ancestor is BlockSyntax block)
                {
                    foreach (var stmt in block.Statements)
                    {
                        if (stmt.SpanStart >= targetSpanStart) break;
                        if (ctx.Locals.Count >= MaxLocals) break;

                        if (stmt is LocalDeclarationStatementSyntax localDecl
                            && !localDecl.Modifiers.Any(SyntaxKind.ConstKeyword))
                        {
                            foreach (var declarator in localDecl.Declaration.Variables)
                            {
                                if (ctx.Locals.Count >= MaxLocals) break;

                                var sym = model.GetDeclaredSymbol(declarator) as ILocalSymbol;
                                if (sym == null) continue;
                                if (!IsUsableType(sym.Type)) continue;
                                if (!IsSafeToRead(sym, declarator, definitelyAssigned)) continue;

                                ctx.Locals.Add(MakeVariable(sym.Name, sym.Type));
                            }
                        }
                    }
                }

                // Stop at method boundary
                if (ancestor is BaseMethodDeclarationSyntax) break;
            }
        }

        // The set of locals definitely assigned when control reaches the injection point,
        // from Roslyn's definite-assignment analysis. Returns null if the analysis can't
        // run, in which case callers fall back to a conservative initializer check.
        private static HashSet<ISymbol>? TryGetDefinitelyAssignedLocals(
            SemanticModel model, SyntaxNode targetNode)
        {
            var statement = targetNode as StatementSyntax
                ?? targetNode.FirstAncestorOrSelf<StatementSyntax>();
            if (statement == null) return null;

            try
            {
                var flow = model.AnalyzeDataFlow(statement);
                if (flow == null || !flow.Succeeded) return null;
                return new HashSet<ISymbol>(
                    flow.DefinitelyAssignedOnEntry, SymbolEqualityComparer.Default);
            }
            catch
            {
                return null;
            }
        }

        private static bool IsSafeToRead(
            ILocalSymbol sym,
            VariableDeclaratorSyntax declarator,
            HashSet<ISymbol>? definitelyAssigned)
        {
            if (definitelyAssigned != null)
                return definitelyAssigned.Contains(sym);

            // Flow analysis unavailable: a declaration with an initializer, sitting before
            // the target, is guaranteed assigned by the time the target is reached.
            return declarator.Initializer != null;
        }

        private static void CollectTypeMembers(
            SemanticModel model, SyntaxNode targetNode, ScopeContext ctx)
        {
            var containingType = targetNode.Ancestors()
                .OfType<TypeDeclarationSyntax>().FirstOrDefault();
            if (containingType == null) return;

            var typeSymbol = model.GetDeclaredSymbol(containingType) as INamedTypeSymbol;
            if (typeSymbol == null) return;

            bool isStatic = ctx.IsStatic;

            foreach (var member in typeSymbol.GetMembers())
            {
                if (ctx.Members.Count >= MaxMembers) break;

                if (member.IsImplicitlyDeclared) continue;
                if (isStatic && !member.IsStatic) continue;

                if (member is IFieldSymbol field)
                {
                    if (field.IsConst) continue;
                    if (!IsUsableType(field.Type)) continue;

                    ctx.Members.Add(new ScopeMember
                    {
                        Name = field.Name,
                        QualifiedTypeName = field.Type.ToDisplayString(
                            SymbolDisplayFormat.FullyQualifiedFormat),
                        SpecialType = field.Type.SpecialType,
                        IsStatic = field.IsStatic,
                        IsProperty = false,
                        IsValueType = field.Type.IsValueType
                    });
                }
                else if (member is IPropertySymbol prop)
                {
                    if (prop.IsIndexer) continue;
                    if (prop.IsWriteOnly) continue;
                    if (prop.GetMethod == null) continue;
                    // Explicit-interface property names include their qualified
                    // interface name. Emitting them as `this.{prop.Name}` produces
                    // invalid member access such as `this.System.Collections...`.
                    if (prop.ExplicitInterfaceImplementations.Length > 0) continue;
                    if (!IsUsableType(prop.Type)) continue;

                    ctx.Members.Add(new ScopeMember
                    {
                        Name = prop.Name,
                        QualifiedTypeName = prop.Type.ToDisplayString(
                            SymbolDisplayFormat.FullyQualifiedFormat),
                        SpecialType = prop.Type.SpecialType,
                        IsStatic = prop.IsStatic,
                        IsProperty = true,
                        IsValueType = prop.Type.IsValueType
                    });
                }
            }
        }

        private static bool IsUsableType(ITypeSymbol type)
        {
            if (type == null) return false;
            if (type.IsAnonymousType) return false;
            if (type.TypeKind == TypeKind.Pointer) return false;
            if (type.TypeKind == TypeKind.FunctionPointer) return false;
            // Junk code reads variables through object members such as GetHashCode.
            // A ref struct cannot be converted to System.ValueType to make that call
            // (CS0029), and Span<T>.GetHashCode compiles but always throws.
            if (type.IsRefLikeType) return false;
            if (type.TypeKind == TypeKind.Dynamic) return false;
            if (type.TypeKind == TypeKind.Error) return false;
            return true;
        }

        private static ScopeVariable MakeVariable(string name, ITypeSymbol type)
        {
            return new ScopeVariable
            {
                Name = name,
                QualifiedTypeName = type.ToDisplayString(
                    SymbolDisplayFormat.FullyQualifiedFormat),
                SpecialType = type.SpecialType,
                IsArray = type is IArrayTypeSymbol,
                IsValueType = type.IsValueType
            };
        }
    }
}
