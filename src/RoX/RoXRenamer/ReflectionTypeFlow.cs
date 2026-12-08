using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoX.RoXRenamer
{
    internal sealed class ReflectionTypeFlow(SemanticModel model, CancellationToken cancellationToken)
    {
        private readonly Dictionary<ILocalSymbol, IOperation?> _localValues = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<IOperation, HashSet<ILocalSymbol>> _nonReadLocalsByRoot = new();

        public bool TryGetRuntimeClass(IOperation? value, out INamedTypeSymbol runtimeClass)
        {
            if (ResolveLocal(value) is IInvocationOperation getType
                && getType.TargetMethod is { Name: "GetType", ContainingType.SpecialType: SpecialType.System_Object }
                && UnwrapValue(getType.Instance)?.Type is INamedTypeSymbol { TypeKind: TypeKind.Class } receiver
                && !receiver.IsGenericType)
            {
                runtimeClass = receiver;
                return true;
            }

            runtimeClass = null!;
            return false;
        }

        public bool TryGetEnumerationFilter(IInvocationOperation enumeration, out INamedTypeSymbol baseType)
        {
            baseType = null!;
            if (ResolveLocal(enumeration.Instance) is not IInvocationOperation assembly
                || !IsFrameworkType(enumeration.TargetMethod.ContainingType, "System.Reflection.Assembly")
                || !IsFrameworkType(assembly.TargetMethod.ContainingType, "System.Reflection.Assembly")
                || assembly.TargetMethod.Name is not ("GetExecutingAssembly" or "GetCallingAssembly" or "GetEntryAssembly"))
            {
                return false;
            }

            // Only consume an enumeration when the array itself flows straight
            // into a filter. Results stored in a local may have other consumers.
            IOperation collection = enumeration;
            while (collection.Parent is { } wrapper && IsTransparentWrapper(wrapper))
                collection = wrapper;

            if (collection.Parent is IArgumentOperation { Parameter.Ordinal: 0, Parent: IInvocationOperation where }
                && IsFrameworkType(where.TargetMethod.ContainingType, "System.Linq.Enumerable")
                && where.TargetMethod.Name == "Where"
                && where.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == 1)?.Value
                    is IDelegateCreationOperation { Target: IAnonymousFunctionOperation predicate }
                && predicate.Symbol.Parameters.Length == 1
                && predicate.Body.Operations is [{ } statement]
                && statement is IReturnOperation { ReturnedValue: { } predicateCondition })
            {
                return TryGetInheritanceTest(predicateCondition, predicate.Symbol.Parameters[0], out baseType);
            }

            // The first statement can reject non-matching types before any
            // downstream code sees them. The left operand of || runs first.
            if (collection.Parent is IForEachLoopOperation
                {
                    Collection: var loopCollection,
                    LoopControlVariable: IVariableDeclaratorOperation variable,
                    Body: IBlockOperation { Operations: [IConditionalOperation guard, ..] }
                } loop
                && ReferenceEquals(loopCollection, collection)
                && guard.WhenFalse == null
                && IsContinue(guard.WhenTrue, loop.ContinueLabel))
            {
                var condition = guard.Condition;
                while (condition is IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr, OperatorMethod: null } or)
                    condition = or.LeftOperand;

                if (condition is IUnaryOperation { OperatorKind: UnaryOperatorKind.Not, OperatorMethod: null } not)
                    return TryGetInheritanceTest(not.Operand, variable.Symbol, out baseType);
            }

            return false;
        }

        private static bool TryGetInheritanceTest(IOperation condition, ISymbol candidate, out INamedTypeSymbol baseType)
        {
            baseType = null!;
            if (UnwrapValue(condition) is not IInvocationOperation { Arguments: [{ Value: var argument }] } test
                || !IsFrameworkType(test.TargetMethod.ContainingType, "System.Type"))
            {
                return false;
            }

            var (type, value) = test.TargetMethod.Name switch
            {
                "IsAssignableFrom" => (UnwrapValue(test.Instance), UnwrapValue(argument)),
                "IsSubclassOf" => (UnwrapValue(argument), UnwrapValue(test.Instance)),
                _ => (null, null)
            };
            // Object's reflection assignability includes interfaces, which have
            // no base class in the source inventory.
            if (type is not ITypeOfOperation { TypeOperand: INamedTypeSymbol { TypeKind: TypeKind.Class, IsGenericType: false } bound }
                || bound.SpecialType == SpecialType.System_Object)
                return false;

            var symbol = value switch
            {
                ILocalReferenceOperation local => local.Local,
                IParameterReferenceOperation parameter => (ISymbol)parameter.Parameter,
                _ => null
            };
            if (!SymbolEqualityComparer.Default.Equals(symbol, candidate))
                return false;

            baseType = bound;
            return true;
        }

        private static bool IsContinue(IOperation operation, ILabelSymbol continueLabel)
        {
            if (operation is IBlockOperation { Operations: [{ } statement] })
                operation = statement;

            return operation is IBranchOperation { BranchKind: BranchKind.Continue } branch
                && SymbolEqualityComparer.Default.Equals(branch.Target, continueLabel);
        }

        private IOperation? ResolveLocal(IOperation? value)
        {
            value = UnwrapValue(value);
            if (value is not ILocalReferenceOperation { Local.RefKind: RefKind.None } reference)
                return value;

            if (!_localValues.TryGetValue(reference.Local, out var initializer))
            {
                initializer = FindReadOnlyInitializer(reference);
                _localValues.Add(reference.Local, initializer);
            }

            return initializer;
        }

        private IOperation? FindReadOnlyInitializer(ILocalReferenceOperation reference)
        {
            if (reference.Local.DeclaringSyntaxReferences is not [{ } syntax]
                || syntax.SyntaxTree != model.SyntaxTree
                || syntax.GetSyntax(cancellationToken) is not VariableDeclaratorSyntax declaration
                || model.GetOperation(declaration, cancellationToken)
                    is not IVariableDeclaratorOperation { Initializer.Value: { } value })
            {
                return null;
            }

            IOperation root = reference;
            while (root.Parent is { } parent)
                root = parent;

            // Check the whole operation tree, including closures. An assignment
            // or ref escape can invalidate the initializer on a later read.
            if (!root.Syntax.Span.Contains(declaration.Span))
                return null;

            if (!_nonReadLocalsByRoot.TryGetValue(root, out var nonReadLocals))
            {
                nonReadLocals = new HashSet<ILocalSymbol>(SymbolEqualityComparer.Default);
                foreach (var use in root.Descendants().OfType<ILocalReferenceOperation>())
                {
                    if (!IsRead(use))
                        nonReadLocals.Add(use.Local);
                }

                _nonReadLocalsByRoot.Add(root, nonReadLocals);
            }

            return nonReadLocals.Contains(reference.Local) ? null : UnwrapValue(value);
        }

        private static bool IsRead(ILocalReferenceOperation reference)
        {
            IOperation value = reference;
            while (value.Parent is { } wrapper && IsTransparentWrapper(wrapper))
                value = wrapper;

            return value.Parent switch
            {
                IInvocationOperation invocation => ReferenceEquals(invocation.Instance, value),
                IPropertyReferenceOperation property => ReferenceEquals(property.Instance, value),
                IArgumentOperation { Parameter.RefKind: RefKind.None } => true,
                _ => false
            };
        }

        private static IOperation? UnwrapValue(IOperation? operation)
        {
            while (operation != null && IsTransparentWrapper(operation))
            {
                operation = operation is IConversionOperation conversion
                    ? conversion.Operand
                    : ((IParenthesizedOperation)operation).Operand;
            }

            return operation;
        }

        private static bool IsTransparentWrapper(IOperation operation)
        {
            return operation is IParenthesizedOperation
                || operation is IConversionOperation { IsImplicit: true, Conversion.IsUserDefined: false } conversion
                    && (conversion.Conversion.IsIdentity || conversion.Conversion.IsReference);
        }

        public static bool IsTypeValue(IOperation? value)
        {
            var type = UnwrapValue(value)?.Type as INamedTypeSymbol;
            return IsFrameworkType(type, "System.Type") || IsFrameworkType(type, "System.Reflection.TypeInfo");
        }

        private static bool IsFrameworkType(INamedTypeSymbol? type, string fullName)
        {
            return type != null && type.DeclaringSyntaxReferences.IsEmpty && type.ToDisplayString() == fullName;
        }
    }
}
