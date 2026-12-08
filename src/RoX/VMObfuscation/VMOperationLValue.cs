using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoX.VMObfuscation
{
    /// <summary>
    /// Semantic description of an assignable C# location.  The compiler prepares
    /// receiver and index expressions before evaluating the right-hand side, then
    /// reuses those captured values for both the load and store phases.
    /// </summary>
    internal sealed class VMOperationLValue
    {
        private VMOperationLValue(ITypeSymbol type)
        {
            Type = type;
        }

        public ITypeSymbol Type { get; }
        public ILocalSymbol? Local { get; private init; }
        public IParameterSymbol? Parameter { get; private init; }
        public IFieldSymbol? Field { get; private init; }
        public IPropertySymbol? Property { get; private init; }
        public IArrayTypeSymbol? ArrayType { get; private init; }
        public ExpressionSyntax? Receiver { get; private init; }
        public ImmutableArray<ExpressionSyntax> Indices { get; private init; }
            = ImmutableArray<ExpressionSyntax>.Empty;

        public bool IsStatic => Field?.IsStatic == true || Property?.IsStatic == true;

        public static VMOperationLValue Create(ExpressionSyntax target, SemanticModel model)
        {
            var operation = model.GetOperation(target)
                ?? throw new System.NotSupportedException(
                    $"VM could not resolve assignment target '{target}'.");

            return operation switch
            {
                ILocalReferenceOperation local => new VMOperationLValue(local.Local.Type)
                {
                    Local = local.Local,
                },
                IParameterReferenceOperation parameter =>
                    new VMOperationLValue(parameter.Parameter.Type)
                    {
                        Parameter = parameter.Parameter,
                    },
                IFieldReferenceOperation field => new VMOperationLValue(field.Field.Type)
                {
                    Field = field.Field,
                    Receiver = GetReceiver(field.Instance),
                },
                IPropertyReferenceOperation property =>
                    new VMOperationLValue(property.Property.Type)
                    {
                        Property = property.Property,
                        Receiver = GetReceiver(property.Instance),
                        Indices = GetPropertyIndices(target, property),
                    },
                IArrayElementReferenceOperation array =>
                    new VMOperationLValue(array.Type
                        ?? throw new System.NotSupportedException(
                            $"VM could not determine array element type for '{target}'."))
                    {
                        ArrayType = array.ArrayReference.Type as IArrayTypeSymbol
                            ?? throw new System.NotSupportedException(
                                $"VM could not determine array type for '{target}'."),
                        Receiver = array.ArrayReference.Syntax as ExpressionSyntax
                            ?? throw new System.NotSupportedException(
                                $"VM could not resolve the array receiver for '{target}'."),
                        Indices = array.Indices
                            .Select(index => index.Syntax as ExpressionSyntax
                                ?? throw new System.NotSupportedException(
                                    $"VM could not resolve an array index for '{target}'."))
                            .ToImmutableArray(),
                    },
                _ => throw new System.NotSupportedException(
                    $"VM does not support assignment target operation {operation.Kind}."),
            };
        }

        private static ExpressionSyntax? GetReceiver(IOperation? instance)
        {
            if (instance == null || instance.IsImplicit)
                return null;

            return instance.Syntax as ExpressionSyntax
                ?? throw new System.NotSupportedException(
                    $"VM could not resolve receiver operation {instance.Kind}.");
        }

        private static ImmutableArray<ExpressionSyntax> GetPropertyIndices(
            ExpressionSyntax target,
            IPropertyReferenceOperation property)
        {
            if (!property.Property.IsIndexer)
                return ImmutableArray<ExpressionSyntax>.Empty;

            if (target is ElementAccessExpressionSyntax elementAccess)
            {
                return elementAccess.ArgumentList.Arguments
                    .Select(argument => argument.Expression)
                    .ToImmutableArray();
            }

            return property.Arguments
                .Select(argument => argument.Value.Syntax as ExpressionSyntax
                    ?? throw new System.NotSupportedException(
                        $"VM could not resolve an indexer argument for '{target}'."))
                .ToImmutableArray();
        }
    }
}
