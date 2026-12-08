using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using System.Linq;

namespace RoX.VMObfuscation
{
    public static class VMMethodFilter
    {
        internal static string ExplainRejection(MethodDeclarationSyntax method, SemanticModel model, int minimum)
        {
            if (method.Body == null) return "A block body is required (expression bodies and declarations are not targets).";
            if (method.Modifiers.Any(SyntaxKind.AsyncKeyword)) return "Async state machines are unsupported.";
            if (method.Modifiers.Any(SyntaxKind.UnsafeKeyword) || method.Modifiers.Any(SyntaxKind.ExternKeyword))
                return "Unsafe and extern methods are unsupported.";
            if (method.TypeParameterList?.Parameters.Count > 0
                || method.Ancestors().OfType<TypeDeclarationSyntax>().Any(t => t.TypeParameterList?.Parameters.Count > 0))
                return "Generic virtualization targets are unsupported.";
            if (BodyContainsDirectives(method.Body))
                return "Preprocessor directives inside the body are unsupported.";
            if (!IsStructuralCandidate(method, 0)) return "Method signature requires unsupported managed-reference or struct instance semantics.";
            if (method.Body.Statements.Count < minimum) return $"Below minimum of {minimum} top-level statements.";
            if (method.Body!.DescendantNodes().OfType<YieldStatementSyntax>().Any()) return "Iterator state machines are unsupported.";
            if (!VMUsingSupport.IsSupported(method, model, out var usingReason)) return usingReason;
            if (ContainsDynamicType(method, model)) return "Dynamic binding is unsupported.";
            if (AccessesNonPublicMembers(method, model)) return "No safe source bridge is available for a referenced member or type.";
            if (CallsMethodsWithRefOutParams(method, model)) return "Call requires managed-reference argument semantics.";
            if (MutatesStructMembers(method, model)) return "Struct mutation requires address-aware storage and copy-back.";
            if (CallsMutatingMembersOnStructVariables(method, model))
                return "A non-readonly member call on a struct variable needs the variable's address.";
            if (UsesUserDefinedTruthOperators(method, model))
                return "User-defined true/false operators (conditions and && or || on a user type) are unsupported.";
            if (PassesArgumentsOutOfParameterOrder(method, model))
                return "Named arguments written out of parameter order are unsupported: the VM evaluates arguments in parameter order.";
            if (CallsConditionalMethods(method, model))
                return "Calls the compiler may omit with their arguments ([Conditional] or unimplemented partial methods) are unsupported.";
            if (UsesExtensionBlockMembers(method, model))
                return "C# 14 extension block members are unsupported.";
            if (UsesUnsupportedInitializer(method, model))
                return "Index or nested member initializers, and collection initializers whose Add is not the single Add declared on the type called with the written arguments, are unsupported.";
            foreach (var expression in method.Body.DescendantNodes().OfType<ExpressionSyntax>())
            {
                var type = model.GetTypeInfo(expression).Type;
                if (type != null && IsUnsupportedNumeric(type)) return $"Numeric type {type.ToDisplayString()} is unsupported.";
            }
            if (ContainsUnsupportedTypeOperations(method, model)) return "Unsupported typed operation, conversion, method group, enumeration, or rethrow.";
            return "Unsupported syntax or conditional-access shape in the legacy frontend.";
        }

        public static bool IsEligible(
            MethodDeclarationSyntax method,
            SemanticModel model,
            int minStatements = 3)
        {
            return IsEligibleCore(
                method,
                model,
                minStatements,
                allowChainedConditionalAccess: false);
        }

        /// <summary>
        /// The syntax compiler owns structured cleanup today. It also has a verified
        /// chained-reference conditional-access path, used narrowly here so methods
        /// containing foreach/finally can reach that compiler while the semantic IR
        /// continues to own ordinary chained conditional-access methods.
        /// </summary>
        internal static bool IsStructuredCleanupEligible(
            MethodDeclarationSyntax method,
            SemanticModel model,
            int minStatements = 3)
        {
            if (method.Body?.DescendantNodes().Any(node =>
                    node is ForEachStatementSyntax or FinallyClauseSyntax or UsingStatementSyntax
                        || node is LocalDeclarationStatementSyntax local && local.UsingKeyword != default) != true)
            {
                return false;
            }

            return IsEligibleCore(
                method,
                model,
                minStatements,
                allowChainedConditionalAccess: true);
        }

        private static bool IsEligibleCore(
            MethodDeclarationSyntax method,
            SemanticModel model,
            int minStatements,
            bool allowChainedConditionalAccess)
        {
            if (!PassesSharedSafetyChecks(method, model, minStatements))
                return false;

            // Skip methods containing unsupported constructs
            if (ContainsUnsupportedSyntax(
                method,
                model,
                allowChainedConditionalAccess))
                return false;

            // Skip constructs the stack interpreter compiles incorrectly (unsupported
            // enum and narrow/unsigned/char/decimal arithmetic, unsafe numeric
            // conversions, unsupported enumeration patterns, bare rethrow, and
            // operations whose exact runtime representation is not yet modeled).
            if (ContainsUnsupportedTypeOperations(method, model))
                return false;

            return true;
        }

        /// <summary>
        /// Applies frontend-independent safety checks. A semantic frontend may bypass
        /// the legacy syntax capability gate, but it must still honor bridge, byref,
        /// dynamic, using-lifetime, and value-type mutation constraints.
        /// </summary>
        internal static bool PassesSharedSafetyChecks(
            MethodDeclarationSyntax method,
            SemanticModel model,
            int minStatements = 3)
        {
            if (!IsStructuralCandidate(method, minStatements))
                return false;

            if (!VMUsingSupport.IsSupported(method, model, out _))
                return false;

            // Iterator methods require a resumable state machine. Keep this as a
            // frontend-independent guard so newly supported CFG constructs cannot
            // accidentally turn yield into eager or ordinary-return execution.
            if (method.Body!.DescendantNodes().OfType<YieldStatementSyntax>().Any())
                return false;

            if (ContainsDynamicType(method, model))
                return false;

            // VM arguments, locals and stack slots are all object.
            if (UsesUnboxableValues(method, model))
                return false;

            // Bridges cover most private/protected member access now. Keep filtering
            // cases where there is still no safe host type for the bridge.
            if (AccessesNonPublicMembers(method, model))
                return false;

            // Calls cross object[] thunks, which cannot preserve managed references.
            if (CallsMethodsWithRefOutParams(method, model))
                return false;

            // A setter thunk would mutate a boxed struct copy without copy-back.
            if (MutatesStructMembers(method, model))
                return false;

            // So would a call to any other mutating member through the same thunks.
            if (CallsMutatingMembersOnStructVariables(method, model))
                return false;

            // The VM evaluates arguments before calling a thunk, so it would run the
            // arguments of a call the compiler leaves out.
            if (CallsConditionalMethods(method, model))
                return false;

            // The legacy compiler tests a user-defined type for truth as a non-null
            // object and never calls its true/false operators.
            if (UsesUserDefinedTruthOperators(method, model))
                return false;

            // Arguments are emitted in parameter order; C# evaluates them as written.
            if (PassesArgumentsOutOfParameterOrder(method, model))
                return false;

            // Thunks name extension block members as ordinary static members of the
            // block's containing class, which does not compile.
            if (UsesExtensionBlockMembers(method, model))
                return false;

            // The legacy compiler binds initializer Add by name on the created type.
            return !UsesUnsupportedInitializer(method, model);
        }

        /// <summary>
        /// Checks method-shape constraints shared by every VM frontend. Semantic IR
        /// frontends can attempt methods that pass this gate even when the legacy
        /// syntax compiler's narrower capability checks reject their bodies.
        /// </summary>
        public static bool IsStructuralCandidate(
            MethodDeclarationSyntax method,
            int minStatements = 3)
        {
            if (method.Body == null)
                return false;

            // Bytecode holds only the code active in the configuration RoX loaded.
            // A body with #if/#else regions would run that configuration's code in
            // every build, and the stub drops every directive with the body: a
            // #pragma or #nullable there also governs the code after the method, and
            // an #endregion there can close a region opened before it.
            if (BodyContainsDirectives(method.Body))
                return false;

            if (method.Modifiers.Any(SyntaxKind.AsyncKeyword)
                || method.Modifiers.Any(SyntaxKind.UnsafeKeyword)
                || method.Modifiers.Any(SyntaxKind.ExternKeyword))
            {
                return false;
            }

            if (method.TypeParameterList?.Parameters.Count > 0)
                return false;

            var containingType = method.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault();
            if (method.Ancestors().OfType<TypeDeclarationSyntax>().Any(t => t.TypeParameterList?.Parameters.Count > 0))
                return false;

            if (method.ParameterList.Parameters.Any(parameter =>
                parameter.Modifiers.Any(SyntaxKind.RefKeyword)
                || parameter.Modifiers.Any(SyntaxKind.OutKeyword)
                || parameter.Modifiers.Any(SyntaxKind.InKeyword)))
            {
                return false;
            }

            if (containingType is StructDeclarationSyntax
                && !method.Modifiers.Any(SyntaxKind.StaticKeyword))
            {
                return false;
            }

            return method.Body.Statements.Count >= minStatements;
        }

        // Decimal arithmetic remains unsupported; primitive numeric operations use
        // exact boxed values and typed conversion/operator bridges where needed.
        private static readonly SpecialType[] UnsupportedNumericTypes = { SpecialType.System_Decimal };

        private static bool ContainsUnsupportedTypeOperations(MethodDeclarationSyntax method, SemanticModel model)
        {
            foreach (var node in method.Body!.DescendantNodes())
            {
                switch (node)
                {
                    case ExpressionSyntax expression
                        when IsUnsupportedMethodGroup(expression, model):
                        return true;

                    // A bare `throw;` (rethrow) is emitted as nothing, swallowing the
                    // in-flight exception.
                    case ThrowStatementSyntax { Expression: null }:
                        return true;

                    case ForEachStatementSyntax forEach:
                        if (!VMForEachSupport.TryCreate(forEach, model, out _))
                            return true;
                        break;

                    // foreach (var (a, b) in ...) deconstruction is not compiled at all.
                    case ForEachVariableStatementSyntax:
                        return true;

                    case AssignmentExpressionSyntax assignment
                        when !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                          && !IsSupportedCompoundAssignment(assignment, model):
                        return true;

                    case BinaryExpressionSyntax binary
                        when binary.IsKind(SyntaxKind.UnsignedRightShiftExpression):
                        return true;

                    // Only string-targeted interpolation is lowered through
                    // string.Format. FormattableString and custom handler conversions
                    // have different construction semantics.
                    case InterpolatedStringExpressionSyntax interpolation
                        when model.GetTypeInfo(interpolation).ConvertedType?.SpecialType
                            != SpecialType.System_String:
                        return true;

                    case CastExpressionSyntax cast
                        when IsEnumType(model.GetTypeInfo(cast.Expression).Type)
                          || IsEnumType(model.GetTypeInfo(cast).Type):
                        return true;

                    case BinaryExpressionSyntax binary
                        when (IsEnumType(model.GetTypeInfo(binary.Left).Type)
                              || IsEnumType(model.GetTypeInfo(binary.Right).Type))
                          && !binary.IsKind(SyntaxKind.EqualsExpression)
                          && !binary.IsKind(SyntaxKind.NotEqualsExpression):
                        return true;

                    case AssignmentExpressionSyntax assignment
                        when !assignment.IsKind(SyntaxKind.SimpleAssignmentExpression)
                          && IsEnumType(model.GetTypeInfo(assignment.Left).Type):
                        return true;

                    case PrefixUnaryExpressionSyntax prefix
                        when IsEnumType(model.GetTypeInfo(prefix.Operand).Type):
                        return true;

                    case PostfixUnaryExpressionSyntax postfix
                        when IsEnumType(model.GetTypeInfo(postfix.Operand).Type):
                        return true;
                }

                if (node is ExpressionSyntax expr && UsesUnsupportedValueType(expr, model))
                    return true;
            }

            return false;
        }

        private static bool UsesUnsupportedValueType(ExpressionSyntax expr, SemanticModel model)
        {
            var typeInfo = model.GetTypeInfo(expr);
            var type = typeInfo.Type;
            if (type == null)
                return false;

            // Reject lifted operations, not transient nullable results from ?. that
            // the verified reference-chain/coalescing path already handles.
            if (IsNullableEnum(type)
                || model.GetOperation(expr) is IBinaryOperation { IsLifted: true }
                    or IUnaryOperation { IsLifted: true }
                    or ICompoundAssignmentOperation { IsLifted: true }
                    or IIncrementOrDecrementOperation { IsLifted: true })
                return true;

            if (IsUnsupportedNumeric(type))
                return true;

            // The compiler emits the common implicit conversions among its supported
            // numeric types. Continue rejecting conversions to or from types whose
            // runtime representation is not modeled by the interpreter.
            var converted = typeInfo.ConvertedType;
            if (converted != null
                && !SymbolEqualityComparer.Default.Equals(type, converted)
                && IsNumeric(type)
                && IsNumeric(converted)
                && !IsSupportedImplicitNumericConversion(type, converted))
            {
                return true;
            }

            return false;
        }

        private static bool IsUnsupportedNumeric(ITypeSymbol type)
        {
            foreach (var special in UnsupportedNumericTypes)
            {
                if (type.SpecialType == special)
                    return true;
            }
            return false;
        }

        private static bool IsEnumType(ITypeSymbol? type) => type?.TypeKind == TypeKind.Enum;

        private static bool IsSupportedCompoundAssignment(
            AssignmentExpressionSyntax assignment,
            SemanticModel model)
        {
            if (model.GetOperation(assignment) is ICompoundAssignmentOperation
                {
                    OperatorMethod: not null
                })
            {
                return false;
            }

            var leftType = model.GetTypeInfo(assignment.Left).Type;
            if (leftType == null)
                return false;

            if (assignment.IsKind(SyntaxKind.CoalesceAssignmentExpression))
                return leftType.IsReferenceType;

            if (leftType.SpecialType == SpecialType.System_String)
                return assignment.IsKind(SyntaxKind.AddAssignmentExpression);

            if (leftType.SpecialType == SpecialType.System_Boolean)
            {
                return assignment.IsKind(SyntaxKind.AndAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.OrAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.ExclusiveOrAssignmentExpression);
            }

            if (leftType.SpecialType is SpecialType.System_Single or SpecialType.System_Double)
            {
                return assignment.IsKind(SyntaxKind.AddAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.SubtractAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.MultiplyAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.DivideAssignmentExpression)
                    || assignment.IsKind(SyntaxKind.ModuloAssignmentExpression);
            }

            if (!VMNumericSupport.IsSupported(leftType))
            {
                return false;
            }

            return assignment.Kind() is
                SyntaxKind.AddAssignmentExpression
                or SyntaxKind.SubtractAssignmentExpression
                or SyntaxKind.MultiplyAssignmentExpression
                or SyntaxKind.DivideAssignmentExpression
                or SyntaxKind.ModuloAssignmentExpression
                or SyntaxKind.AndAssignmentExpression
                or SyntaxKind.OrAssignmentExpression
                or SyntaxKind.ExclusiveOrAssignmentExpression
                or SyntaxKind.LeftShiftAssignmentExpression
                or SyntaxKind.RightShiftAssignmentExpression;
        }

        private static bool IsNullableEnum(ITypeSymbol type)
        {
            return type is INamedTypeSymbol
            {
                OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                TypeArguments.Length: 1
            } named
                && named.TypeArguments[0].TypeKind == TypeKind.Enum;
        }

        private static bool IsUnsupportedMethodGroup(
            ExpressionSyntax expression,
            SemanticModel model)
        {
            if (expression is not (IdentifierNameSyntax or MemberAccessExpressionSyntax)
                || model.GetSymbolInfo(expression).Symbol is not IMethodSymbol)
            {
                return false;
            }

            var containingInvocation = expression.AncestorsAndSelf()
                .OfType<InvocationExpressionSyntax>()
                .FirstOrDefault();
            if (containingInvocation != null
                && containingInvocation.Expression.Span.Contains(expression.Span))
            {
                return false;
            }

            return containingInvocation?.Expression is not IdentifierNameSyntax
            {
                Identifier.ValueText: "nameof"
            };
        }

        private static bool IsSupportedImplicitNumericConversion(
            ITypeSymbol source,
            ITypeSymbol destination)
        {
            return VMNumericSupport.IsSupported(source) && VMNumericSupport.IsSupported(destination);
        }

        private static bool IsNumeric(ITypeSymbol type) => type.SpecialType switch
        {
            SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_Decimal or SpecialType.System_Char => true,
            _ => false,
        };

        private static bool IsFloating(ITypeSymbol? type) => type?.SpecialType is
            SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_Decimal;

        private static bool IsIntegral(ITypeSymbol? type) => type?.SpecialType is
            SpecialType.System_Byte or SpecialType.System_SByte
            or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32
            or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Char;

        private static bool ContainsUnsupportedSyntax(
            MethodDeclarationSyntax method,
            SemanticModel model,
            bool allowChainedConditionalAccess)
        {
            foreach (var node in method.Body!.DescendantNodes())
            {
                switch (node)
                {
                    case YieldStatementSyntax:
                    case AwaitExpressionSyntax:
                    case ParenthesizedLambdaExpressionSyntax:
                    case SimpleLambdaExpressionSyntax:
                    case AnonymousMethodExpressionSyntax:
                    case AnonymousObjectCreationExpressionSyntax:
                    case LocalFunctionStatementSyntax:
                    case QueryExpressionSyntax:
                    case GotoStatementSyntax:
                    case LabeledStatementSyntax:
                    case FixedStatementSyntax:
                    case LockStatementSyntax:
                    case StackAllocArrayCreationExpressionSyntax:
                    case SwitchExpressionSyntax switchExpression
                        when !IsSupportedSwitchExpression(switchExpression):
                    case ConditionalAccessExpressionSyntax conditionalAccess
                        when !IsSupportedConditionalAccess(
                            conditionalAccess,
                            model,
                            allowChainedConditionalAccess):
                    case InterpolatedStringExpressionSyntax interpolated
                        when interpolated.StringStartToken.Text.Contains("\"\"\""):
                    case IsPatternExpressionSyntax isPattern
                        when isPattern.Pattern is not
                            (TypePatternSyntax or ConstantPatternSyntax or DeclarationPatternSyntax):
                    case RecursivePatternSyntax:
                    // Pattern case labels (case int n when ..., case string s:) are not
                    // emitted, so those sections become unreachable.
                    case CasePatternSwitchLabelSyntax:
                    case WithExpressionSyntax:
                    case CheckedExpressionSyntax:
                    case CheckedStatementSyntax:
                    case CatchFilterClauseSyntax:
                        return true;
                }
            }
            return false;
        }

        private static bool IsSupportedSwitchExpression(SwitchExpressionSyntax switchExpression)
        {
            return switchExpression.Arms.Any(arm => arm.Pattern is DiscardPatternSyntax)
                && switchExpression.Arms.All(arm =>
                    arm.WhenClause == null
                    && arm.Pattern is ConstantPatternSyntax or DiscardPatternSyntax);
        }

        private static bool IsSupportedConditionalAccess(
            ConditionalAccessExpressionSyntax conditionalAccess,
            SemanticModel model,
            bool allowChainedConditionalAccess)
        {
            if (model.GetTypeInfo(conditionalAccess.Expression).Type?.IsReferenceType != true)
                return false;

            return IsSupportedConditionalTail(
                conditionalAccess.WhenNotNull,
                model,
                allowChainedConditionalAccess);
        }

        private static bool IsSupportedConditionalTail(
            ExpressionSyntax expression,
            SemanticModel model,
            bool allowChainedConditionalAccess)
        {
            return expression switch
            {
                MemberBindingExpressionSyntax memberBinding =>
                    model.GetSymbolInfo(memberBinding).Symbol is IFieldSymbol or IPropertySymbol,
                InvocationExpressionSyntax
                {
                    Expression: MemberBindingExpressionSyntax
                } invocation => model.GetSymbolInfo(invocation).Symbol is IMethodSymbol
                {
                    IsExtensionMethod: false
                },
                ConditionalAccessExpressionSyntax nested =>
                    allowChainedConditionalAccess
                    && model.GetTypeInfo(nested.Expression).Type?.IsReferenceType == true
                    && IsSupportedConditionalSegment(nested.Expression, model)
                    && IsSupportedConditionalTail(
                        nested.WhenNotNull,
                        model,
                        allowChainedConditionalAccess),
                _ => false,
            };
        }

        private static bool IsSupportedConditionalSegment(
            ExpressionSyntax expression,
            SemanticModel model)
        {
            return expression switch
            {
                MemberBindingExpressionSyntax memberBinding =>
                    model.GetSymbolInfo(memberBinding).Symbol is IFieldSymbol or IPropertySymbol,
                InvocationExpressionSyntax
                {
                    Expression: MemberBindingExpressionSyntax
                } invocation => model.GetSymbolInfo(invocation).Symbol is IMethodSymbol
                {
                    IsExtensionMethod: false
                },
                _ => false,
            };
        }

        private static bool ContainsDynamicType(MethodDeclarationSyntax method, SemanticModel model)
        {
            foreach (var node in method.Body!.DescendantNodes())
            {
                if (node is IdentifierNameSyntax id && id.Identifier.Text == "dynamic")
                {
                    var typeInfo = model.GetTypeInfo(id);
                    if (typeInfo.Type is IDynamicTypeSymbol)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Detects spans, other ref structs and pointers in the signature or
        /// anywhere in the body, including the target of an implicit conversion.
        /// None of them converts to object, so the generated stub and bridges
        /// would not compile. An expanded params span argument has no expression
        /// of its own and is not seen here; the compiler passes it as an array.
        /// </summary>
        private static bool UsesUnboxableValues(MethodDeclarationSyntax method, SemanticModel model)
        {
            var symbol = model.GetDeclaredSymbol(method);
            if (symbol != null
                && (IsUnboxable(symbol.ReturnType) || symbol.Parameters.Any(p => IsUnboxable(p.Type))))
            {
                return true;
            }

            foreach (var node in method.Body!.DescendantNodes())
            {
                if (node is not ExpressionSyntax expr)
                    continue;

                var typeInfo = model.GetTypeInfo(expr);
                if (IsUnboxable(typeInfo.Type) || IsUnboxable(typeInfo.ConvertedType))
                    return true;
            }

            return false;
        }

        private static bool IsUnboxable(ITypeSymbol? type)
        {
            return type != null
                && (type.IsRefLikeType || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer);
        }

        private static bool AccessesNonPublicMembers(MethodDeclarationSyntax method, SemanticModel model)
        {
            var accessContext = model.GetDeclaredSymbol(method)?.ContainingType;

            foreach (var node in method.Body!.DescendantNodes())
            {
                if (node is not ExpressionSyntax expr)
                    continue;

                var symbol = model.GetSymbolInfo(expr).Symbol;
                if (symbol == null)
                    continue;

                switch (symbol)
                {
                    case IFieldSymbol field:
                        if (RequiresUnsupportedBridge(field, accessContext, model.Compilation))
                            return true;
                        break;
                    case IPropertySymbol prop:
                        if (RequiresUnsupportedBridge(prop, accessContext, model.Compilation))
                            return true;
                        break;
                    case IMethodSymbol m when m.MethodKind != MethodKind.LocalFunction:
                        if (RequiresUnsupportedBridge(m, accessContext, model.Compilation))
                            return true;
                        break;
                    case IEventSymbol evt:
                        if (RequiresUnsupportedBridge(evt, accessContext, model.Compilation))
                            return true;
                        break;
                }
            }
            return false;
        }

        private static bool RequiresUnsupportedBridge(
            ISymbol symbol,
            INamedTypeSymbol? accessContext,
            Compilation compilation)
        {
            if (!VMBridgeSupport.RequiresBridge(symbol, compilation))
                return false;

            return VMBridgeSupport.FindBridgeTarget(symbol, accessContext, compilation) == null;
        }

        private static bool CallsMethodsWithRefOutParams(MethodDeclarationSyntax method, SemanticModel model)
        {
            foreach (var node in method.Body!.DescendantNodes())
            {
                IMethodSymbol? calledMethod = null;

                if (node is InvocationExpressionSyntax invocation)
                    calledMethod = model.GetSymbolInfo(invocation).Symbol as IMethodSymbol;
                else if (node is ObjectCreationExpressionSyntax creation)
                    calledMethod = model.GetSymbolInfo(creation).Symbol as IMethodSymbol;

                if (calledMethod != null &&
                    calledMethod.Parameters.Any(p =>
                        p.RefKind == RefKind.Ref || p.RefKind == RefKind.Out))
                    return true;

                // `c.Bump()` for `Bump(this ref Counter c)` passes the receiver by ref.
                if (calledMethod?.ReducedFrom is { Parameters: [{ RefKind: RefKind.Ref }, ..] })
                    return true;

            }

            // A thunk passes every argument by value. Next to an `M(int)` overload a
            // call to `M(in int)` binds to the by-value one, and even alone the callee
            // reads a copy, so `M(in s_field)` no longer sees writes to s_field made
            // while it runs. Any argument bound to an `in` or `ref readonly` parameter
            // (methods, constructors including target-typed `new(...)`, indexers,
            // delegates) or used through a user-defined operator that takes one keeps
            // the method as written.
            if (model.GetOperation(method.Body!) is { } body
                && body.Descendants().Any(operation => operation switch
                {
                    IArgumentOperation argument => IsByReadOnlyReference(argument.Parameter),
                    IBinaryOperation binary => TakesReadOnlyReference(binary.OperatorMethod),
                    IUnaryOperation unary => TakesReadOnlyReference(unary.OperatorMethod),
                    IConversionOperation conversion => TakesReadOnlyReference(conversion.OperatorMethod),
                    IIncrementOrDecrementOperation increment => TakesReadOnlyReference(increment.OperatorMethod),
                    ICompoundAssignmentOperation compound => TakesReadOnlyReference(compound.OperatorMethod),
                    _ => false,
                }))
            {
                return true;
            }

            return false;
        }

        private static bool IsByReadOnlyReference(IParameterSymbol? parameter)
            => parameter?.RefKind is RefKind.In or RefKind.RefReadOnlyParameter;

        private static bool TakesReadOnlyReference(IMethodSymbol? method)
            => method != null && method.Parameters.Any(IsByReadOnlyReference);

        private static bool BodyContainsDirectives(BlockSyntax body)
            => body.Statements.Any(statement => statement.ContainsDirectives)
                || body.CloseBraceToken.LeadingTrivia.Any(trivia => trivia.IsDirective);

        /// <summary>
        /// A call on a struct variable (field, local, parameter, array element, the
        /// object under construction in an initializer, or <c>this</c>) runs against
        /// that variable in place. Every VM value is a boxed object and a call thunk
        /// unboxes it into a copy, so a member that can change the struct
        /// (<c>_buffer.Append(c)</c> on a mutable StringBuffer field, or the Add calls of
        /// a collection initializer on a struct) would change the copy and the caller
        /// would never see it. Members the compiler knows cannot mutate (readonly
        /// members, members of readonly structs) and framework value types known to be
        /// immutable are safe; older reference assemblies carry no readonly metadata.
        /// </summary>
        private static bool CallsMutatingMembersOnStructVariables(MethodDeclarationSyntax method, SemanticModel model)
        {
            if (model.GetOperation(method.Body!) is not { } body)
                return false;

            foreach (var operation in body.Descendants())
            {
                IOperation? receiver;
                bool readOnly;
                switch (operation)
                {
                    case IInvocationOperation invocation:
                        receiver = invocation.Instance;
                        // object.Equals/ToString and Enum or ValueType members not
                        // overridden by the struct run on a boxed copy in any case.
                        readOnly = invocation.TargetMethod.IsReadOnly
                            || invocation.TargetMethod.ContainingType?.SpecialType
                                is SpecialType.System_Object or SpecialType.System_ValueType or SpecialType.System_Enum;
                        break;
                    case IPropertyReferenceOperation property:
                        receiver = property.Instance;
                        // A read runs the getter only; a write runs the setter.
                        readOnly = IsWriteTarget(property)
                            ? property.Property.SetMethod is { IsReadOnly: true }
                            : property.Property.GetMethod is { IsReadOnly: true };
                        break;
                    case IEventReferenceOperation eventReference:
                        receiver = eventReference.Instance;
                        readOnly = false;
                        break;
                    default:
                        continue;
                }

                if (receiver?.Type is not { IsValueType: true } receiverType
                    || receiverType.IsReadOnly
                    || readOnly
                    || IsKnownImmutableValueType(receiverType)
                    || !IsStructVariable(receiver))
                {
                    continue;
                }

                return true;
            }

            return false;
        }

        private static bool IsWriteTarget(IOperation operation)
            => operation.Parent switch
            {
                IAssignmentOperation assignment => assignment.Target == operation,
                IIncrementOrDecrementOperation => true,
                IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } => true,
                _ => false,
            };

        private static readonly System.Collections.Generic.HashSet<string> ImmutableFrameworkValueTypes = new(System.StringComparer.Ordinal)
        {
            "System.TimeSpan",
            "System.DateTimeOffset",
            "System.DateOnly",
            "System.TimeOnly",
            "System.Guid",
            "System.Index",
            "System.Range",
            "System.Half",
            "System.Int128",
            "System.UInt128",
            "System.Numerics.BigInteger",
            "System.Numerics.Complex",
            "System.Threading.CancellationToken",
            "System.Collections.Generic.KeyValuePair<TKey, TValue>",
            "System.RuntimeTypeHandle",
            "System.RuntimeMethodHandle",
            "System.RuntimeFieldHandle",
        };

        private static bool IsKnownImmutableValueType(ITypeSymbol type)
        {
            // Primitives, DateTime and decimal have no mutating members; enums and
            // tuples expose only ToString/Equals/CompareTo-style members, and
            // Nullable<T> members never write the value.
            if (type.SpecialType != SpecialType.None
                || type.TypeKind == TypeKind.Enum
                || type.IsTupleType
                || type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                return true;
            }

            return type is INamedTypeSymbol named
                && named.Locations.All(location => location.IsInMetadata)
                && ImmutableFrameworkValueTypes.Contains(named.OriginalDefinition.ToDisplayString());
        }

        /// <summary>
        /// <c>if (a)</c>, <c>a ? x : y</c>, <c>a &amp;&amp; b</c> and <c>a || b</c> on a type with
        /// user-defined <c>operator true</c>/<c>operator false</c> call those operators.
        /// The legacy compiler treated any non-null object as true instead, so
        /// <c>if (new W { X = 0 })</c> took the wrong branch and <c>&amp;&amp;</c>/<c>||</c>
        /// short-circuited on the wrong operand, with no compile error.
        /// </summary>
        private static bool UsesUserDefinedTruthOperators(MethodDeclarationSyntax method, SemanticModel model)
        {
            if (model.GetOperation(method.Body!) is not { } body)
                return false;

            return body.Descendants().Any(operation => operation switch
            {
                // A user-defined && or || calls operator false or true on its left operand.
                IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr } binary
                    => binary.OperatorMethod != null,
                IUnaryOperation unary => unary.OperatorKind is UnaryOperatorKind.True or UnaryOperatorKind.False,
                _ => false,
            });
        }

        /// <summary>
        /// C# evaluates arguments in the order they are written, so
        /// <c>M(second: Next(), first: Next())</c> runs the argument for
        /// <c>second</c> first. The VM emits arguments in parameter order, which
        /// reverses those side effects with no compile error. A call, object creation
        /// or indexer access whose written arguments are not in parameter order keeps
        /// the method as written.
        /// </summary>
        private static bool PassesArgumentsOutOfParameterOrder(MethodDeclarationSyntax method, SemanticModel model)
        {
            if (model.GetOperation(method.Body!) is not { } body)
                return false;

            foreach (var operation in body.Descendants())
            {
                var arguments = operation switch
                {
                    IInvocationOperation invocation => invocation.Arguments,
                    IObjectCreationOperation creation => creation.Arguments,
                    IPropertyReferenceOperation property => property.Arguments,
                    _ => default,
                };
                if (arguments.IsDefaultOrEmpty)
                    continue;

                // Roslyn lists arguments in evaluation order.
                int last = -1;
                foreach (var argument in arguments)
                {
                    if (argument.ArgumentKind == ArgumentKind.DefaultValue || argument.Parameter == null)
                        continue;

                    if (argument.Parameter.Ordinal < last)
                        return true;

                    last = argument.Parameter.Ordinal;
                }
            }

            return false;
        }

        /// <summary>
        /// The compiler removes a call to a <c>[Conditional("X")]</c> method, argument
        /// evaluation included, when X is not defined at the call. The VM evaluates the
        /// arguments itself and the thunk's call sits in a generated file whose symbols
        /// are not the call site's (a file-level #define or #undef does not reach it,
        /// and the output may be built in another configuration than RoX loaded). Any
        /// such call therefore keeps the method as written. A call to a partial method
        /// that has no implementation is removed the same way.
        /// </summary>
        private static bool CallsConditionalMethods(MethodDeclarationSyntax method, SemanticModel model)
        {
            foreach (var invocation in method.Body!.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (model.GetSymbolInfo(invocation).Symbol is not IMethodSymbol target)
                    continue;

                if (IsConditional(target)
                    || target.OriginalDefinition is { IsPartialDefinition: true, PartialImplementationPart: null })
                {
                    return true;
                }
            }

            return false;
        }

        private static bool UsesExtensionBlockMembers(MethodDeclarationSyntax method, SemanticModel model)
        {
            if (model.GetDeclaredSymbol(method) is { ContainingType.IsExtension: true })
                return true;

            foreach (var node in method.Body!.DescendantNodes())
            {
                if (node is not (InvocationExpressionSyntax or MemberAccessExpressionSyntax or IdentifierNameSyntax))
                    continue;

                if (IsExtensionBlockMember(model.GetSymbolInfo(node).Symbol))
                    return true;
            }

            // Operators, collection-initializer Add, deconstruction, enumeration and
            // query clauses reach extension members without naming them.
            if (model.GetOperation(method.Body!) is not { } body)
                return false;

            foreach (var operation in body.Descendants())
            {
                foreach (var symbol in GetImplicitlyCalledMembers(operation))
                {
                    if (IsExtensionBlockMember(symbol))
                        return true;
                }
            }

            return false;
        }

        private static bool IsExtensionBlockMember(ISymbol? symbol)
        {
            var containing = symbol is IMethodSymbol { ReducedFrom: { } reducedFrom }
                ? reducedFrom.ContainingType
                : symbol?.ContainingType;
            return containing is { IsExtension: true }
                || (symbol is IMethodSymbol method && method.OriginalDefinition.ContainingType is { IsExtension: true });
        }

        private static System.Collections.Generic.IEnumerable<ISymbol?> GetImplicitlyCalledMembers(IOperation operation)
        {
            switch (operation)
            {
                case IInvocationOperation invocation:
                    yield return invocation.TargetMethod;
                    break;
                case IPropertyReferenceOperation property:
                    yield return property.Property;
                    break;
                case IMethodReferenceOperation methodReference:
                    yield return methodReference.Method;
                    break;
                case IBinaryOperation binary:
                    yield return binary.OperatorMethod;
                    break;
                case IUnaryOperation unary:
                    yield return unary.OperatorMethod;
                    break;
                case ICompoundAssignmentOperation compound:
                    yield return compound.OperatorMethod;
                    break;
                case IIncrementOrDecrementOperation increment:
                    yield return increment.OperatorMethod;
                    break;
                case IConversionOperation conversion:
                    yield return conversion.OperatorMethod;
                    break;
                case IForEachLoopOperation forEach when forEach.Syntax is CommonForEachStatementSyntax syntax:
                    var info = forEach.SemanticModel?.GetForEachStatementInfo(syntax);
                    yield return info?.GetEnumeratorMethod;
                    yield return info?.MoveNextMethod;
                    yield return info?.CurrentProperty;
                    break;
                case IDeconstructionAssignmentOperation deconstruction
                    when deconstruction.Syntax is AssignmentExpressionSyntax assignment:
                    var deconstructInfo = deconstruction.SemanticModel?.GetDeconstructionInfo(assignment);
                    yield return deconstructInfo?.Method;
                    break;
                case IRecursivePatternOperation recursive:
                    yield return recursive.DeconstructSymbol;
                    break;
            }
        }

        /// <summary>
        /// The legacy compiler emits a collection initializer's Add by looking up the
        /// first member named Add on the created type. When the compiler bound a
        /// different method (an extension Add, an Add inherited from a base class such
        /// as Dictionary or List, or one overload among several) the virtualized
        /// initializer dropped elements or called the wrong overload, with no compile
        /// error. Only an initializer whose every Add is that one declared method is
        /// left to the VM, called with exactly the arguments written: the compiler
        /// pushes only the written elements, so an omitted optional argument, an
        /// expanded params array or an inferred generic type argument broke at run
        /// time or at compile time.
        ///
        /// The object-initializer side compiles only <c>Name = value</c> for a field or
        /// property. Index initializers (<c>["a"] = 1</c>) and nested member
        /// initializers (<c>Inner = { X = 1 }</c>, <c>Items = { 1, 2 }</c>) were skipped
        /// or miscompiled, so a method that contains one is left as written.
        /// </summary>
        private static bool UsesUnsupportedInitializer(MethodDeclarationSyntax method, SemanticModel model)
        {
            foreach (var initializer in method.Body!.DescendantNodes().OfType<InitializerExpressionSyntax>())
            {
                if (!initializer.IsKind(SyntaxKind.ObjectInitializerExpression))
                    continue;

                foreach (var element in initializer.Expressions)
                {
                    if (element is not AssignmentExpressionSyntax
                        {
                            RawKind: (int)SyntaxKind.SimpleAssignmentExpression,
                            Left: IdentifierNameSyntax name,
                            Right: not InitializerExpressionSyntax,
                        }
                        || model.GetSymbolInfo(name).Symbol is not (IPropertySymbol { IsIndexer: false } or IFieldSymbol))
                    {
                        return true;
                    }
                }
            }

            if (model.GetOperation(method.Body!) is not { } body)
                return false;

            foreach (var operation in body.Descendants())
            {
                if (operation is not IInvocationOperation { Parent: IObjectOrCollectionInitializerOperation } add)
                    continue;

                var collectionType = add.Instance?.Type;
                if (collectionType == null
                    || add.TargetMethod.IsExtensionMethod
                    || add.TargetMethod.ReducedFrom != null
                    || add.TargetMethod.IsGenericMethod
                    || add.Arguments.Any(argument => argument.ArgumentKind != ArgumentKind.Explicit))
                {
                    return true;
                }

                var declared = collectionType.GetMembers("Add").OfType<IMethodSymbol>().ToList();
                if (declared.Count != 1
                    || !SymbolEqualityComparer.Default.Equals(
                        declared[0].OriginalDefinition, add.TargetMethod.OriginalDefinition))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsConditional(IMethodSymbol method)
        {
            // [Conditional] on an overridden method applies to its overrides as well.
            for (var current = method.ReducedFrom ?? method.OriginalDefinition;
                current != null;
                current = current.OverriddenMethod)
            {
                if (current.GetAttributes().Any(attribute =>
                        attribute.AttributeClass?.ToDisplayString() == "System.Diagnostics.ConditionalAttribute"))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsStructVariable(IOperation receiver)
        {
            while (receiver is IParenthesizedOperation parenthesized)
                receiver = parenthesized.Operand;

            return receiver switch
            {
                // A call on a readonly field already runs on a defensive copy.
                IFieldReferenceOperation field => !field.Field.IsReadOnly,
                ILocalReferenceOperation or IParameterReferenceOperation
                    or IArrayElementReferenceOperation or IInstanceReferenceOperation => true,
                // A ref-returning member or an implicit receiver the VM cannot see through.
                IPropertyReferenceOperation property => property.Property.ReturnsByRef,
                IInvocationOperation invocation => invocation.TargetMethod.ReturnsByRef,
                _ => false,
            };
        }

        private static bool MutatesStructMembers(MethodDeclarationSyntax method, SemanticModel model)
        {
            foreach (var node in method.Body!.DescendantNodes())
            {
                if (node is AssignmentExpressionSyntax assignment)
                {
                    var leftSymbol = model.GetSymbolInfo(assignment.Left).Symbol;
                    if (leftSymbol is IFieldSymbol field &&
                        !field.IsStatic &&
                        field.ContainingType.IsValueType)
                        return true;
                    if (leftSymbol is IPropertySymbol prop &&
                        !prop.IsStatic &&
                        prop.ContainingType.IsValueType)
                        return true;
                }

                if (node is PrefixUnaryExpressionSyntax prefix &&
                    (prefix.IsKind(SyntaxKind.PreIncrementExpression) ||
                     prefix.IsKind(SyntaxKind.PreDecrementExpression)))
                {
                    var operandSymbol = model.GetSymbolInfo(prefix.Operand).Symbol;
                    if (operandSymbol is IFieldSymbol f && !f.IsStatic && f.ContainingType.IsValueType)
                        return true;
                    if (operandSymbol is IPropertySymbol p && !p.IsStatic && p.ContainingType.IsValueType)
                        return true;
                }

                if (node is PostfixUnaryExpressionSyntax postfix &&
                    (postfix.IsKind(SyntaxKind.PostIncrementExpression) ||
                     postfix.IsKind(SyntaxKind.PostDecrementExpression)))
                {
                    var operandSymbol = model.GetSymbolInfo(postfix.Operand).Symbol;
                    if (operandSymbol is IFieldSymbol f && !f.IsStatic && f.ContainingType.IsValueType)
                        return true;
                    if (operandSymbol is IPropertySymbol p && !p.IsStatic && p.ContainingType.IsValueType)
                        return true;
                }
            }
            return false;
        }
    }
}
