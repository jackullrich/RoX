using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Linq;

namespace RoX.VMObfuscation;

internal static class VMUsingSupport
{
    internal static bool IsSupported(MethodDeclarationSyntax method, SemanticModel model, out string reason)
    {
        foreach (var node in method.DescendantNodes())
        {
            if (node is UsingStatementSyntax statement)
            {
                if (statement.AwaitKeyword != default)
                {
                    reason = "Await using requires asynchronous disposal.";
                    return false;
                }
                if (statement.Expression != null && !IsResource(model.GetTypeInfo(statement.Expression).Type, model))
                {
                    reason = "Using resources must be reference types implicitly convertible to IDisposable.";
                    return false;
                }
                if (statement.Declaration != null && !IsDeclaration(statement.Declaration, model))
                {
                    reason = "Using resources must be reference types implicitly convertible to IDisposable.";
                    return false;
                }
            }
            if (node is LocalDeclarationStatementSyntax local && local.UsingKeyword != default
                && (local.AwaitKeyword != default || !IsDeclaration(local.Declaration, model)))
            {
                reason = "Using declarations require synchronous reference-type IDisposable resources.";
                return false;
            }
        }
        reason = "";
        return true;
    }

    private static bool IsDeclaration(VariableDeclarationSyntax declaration, SemanticModel model) =>
        declaration.Variables.All(v => v.Initializer != null
            && model.GetDeclaredSymbol(v) is ILocalSymbol local && IsResource(local.Type, model));

    internal static bool IsResource(ITypeSymbol? type, SemanticModel model)
    {
        if (type?.IsReferenceType != true || type.TypeKind == TypeKind.Dynamic)
            return false;
        var disposable = model.Compilation.GetTypeByMetadataName("System.IDisposable");
        if (disposable == null) return false;
        var conversion = model.Compilation.ClassifyConversion(type, disposable);
        return conversion.IsImplicit && (conversion.IsIdentity || conversion.IsReference);
    }
}
