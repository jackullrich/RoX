using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoX.RoXRenamer
{
    /// <summary>
    /// Finds source names that are observable without a normal Roslyn symbol
    /// reference. The analysis intentionally runs against the input solution, before
    /// string encryption or other source transforms hide constant reflection names.
    /// </summary>
    public static class ReflectionContractAnalyzer
    {
        private static readonly IReadOnlyDictionary<string, ReflectedMemberKind> NamedMemberApis =
            new Dictionary<string, ReflectedMemberKind>(StringComparer.Ordinal)
            {
                ["GetMethod"] = ReflectedMemberKind.Method,
                ["GetProperty"] = ReflectedMemberKind.Property,
                ["GetField"] = ReflectedMemberKind.Field,
                ["GetEvent"] = ReflectedMemberKind.Event,
                ["GetMember"] = ReflectedMemberKind.Any,
                ["GetNestedType"] = ReflectedMemberKind.NestedType
            };

        private static readonly IReadOnlyDictionary<string, ReflectedMemberKind> EnumeratingMemberApis =
            new Dictionary<string, ReflectedMemberKind>(StringComparer.Ordinal)
            {
                ["GetMethods"] = ReflectedMemberKind.Method,
                ["GetProperties"] = ReflectedMemberKind.Property,
                ["GetFields"] = ReflectedMemberKind.Field,
                ["GetEvents"] = ReflectedMemberKind.Event,
                ["GetMembers"] = ReflectedMemberKind.Any,
                ["GetNestedTypes"] = ReflectedMemberKind.NestedType
            };

        private static readonly HashSet<string> EnumNameApis = new(StringComparer.Ordinal)
        {
            "GetName",
            "GetNames",
            "IsDefined",
            "Parse",
            "TryParse"
        };

        private static readonly HashSet<string> ObservableTypeNameProperties = new(StringComparer.Ordinal)
        {
            "Name",
            "FullName",
            "Namespace",
            "AssemblyQualifiedName"
        };

        private static readonly HashSet<string> SerializationMemberAttributes = new(StringComparer.Ordinal)
        {
            "System.Text.Json.Serialization.JsonIncludeAttribute",
            "System.Text.Json.Serialization.JsonPropertyNameAttribute",
            "Newtonsoft.Json.JsonPropertyAttribute",
            "System.Runtime.Serialization.DataMemberAttribute",
            "System.Xml.Serialization.XmlAnyAttributeAttribute",
            "System.Xml.Serialization.XmlAnyElementAttribute",
            "System.Xml.Serialization.XmlArrayAttribute",
            "System.Xml.Serialization.XmlArrayItemAttribute",
            "System.Xml.Serialization.XmlAttributeAttribute",
            "System.Xml.Serialization.XmlElementAttribute",
            "System.Xml.Serialization.XmlTextAttribute"
        };

        private static readonly HashSet<string> SerializationIgnoreAttributes = new(StringComparer.Ordinal)
        {
            "System.Text.Json.Serialization.JsonIgnoreAttribute",
            "Newtonsoft.Json.JsonIgnoreAttribute",
            "System.Runtime.Serialization.IgnoreDataMemberAttribute",
            "System.Xml.Serialization.XmlIgnoreAttribute",
            "System.Web.Script.Serialization.ScriptIgnoreAttribute"
        };

        public static async Task<RenameSafetyAnalysisResult> AnalyzeAsync(
            Solution solution,
            RenameSafetyMode mode = RenameSafetyMode.Balanced,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(solution);
            if (!Enum.IsDefined(mode))
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unknown rename-safety mode.");

            // Build one inventory first so lookups can cross project boundaries.
            var compilations = new List<(Project Project, Compilation Compilation)>();
            foreach (var project in solution.Projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var compilation = await project.GetCompilationAsync(cancellationToken).ConfigureAwait(false);
                if (compilation != null)
                    compilations.Add((project, compilation));
            }

            var inventory = SourceInventory.Create(compilations.Select(item => item.Compilation));
            var analysis = new AnalysisBuilder(mode);
            AnalyzeBaseline(inventory, analysis);

            foreach (var item in compilations)
            {
                foreach (var document in item.Project.Documents)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var root = await document.GetSyntaxRootAsync(cancellationToken).ConfigureAwait(false);
                    var model = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
                    if (root == null || model == null)
                        continue;

                    var typeFlow = new ReflectionTypeFlow(model, cancellationToken);

                    // InvocationExpressionSyntax is used only as an efficient index;
                    // all decisions below are made from semantic IOperation data.
                    foreach (var syntax in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        AnalyzeSerializedNameOfAlias(syntax, model, analysis, cancellationToken);
                        AnalyzeNameOfValue(syntax, model, analysis, cancellationToken);
                        if (model.GetOperation(syntax, cancellationToken) is IInvocationOperation invocation)
                            AnalyzeInvocation(invocation, typeFlow, inventory, analysis);
                    }

                    foreach (var syntax in root.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (model.GetOperation(syntax, cancellationToken) is IObjectCreationOperation creation)
                            AnalyzeExceptionParameterName(creation, model, analysis, cancellationToken);
                    }

                    foreach (var syntax in root.DescendantNodes().OfType<MemberAccessExpressionSyntax>())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (model.GetOperation(syntax, cancellationToken) is IPropertyReferenceOperation property)
                            AnalyzeObservableNameProperty(property, typeFlow, inventory, analysis);
                    }
                }
            }

            return analysis.ToResult();
        }

        /// <summary>
        /// <c>new ArgumentException(message, nameof(value))</c> publishes the parameter
        /// name as <see cref="System.ArgumentException.ParamName"/> and in the message
        /// text, where callers and tests read it. Renaming the parameter changes both.
        /// </summary>
        private static void AnalyzeExceptionParameterName(
            IObjectCreationOperation creation,
            SemanticModel model,
            AnalysisBuilder analysis,
            CancellationToken cancellationToken)
        {
            if (!DerivesFrom(creation.Type, "System.ArgumentException"))
                return;

            foreach (var argument in creation.Arguments)
            {
                if (argument.Parameter?.Name != "paramName"
                    || argument.Value is not INameOfOperation nameOf)
                {
                    continue;
                }

                var referenced = model.GetSymbolInfo(nameOf.Argument.Syntax, cancellationToken).Symbol;
                if (referenced == null)
                    continue;

                analysis.Preserve(
                    referenced,
                    RenameSafetyReasonKind.ExceptionParameterName,
                    "nameof-derived ArgumentException.ParamName is observable at runtime.",
                    creation.Type!.ToDisplayString(),
                    nameOf.Syntax.GetLocation());
            }
        }

        private static bool DerivesFrom(ITypeSymbol? type, string baseTypeName)
        {
            for (var current = type; current != null; current = current.BaseType)
            {
                if (current.ToDisplayString() == baseTypeName)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// <c>nameof(X)</c> is a string the program can print, compare, log or send:
        /// <c>$"{nameof(Action)}: {Action}"</c> in a ToString, a property-changed
        /// notification, a dictionary key. Renaming X changes that string. Every
        /// symbol named by a <c>nameof</c> outside an attribute keeps its name.
        /// A <c>nameof</c> in an attribute argument names a member for the compiler
        /// or a serializer; those are handled by the rules for the attribute.
        /// </summary>
        private static void AnalyzeNameOfValue(
            InvocationExpressionSyntax invocation,
            SemanticModel model,
            AnalysisBuilder analysis,
            CancellationToken cancellationToken)
        {
            if (invocation.Expression is not IdentifierNameSyntax identifier
                || identifier.Identifier.ValueText != "nameof"
                || invocation.ArgumentList.Arguments.Count != 1
                || invocation.FirstAncestorOrSelf<AttributeSyntax>() != null
                || model.GetOperation(invocation, cancellationToken) is not INameOfOperation)
            {
                return;
            }

            // nameof(Method) names a method group, which binds to no single symbol.
            var info = model.GetSymbolInfo(invocation.ArgumentList.Arguments[0].Expression, cancellationToken);
            var referenced = info.Symbol != null
                ? ImmutableArray.Create(info.Symbol)
                : info.CandidateSymbols;

            foreach (var symbol in referenced)
            {
                analysis.Preserve(
                    symbol,
                    RenameSafetyReasonKind.NameOfValue,
                    "The value of nameof is a string the program can observe at runtime.",
                    "nameof",
                    invocation.GetLocation());
            }
        }

        private static void AnalyzeSerializedNameOfAlias(
            InvocationExpressionSyntax invocation,
            SemanticModel model,
            AnalysisBuilder analysis,
            CancellationToken cancellationToken)
        {
            if (invocation.Expression is not IdentifierNameSyntax identifier
                || identifier.Identifier.ValueText != "nameof"
                || invocation.ArgumentList.Arguments.Count != 1
                || invocation.FirstAncestorOrSelf<AttributeSyntax>() is not { } attribute)
            {
                return;
            }

            var attributeConstructor = model.GetSymbolInfo(attribute, cancellationToken).Symbol
                as IMethodSymbol;
            var attributeName = attributeConstructor?.ContainingType.ToDisplayString();
            if (attributeName == null || !SerializationMemberAttributes.Contains(attributeName))
                return;

            var argument = invocation.ArgumentList.Arguments[0].Expression;
            var referenced = model.GetSymbolInfo(argument, cancellationToken).Symbol;
            if (referenced != null)
            {
                analysis.Preserve(
                    referenced,
                    RenameSafetyReasonKind.SerializationContract,
                    $"nameof-derived serialization alias in {attributeName} must remain stable.",
                    attributeName,
                    invocation.GetLocation());
            }
        }

        private static void AnalyzeBaseline(SourceInventory inventory, AnalysisBuilder analysis)
        {
            if (analysis.Mode == RenameSafetyMode.Aggressive)
                return;

            foreach (var type in inventory.Types)
            {
                if (type.TypeKind == TypeKind.Enum)
                {
                    foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue))
                    {
                        analysis.Preserve(
                            field,
                            RenameSafetyReasonKind.EnumMember,
                            "Enum member names are a common text and reflection contract.");
                    }
                }

                if (IsExternallyVisible(type))
                {
                    PreserveTypeNameChain(
                        type,
                        RenameSafetyReasonKind.ExternallyVisibleApi,
                        "Externally visible type and namespace name.",
                        api: null,
                        location: FirstSourceLocation(type),
                        analysis);
                    PreserveTypeParameters(type, analysis);
                }

                foreach (var member in type.GetMembers())
                {
                    if (IsExternallyVisible(member))
                    {
                        analysis.Preserve(
                            member,
                            RenameSafetyReasonKind.ExternallyVisibleApi,
                            "Externally visible member name.");
                        PreserveSignatureNames(member, analysis);
                    }

                    if (RequiresClrSerializationName(member))
                    {
                        analysis.Preserve(
                            member,
                            RenameSafetyReasonKind.SerializationContract,
                            "Member participates in an attribute-driven serialization contract.");
                    }
                }
            }
        }

        private static void AnalyzeInvocation(
            IInvocationOperation invocation,
            ReflectionTypeFlow typeFlow,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var target = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
            var containingType = target.ContainingType?.ToDisplayString();
            if (containingType == "System.Enum" && EnumNameApis.Contains(target.Name))
            {
                AnalyzeEnumApi(invocation, target, inventory, analysis);
                return;
            }

            if (containingType == "System.Type")
            {
                if (NamedMemberApis.TryGetValue(target.Name, out var namedKind))
                {
                    AnalyzeNamedMemberApi(invocation, target, namedKind, inventory, analysis);
                    return;
                }

                if (EnumeratingMemberApis.TryGetValue(target.Name, out var enumeratedKind))
                {
                    AnalyzeEnumeratingMemberApi(invocation, target, enumeratedKind, inventory, analysis);
                    return;
                }

                if (target.Name == "GetInterface")
                {
                    AnalyzeInterfaceLookup(invocation, target, inventory, analysis);
                    return;
                }

                if (target.Name == "GetInterfaces")
                {
                    AnalyzeInterfaceEnumeration(invocation, target, inventory, analysis);
                    return;
                }

                if (target.Name == "ToString" && target.Parameters.Length == 0)
                {
                    AnalyzeTypeNameObservation(
                        invocation.Instance,
                        ApiName(target),
                        includeNamespace: true,
                        includeGenericArguments: true,
                        invocation.Syntax.GetLocation(),
                        typeFlow,
                        inventory,
                        analysis);
                    return;
                }
            }

            if (containingType == "System.Reflection.RuntimeReflectionExtensions")
            {
                var runtimeKind = target.Name switch
                {
                    "GetRuntimeMethod" => ReflectedMemberKind.Method,
                    "GetRuntimeProperty" => ReflectedMemberKind.Property,
                    "GetRuntimeField" => ReflectedMemberKind.Field,
                    "GetRuntimeEvent" => ReflectedMemberKind.Event,
                    _ => (ReflectedMemberKind?)null
                };
                if (runtimeKind.HasValue)
                {
                    AnalyzeNamedMemberApi(
                        invocation,
                        target,
                        runtimeKind.Value,
                        inventory,
                        analysis);
                    return;
                }

                var runtimeEnumerationKind = target.Name switch
                {
                    "GetRuntimeMethods" => ReflectedMemberKind.Method,
                    "GetRuntimeProperties" => ReflectedMemberKind.Property,
                    "GetRuntimeFields" => ReflectedMemberKind.Field,
                    "GetRuntimeEvents" => ReflectedMemberKind.Event,
                    _ => (ReflectedMemberKind?)null
                };
                if (runtimeEnumerationKind.HasValue)
                {
                    AnalyzeEnumeratingMemberApi(
                        invocation,
                        target,
                        runtimeEnumerationKind.Value,
                        inventory,
                        analysis);
                    return;
                }
            }

            if (containingType is "System.Reflection.Assembly" or "System.Reflection.Module"
                && target.Name is "GetTypes" or "GetExportedTypes")
            {
                var api = ApiName(target);
                var filtered = typeFlow.TryGetEnumerationFilter(invocation, out var baseType);
                var candidates = filtered ? inventory.GetAssignableSourceTypes(baseType) : inventory.Types;
                var description = filtered
                    ? $"Type can pass the inheritance filter on {api}."
                    : $"Type can be enumerated by {api}.";
                foreach (var type in candidates)
                {
                    PreserveTypeNameChain(
                        type,
                        RenameSafetyReasonKind.ReflectionTypeName,
                        description,
                        api,
                        invocation.Syntax.GetLocation(),
                        analysis);
                }

                return;
            }

            if (IsTypeLookupApi(target))
            {
                AnalyzeTypeLookup(invocation, target, inventory, analysis);
                return;
            }

            if (IsStringActivatorApi(target))
            {
                AnalyzeTypeLookup(invocation, target, inventory, analysis);
                return;
            }

            if (TryGetSerializerOperation(
                    target,
                    out var serializationOperation,
                    out var serializerFamily))
            {
                AnalyzeSerializerInvocation(
                    invocation,
                    target,
                    serializationOperation,
                    serializerFamily,
                    inventory,
                    analysis);
            }
        }

        private static void AnalyzeObservableNameProperty(
            IPropertyReferenceOperation property,
            ReflectionTypeFlow typeFlow,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var containingType = property.Property.ContainingType?.ToDisplayString();
            var propertyName = property.Property.Name;
            if ((containingType == "System.Type" && ObservableTypeNameProperties.Contains(propertyName))
                || (containingType == "System.Reflection.MemberInfo" && propertyName == "Name"
                    && ReflectionTypeFlow.IsTypeValue(property.Instance)))
            {
                AnalyzeTypeNameObservation(
                    property.Instance,
                    $"System.Type.{propertyName}",
                    includeNamespace: propertyName != "Name",
                    includeGenericArguments: propertyName is "FullName" or "AssemblyQualifiedName",
                    property.Syntax.GetLocation(),
                    typeFlow,
                    inventory,
                    analysis);
                return;
            }

            if (containingType == "System.Reflection.MemberInfo"
                && property.Property.Name == "Name")
            {
                var api = "System.Reflection.MemberInfo.Name";
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget,
                    $"The runtime member observed by {api} cannot be resolved statically.",
                    api,
                    property.Syntax.GetLocation());

                var candidates = analysis.Mode == RenameSafetyMode.Strict
                    ? inventory.GetMembers(ReflectedMemberKind.Any)
                    : inventory.GetMembers(ReflectedMemberKind.Any)
                        .Where(IsPublicReflectionCandidate);
                PreserveDynamicCandidates(
                    candidates,
                    api,
                    property.Syntax.GetLocation(),
                    analysis);
                return;
            }

            if (containingType == "System.Reflection.Assembly"
                && property.Property.Name == "DefinedTypes")
            {
                foreach (var type in inventory.Types)
                {
                    PreserveTypeNameChain(
                        type,
                        RenameSafetyReasonKind.ReflectionTypeName,
                        "Type can be enumerated by System.Reflection.Assembly.DefinedTypes.",
                        "System.Reflection.Assembly.DefinedTypes",
                        property.Syntax.GetLocation(),
                        analysis);
                }
            }
        }

        private static void AnalyzeTypeNameObservation(
            IOperation? instance,
            string api,
            bool includeNamespace,
            bool includeGenericArguments,
            Location location,
            ReflectionTypeFlow typeFlow,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            IEnumerable<INamedTypeSymbol> candidates;
            if (TryGetTypeOfOperand(instance, out var observed)
                && observed is INamedTypeSymbol namedType)
            {
                candidates = inventory.ResolveSourceTypes(namedType);
            }
            else if (typeFlow.TryGetRuntimeClass(instance, out var runtimeClass)
                && inventory.ResolveSourceTypes(runtimeClass).Any()
                && TryGetRuntimeNameCandidates(runtimeClass, includeGenericArguments, inventory) is { } bounded)
            {
                candidates = bounded;
            }
            else
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget,
                    $"The runtime Type whose name is observed by {api} cannot be resolved statically.",
                    api,
                    location);
                candidates = inventory.Types;
            }

            foreach (var candidate in candidates)
            {
                if (includeNamespace)
                {
                    PreserveTypeNameChain(
                        candidate,
                        RenameSafetyReasonKind.ReflectionTypeName,
                        $"Type name is observed by {api}.",
                        api,
                        location,
                        analysis);
                }
                else
                {
                    for (var current = candidate; current != null; current = current.ContainingType)
                    {
                        analysis.Preserve(
                            current,
                            RenameSafetyReasonKind.ReflectionTypeName,
                            $"Type name is observed by {api}.",
                            api,
                            location);
                    }
                }
            }
        }

        private static IEnumerable<INamedTypeSymbol>? TryGetRuntimeNameCandidates(
            INamedTypeSymbol runtimeClass,
            bool includeGenericArguments,
            SourceInventory inventory)
        {
            var candidates = inventory.GetAssignableSourceTypes(runtimeClass);
            if (!includeGenericArguments)
                return candidates;

            // Full names can include unrelated source types through generic
            // arguments, even if the static receiver class is non-generic.
            return candidates.Any(type => type.IsGenericType || CanHaveExternalSubclasses(type))
                ? null
                : candidates;
        }

        private static bool CanHaveExternalSubclasses(INamedTypeSymbol type)
        {
            return !type.IsSealed && (IsExternallyVisible(type)
                || type.ContainingAssembly.GetAttributes().Any(attribute =>
                    attribute.AttributeClass?.ToDisplayString() == "System.Runtime.CompilerServices.InternalsVisibleToAttribute"));
        }

        private static void AnalyzeInterfaceLookup(
            IInvocationOperation invocation,
            IMethodSymbol target,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var api = ApiName(target);
            var location = invocation.Syntax.GetLocation();
            var nameArgument = FindStringArgument(invocation, "name");
            var hasName = TryGetConstantString(nameArgument?.Value, out var interfaceName);
            IEnumerable<INamedTypeSymbol> interfaces;

            if (TryGetReflectedTypeOperand(invocation, out var reflectedType)
                && reflectedType is INamedTypeSymbol namedType)
            {
                interfaces = inventory.ResolveSourceTypes(namedType)
                    .SelectMany(type => type.AllInterfaces)
                    .SelectMany(inventory.ResolveSourceTypes);
            }
            else
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget,
                    $"The runtime Type used by {api} cannot be resolved statically.",
                    api,
                    location);
                interfaces = inventory.Types.Where(type => type.TypeKind == TypeKind.Interface);
            }

            if (hasName)
            {
                interfaces = interfaces.Where(type =>
                    string.Equals(type.Name, interfaceName, StringComparison.Ordinal)
                    || string.Equals(type.MetadataName, interfaceName, StringComparison.Ordinal)
                    || string.Equals(
                        type.ToDisplayString(),
                        interfaceName,
                        StringComparison.Ordinal));
            }
            else
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.DynamicReflectionName,
                    $"The interface name passed to {api} is computed at runtime.",
                    api,
                    location);
            }

            foreach (var contract in interfaces)
            {
                PreserveTypeNameChain(
                    contract,
                    RenameSafetyReasonKind.ReflectionTypeName,
                    $"Interface name can be observed by {api}.",
                    api,
                    location,
                    analysis);
            }
        }

        private static void AnalyzeInterfaceEnumeration(
            IInvocationOperation invocation,
            IMethodSymbol target,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var api = ApiName(target);
            var location = invocation.Syntax.GetLocation();
            IEnumerable<INamedTypeSymbol> interfaces;
            if (TryGetReflectedTypeOperand(invocation, out var reflectedType)
                && reflectedType is INamedTypeSymbol namedType)
            {
                interfaces = inventory.ResolveSourceTypes(namedType)
                    .SelectMany(type => type.AllInterfaces)
                    .SelectMany(inventory.ResolveSourceTypes);
            }
            else
            {
                interfaces = inventory.Types.Where(type => type.TypeKind == TypeKind.Interface);
            }

            foreach (var contract in interfaces)
            {
                PreserveTypeNameChain(
                    contract,
                    RenameSafetyReasonKind.ReflectionTypeName,
                    $"Interface type can be enumerated by {api}.",
                    api,
                    location,
                    analysis);
            }
        }

        private static void AnalyzeEnumApi(
            IInvocationOperation invocation,
            IMethodSymbol target,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var api = ApiName(target);
            var enumTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var typeArgument in target.TypeArguments.OfType<INamedTypeSymbol>())
            {
                if (typeArgument.TypeKind == TypeKind.Enum)
                    enumTypes.Add(typeArgument);
            }

            foreach (var argument in invocation.Arguments)
            {
                if (TryGetTypeOfOperand(argument.Value, out var operand)
                    && operand is INamedTypeSymbol { TypeKind: TypeKind.Enum } enumType)
                {
                    enumTypes.Add(enumType);
                }
                else if (Unwrap(argument.Value).Type is INamedTypeSymbol { TypeKind: TypeKind.Enum } valueEnum)
                {
                    enumTypes.Add(valueEnum);
                }
            }

            if (enumTypes.Count == 0)
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget,
                    $"{api} uses an enum type that cannot be resolved statically.",
                    api,
                    invocation.Syntax.GetLocation());
                if (analysis.Mode == RenameSafetyMode.Strict)
                {
                    foreach (var type in inventory.Types.Where(type => type.TypeKind == TypeKind.Enum))
                        PreserveEnumMembers(type, api, invocation.Syntax.GetLocation(), analysis);
                }

                return;
            }

            foreach (var enumType in enumTypes)
            {
                foreach (var sourceType in inventory.ResolveSourceTypes(enumType))
                    PreserveEnumMembers(sourceType, api, invocation.Syntax.GetLocation(), analysis);
            }
        }

        private static void AnalyzeNamedMemberApi(
            IInvocationOperation invocation,
            IMethodSymbol target,
            ReflectedMemberKind kind,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var api = ApiName(target);
            var location = invocation.Syntax.GetLocation();
            INamedTypeSymbol? namedType = null;
            if (TryGetReflectedTypeOperand(invocation, out var reflectedType))
                namedType = reflectedType as INamedTypeSymbol;
            var hasKnownType = namedType != null;
            var nameArgument = FindStringArgument(invocation, "name");
            var hasConstantName = TryGetConstantString(nameArgument?.Value, out var name);

            if (!hasKnownType)
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget,
                    $"The runtime Type used by {api} cannot be resolved statically.",
                    api,
                    location);
            }

            if (!hasConstantName)
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.DynamicReflectionName,
                    $"The member name passed to {api} is computed at runtime.",
                    api,
                    location);
            }

            IEnumerable<ISymbol> candidates = hasKnownType
                ? inventory.GetMembers(namedType!, kind)
                : inventory.GetMembers(kind);

            if (hasConstantName)
            {
                var matched = candidates
                    .Where(candidate => NameMatches(candidate, name!))
                    .ToArray();
                if (matched.Length > 0)
                {
                    foreach (var member in matched)
                    {
                        analysis.Preserve(
                            member,
                            RenameSafetyReasonKind.ReflectionMemberName,
                            $"Name is passed to {api}.",
                            api,
                            location);
                    }
                }
                else
                {
                    analysis.Diagnostic(
                        RenameSafetyDiagnosticKind.UnresolvedReflectionName,
                        $"{api} name '{name}' did not resolve to a source declaration.",
                        api,
                        location);

                    if (analysis.Mode == RenameSafetyMode.Strict)
                        PreserveDynamicCandidates(candidates, api, location, analysis);
                }

                return;
            }

            var plausible = analysis.Mode switch
            {
                RenameSafetyMode.Strict => candidates,
                RenameSafetyMode.Balanced => candidates.Where(IsPublicReflectionCandidate),
                _ => Array.Empty<ISymbol>()
            };
            PreserveDynamicCandidates(plausible, api, location, analysis);
        }

        private static void AnalyzeEnumeratingMemberApi(
            IInvocationOperation invocation,
            IMethodSymbol target,
            ReflectedMemberKind kind,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var api = ApiName(target);
            var location = invocation.Syntax.GetLocation();
            IEnumerable<ISymbol> candidates;
            if (TryGetReflectedTypeOperand(invocation, out var reflectedType)
                && reflectedType is INamedTypeSymbol namedType)
            {
                // BindingFlags can widen the surface to non-public members. Keeping
                // all source declarations on a known type is both predictable and
                // substantially narrower than a whole-solution fallback.
                candidates = inventory.GetMembers(namedType, kind);
            }
            else
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget,
                    $"The runtime Type enumerated by {api} cannot be resolved statically.",
                    api,
                    location);
                candidates = analysis.Mode == RenameSafetyMode.Strict
                    ? inventory.GetMembers(kind)
                    : inventory.GetMembers(kind).Where(IsPublicReflectionCandidate);
            }

            foreach (var member in candidates)
            {
                analysis.Preserve(
                    member,
                    RenameSafetyReasonKind.ReflectionMemberEnumeration,
                    $"Member can be enumerated by {api}.",
                    api,
                    location);
            }
        }

        private static void AnalyzeTypeLookup(
            IInvocationOperation invocation,
            IMethodSymbol target,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var api = ApiName(target);
            var location = invocation.Syntax.GetLocation();
            var argument = FindStringArgument(invocation, "typeName");
            if (!TryGetConstantString(argument?.Value, out var typeName))
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.DynamicReflectionName,
                    $"The type name passed to {api} is computed at runtime.",
                    api,
                    location);
                PreserveTypeLookupFallback(inventory, api, location, analysis);
                return;
            }

            var matches = inventory.ResolveTypes(typeName!).ToArray();
            if (matches.Length == 0)
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget,
                    $"{api} type name '{typeName}' did not resolve to a source type.",
                    api,
                    location);
                PreserveTypeLookupFallback(inventory, api, location, analysis);
                return;
            }

            foreach (var match in matches)
            {
                PreserveTypeNameChain(
                    match,
                    RenameSafetyReasonKind.ReflectionTypeName,
                    $"Type name is passed to {api}.",
                    api,
                    location,
                    analysis);
            }
        }

        private static void AnalyzeSerializerInvocation(
            IInvocationOperation invocation,
            IMethodSymbol target,
            SerializationOperation operation,
            SerializerFamily family,
            SourceInventory inventory,
            AnalysisBuilder analysis)
        {
            var api = ApiName(target);
            var location = invocation.Syntax.GetLocation();
            var roots = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);

            foreach (var typeArgument in target.TypeArguments)
            {
                if (typeArgument.TypeKind != TypeKind.TypeParameter)
                    roots.Add(typeArgument);
            }

            foreach (var argument in invocation.Arguments)
            {
                var parameterName = argument.Parameter?.Name;
                if (operation == SerializationOperation.Serialize
                    && IsSerializedValueParameter(parameterName))
                {
                    CollectPayloadTypes(argument.Value, roots);
                    PreserveAnonymousProjectionNames(
                        argument.Value,
                        api,
                        location,
                        analysis);
                }
                else if (operation == SerializationOperation.Deserialize
                    && TryGetTypeOfOperand(argument.Value, out var typeOperand))
                {
                    roots.Add(typeOperand);
                }
            }

            roots.RemoveWhere(IsUnhelpfulRuntimeType);
            if (roots.Count == 0)
            {
                analysis.Diagnostic(
                    RenameSafetyDiagnosticKind.DynamicSerializationType,
                    $"The payload type used by {api} cannot be resolved statically.",
                    api,
                    location);
                PreserveSerializationFallback(
                    inventory,
                    family,
                    operation,
                    api,
                    location,
                    analysis);
                return;
            }

            var visited = new HashSet<string>(StringComparer.Ordinal);
            foreach (var root in roots)
            {
                PreserveSerializationGraph(
                    root,
                    family,
                    operation,
                    inventory,
                    api,
                    location,
                    analysis,
                    visited);
            }
        }

        private static void PreserveEnumMembers(
            INamedTypeSymbol enumType,
            string api,
            Location location,
            AnalysisBuilder analysis)
        {
            foreach (var field in enumType.GetMembers().OfType<IFieldSymbol>().Where(field => field.HasConstantValue))
            {
                analysis.Preserve(
                    field,
                    RenameSafetyReasonKind.EnumNameContract,
                    $"Enum member name is observed by {api}.",
                    api,
                    location);
            }
        }

        private static void PreserveDynamicCandidates(
            IEnumerable<ISymbol> candidates,
            string api,
            Location location,
            AnalysisBuilder analysis)
        {
            foreach (var candidate in candidates)
            {
                analysis.Preserve(
                    candidate,
                    RenameSafetyReasonKind.DynamicReflectionCandidate,
                    $"Plausible target of unresolved {api} reflection.",
                    api,
                    location);
            }
        }

        private static void PreserveTypeLookupFallback(
            SourceInventory inventory,
            string api,
            Location location,
            AnalysisBuilder analysis)
        {
            IEnumerable<INamedTypeSymbol> candidates = analysis.Mode switch
            {
                RenameSafetyMode.Strict => inventory.Types,
                RenameSafetyMode.Balanced => inventory.Types.Where(IsExternallyVisible),
                _ => Array.Empty<INamedTypeSymbol>()
            };

            foreach (var candidate in candidates)
            {
                PreserveTypeNameChain(
                    candidate,
                    RenameSafetyReasonKind.DynamicReflectionCandidate,
                    $"Plausible target of unresolved {api} type lookup.",
                    api,
                    location,
                    analysis);
            }
        }

        private static void PreserveTypeNameChain(
            INamedTypeSymbol type,
            RenameSafetyReasonKind kind,
            string description,
            string? api,
            Location? location,
            AnalysisBuilder analysis)
        {
            for (var current = type; current != null; current = current.ContainingType)
                analysis.Preserve(current, kind, description, api, location);

            for (var current = type.ContainingNamespace;
                 current != null && !current.IsGlobalNamespace;
                 current = current.ContainingNamespace)
            {
                analysis.Preserve(current, kind, description, api, location);
            }
        }

        private static void PreserveSignatureNames(ISymbol member, AnalysisBuilder analysis)
        {
            switch (member)
            {
                case IMethodSymbol method:
                    foreach (var parameter in method.Parameters)
                    {
                        analysis.Preserve(
                            parameter,
                            RenameSafetyReasonKind.ExternallyVisibleApi,
                            "Externally visible parameter name.");
                    }

                    PreserveTypeParameters(method, analysis);
                    break;

                case IPropertySymbol property:
                    foreach (var parameter in property.Parameters)
                    {
                        analysis.Preserve(
                            parameter,
                            RenameSafetyReasonKind.ExternallyVisibleApi,
                            "Externally visible indexer parameter name.");
                    }

                    break;
            }
        }

        private static void PreserveTypeParameters(ISymbol symbol, AnalysisBuilder analysis)
        {
            IEnumerable<ITypeParameterSymbol> parameters = symbol switch
            {
                INamedTypeSymbol type => type.TypeParameters,
                IMethodSymbol method => method.TypeParameters,
                _ => Array.Empty<ITypeParameterSymbol>()
            };

            foreach (var parameter in parameters)
            {
                analysis.Preserve(
                    parameter,
                    RenameSafetyReasonKind.ExternallyVisibleApi,
                    "Externally visible generic parameter name.");
            }
        }

        private static void PreserveSerializationGraph(
            ITypeSymbol type,
            SerializerFamily family,
            SerializationOperation operation,
            SourceInventory inventory,
            string api,
            Location location,
            AnalysisBuilder analysis,
            HashSet<string> visited)
        {
            type = UnwrapPayloadType(type);
            foreach (var typeArgument in GetPayloadTypeArguments(type))
            {
                PreserveSerializationGraph(
                    typeArgument,
                    family,
                    operation,
                    inventory,
                    api,
                    location,
                    analysis,
                    visited);
            }

            if (type is not INamedTypeSymbol namedType || IsUnhelpfulRuntimeType(namedType))
                return;

            var candidateTypes = inventory.GetAssignableSourceTypes(namedType).ToArray();
            if (candidateTypes.Length == 0 && namedType.Locations.Any(source => source.IsInSource))
                candidateTypes = new[] { namedType };

            foreach (var candidate in candidateTypes)
            {
                var key = RenameSafetySymbolKey.Create(candidate);
                if (!visited.Add(key))
                    continue;

                foreach (var member in inventory.GetSerializableMembers(candidate, family))
                {
                    if (ShouldPreserveSerializedMemberName(member, family, operation))
                    {
                        analysis.Preserve(
                            member,
                            RenameSafetyReasonKind.SerializationContract,
                            $"Payload name can be emitted or consumed by {api}.",
                            api,
                            location);
                    }

                    var memberType = member switch
                    {
                        IPropertySymbol property => property.Type,
                        IFieldSymbol field => field.Type,
                        _ => null
                    };
                    if (memberType != null)
                    {
                        PreserveSerializationGraph(
                            memberType,
                            family,
                            operation,
                            inventory,
                            api,
                            location,
                            analysis,
                            visited);
                    }
                }

                if (operation == SerializationOperation.Deserialize
                    && family is SerializerFamily.SystemTextJson
                        or SerializerFamily.NewtonsoftJson)
                {
                    foreach (var constructor in candidate.InstanceConstructors
                                 .Where(constructor => !constructor.IsImplicitlyDeclared))
                    {
                        foreach (var parameter in constructor.Parameters)
                        {
                            if (!HasExplicitSerializedName(parameter, family))
                            {
                                analysis.Preserve(
                                    parameter,
                                    RenameSafetyReasonKind.SerializationContract,
                                    $"Constructor parameter name can be bound by {api}.",
                                    api,
                                    location);
                            }
                        }
                    }
                }
            }
        }

        private static void PreserveSerializationFallback(
            SourceInventory inventory,
            SerializerFamily family,
            SerializationOperation operation,
            string api,
            Location location,
            AnalysisBuilder analysis)
        {
            var members = inventory.GetSerializationFallbackMembers(family, operation, analysis.Mode, () =>
            {
                if (analysis.Mode == RenameSafetyMode.Strict)
                {
                    return inventory.Types.SelectMany(type => type.GetMembers())
                        .Where(member => member is IPropertySymbol or IFieldSymbol);
                }

                if (analysis.Mode == RenameSafetyMode.Aggressive)
                    return Array.Empty<ISymbol>();

                return inventory.Types
                    .SelectMany(type => GetSerializableMembers(type, family))
                    .Where(member => ShouldPreserveSerializedMemberName(member, family, operation));
            });

            foreach (var member in members)
            {
                analysis.Preserve(
                    member,
                    RenameSafetyReasonKind.SerializationContract,
                    $"Plausible payload member for unresolved {api} serialization.",
                    api,
                    location);
            }
        }

        private static IEnumerable<ISymbol> GetSerializableMembers(
            INamedTypeSymbol type,
            SerializerFamily family)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var current = type; current != null; current = current.BaseType)
            {
                foreach (var member in current.GetMembers())
                {
                    if (member.IsStatic || member is not (IPropertySymbol or IFieldSymbol))
                        continue;
                    if (IsIgnoredBySerializer(member, family))
                        continue;

                    if (member.DeclaredAccessibility != Accessibility.Public
                        && !RequiresClrSerializationName(member))
                    {
                        continue;
                    }

                    if (member is IFieldSymbol { IsConst: true })
                        continue;

                    var key = RenameSafetySymbolKey.Create(member);
                    if (seen.Add(key))
                        yield return member;
                }
            }
        }

        private static void CollectPayloadTypes(IOperation operation, ISet<ITypeSymbol> types)
        {
            operation = Unwrap(operation);
            if (operation is IAnonymousObjectCreationOperation anonymous)
            {
                foreach (var initializer in anonymous.Initializers)
                {
                    if (initializer is ISimpleAssignmentOperation assignment)
                        CollectPayloadTypes(assignment.Value, types);
                }

                return;
            }

            if (operation.Type != null)
                types.Add(operation.Type);
        }

        private static void PreserveAnonymousProjectionNames(
            IOperation operation,
            string api,
            Location location,
            AnalysisBuilder analysis)
        {
            operation = Unwrap(operation);
            if (operation is not IAnonymousObjectCreationOperation anonymous)
                return;

            foreach (var initializer in anonymous.Initializers.OfType<ISimpleAssignmentOperation>())
            {
                var value = Unwrap(initializer.Value);
                var source = value switch
                {
                    IPropertyReferenceOperation property => (ISymbol)property.Property,
                    IFieldReferenceOperation field => field.Field,
                    _ => null
                };
                if (source != null
                    && initializer.Syntax is AnonymousObjectMemberDeclaratorSyntax
                    {
                        NameEquals: null
                    })
                {
                    analysis.Preserve(
                        source,
                        RenameSafetyReasonKind.SerializationContract,
                        $"Inferred anonymous projection name is serialized by {api}.",
                        api,
                        location);
                }

                PreserveAnonymousProjectionNames(initializer.Value, api, location, analysis);
            }
        }

        private static ITypeSymbol UnwrapPayloadType(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol array)
                return array.ElementType;

            if (type is INamedTypeSymbol named
                && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                && named.TypeArguments.Length == 1)
            {
                return named.TypeArguments[0];
            }

            return type;
        }

        private static IEnumerable<ITypeSymbol> GetPayloadTypeArguments(ITypeSymbol type)
        {
            if (type is IArrayTypeSymbol array)
                return new[] { array.ElementType };
            if (type is not INamedTypeSymbol named || named.TypeArguments.Length == 0)
                return Array.Empty<ITypeSymbol>();
            return named.TypeArguments.Where(argument => argument.TypeKind != TypeKind.TypeParameter);
        }

        private static bool IsUnhelpfulRuntimeType(ITypeSymbol type)
        {
            return type.TypeKind is TypeKind.TypeParameter or TypeKind.Dynamic
                || type.SpecialType == SpecialType.System_Object
                || type.SpecialType == SpecialType.System_String
                || type.SpecialType == SpecialType.System_Boolean
                || type.SpecialType == SpecialType.System_Byte
                || type.SpecialType == SpecialType.System_SByte
                || type.SpecialType == SpecialType.System_Int16
                || type.SpecialType == SpecialType.System_UInt16
                || type.SpecialType == SpecialType.System_Int32
                || type.SpecialType == SpecialType.System_UInt32
                || type.SpecialType == SpecialType.System_Int64
                || type.SpecialType == SpecialType.System_UInt64
                || type.SpecialType == SpecialType.System_Single
                || type.SpecialType == SpecialType.System_Double
                || type.SpecialType == SpecialType.System_Decimal
                || type.SpecialType == SpecialType.System_Char
                || type.SpecialType == SpecialType.System_DateTime;
        }

        private static bool TryGetSerializerOperation(
            IMethodSymbol method,
            out SerializationOperation operation,
            out SerializerFamily family)
        {
            var type = method.ContainingType?.ToDisplayString();
            var name = method.Name;

            if (type == "System.Text.Json.JsonSerializer")
            {
                family = SerializerFamily.SystemTextJson;
                if (name.StartsWith("Serialize", StringComparison.Ordinal))
                {
                    operation = SerializationOperation.Serialize;
                    return true;
                }

                if (name.StartsWith("Deserialize", StringComparison.Ordinal))
                {
                    operation = SerializationOperation.Deserialize;
                    return true;
                }
            }

            if (type == "Newtonsoft.Json.JsonConvert" || type == "Newtonsoft.Json.JsonSerializer")
            {
                family = SerializerFamily.NewtonsoftJson;
                if (name.StartsWith("Serialize", StringComparison.Ordinal))
                {
                    operation = SerializationOperation.Serialize;
                    return true;
                }

                if (name.StartsWith("Deserialize", StringComparison.Ordinal))
                {
                    operation = SerializationOperation.Deserialize;
                    return true;
                }
            }

            if (type is "System.Web.Script.Serialization.JavaScriptSerializer"
                or "System.Xml.Serialization.XmlSerializer"
                or "System.Runtime.Serialization.DataContractSerializer"
                or "System.Runtime.Serialization.Json.DataContractJsonSerializer")
            {
                family = type switch
                {
                    "System.Web.Script.Serialization.JavaScriptSerializer" => SerializerFamily.JavaScript,
                    "System.Xml.Serialization.XmlSerializer" => SerializerFamily.Xml,
                    _ => SerializerFamily.DataContract
                };
                if (name is "Serialize" or "SerializeObject" or "WriteObject")
                {
                    operation = SerializationOperation.Serialize;
                    return true;
                }

                if (name is "Deserialize" or "DeserializeObject" or "ReadObject")
                {
                    operation = SerializationOperation.Deserialize;
                    return true;
                }
            }

            operation = default;
            family = default;
            return false;
        }

        private static bool IsSerializedValueParameter(string? name)
        {
            return name is "value" or "obj" or "o" or "graph" or "data";
        }

        private static bool RequiresClrSerializationName(ISymbol symbol)
        {
            return symbol.GetAttributes().Any(attribute =>
                SerializationMemberAttributes.Contains(attribute.AttributeClass?.ToDisplayString() ?? string.Empty)
                && !HasExplicitSerializedName(attribute));
        }

        private static bool IsIgnoredBySerializer(ISymbol symbol, SerializerFamily family)
        {
            return symbol.GetAttributes().Any(attribute =>
                IsAttributeForSerializer(attribute, family, isIgnore: true)
                && IsAlwaysIgnoredBySerializer(attribute));
        }

        private static bool IsAlwaysIgnoredBySerializer(AttributeData attribute)
        {
            var attributeName = attribute.AttributeClass?.ToDisplayString() ?? string.Empty;
            if (!SerializationIgnoreAttributes.Contains(attributeName))
                return false;

            if (attributeName != "System.Text.Json.Serialization.JsonIgnoreAttribute")
                return true;

            // JsonIgnore without a Condition is unconditional. Conditional values
            // still expose the implicit CLR name for reads or some writes. The enum's
            // Always value is 1; avoid binding to a particular System.Text.Json binary.
            var condition = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Condition");
            if (condition.Key == null)
                return true;
            return TryConvertToInt64(condition.Value.Value, out var numeric) && numeric == 1;
        }

        private static bool HasExplicitSerializedName(ISymbol symbol, SerializerFamily family)
        {
            return symbol.GetAttributes().Any(attribute =>
                IsAttributeForSerializer(attribute, family, isIgnore: false)
                && HasExplicitSerializedName(attribute));
        }

        private static bool ShouldPreserveSerializedMemberName(
            ISymbol symbol,
            SerializerFamily family,
            SerializationOperation operation)
        {
            if (!HasExplicitSerializedName(symbol, family))
                return true;

            // STJ/Newtonsoft constructor binding uses CLR property/parameter names
            // even when the wire member has an explicit alias.
            return operation == SerializationOperation.Deserialize
                && family is SerializerFamily.SystemTextJson
                    or SerializerFamily.NewtonsoftJson;
        }

        private static bool IsAttributeForSerializer(
            AttributeData attribute,
            SerializerFamily family,
            bool isIgnore)
        {
            var name = attribute.AttributeClass?.ToDisplayString() ?? string.Empty;
            return family switch
            {
                SerializerFamily.SystemTextJson => isIgnore
                    ? name == "System.Text.Json.Serialization.JsonIgnoreAttribute"
                    : name is "System.Text.Json.Serialization.JsonIncludeAttribute"
                        or "System.Text.Json.Serialization.JsonPropertyNameAttribute",
                SerializerFamily.NewtonsoftJson => isIgnore
                    ? name == "Newtonsoft.Json.JsonIgnoreAttribute"
                    : name == "Newtonsoft.Json.JsonPropertyAttribute",
                SerializerFamily.Xml => isIgnore
                    ? name == "System.Xml.Serialization.XmlIgnoreAttribute"
                    : name.StartsWith("System.Xml.Serialization.Xml", StringComparison.Ordinal),
                SerializerFamily.DataContract => isIgnore
                    ? name == "System.Runtime.Serialization.IgnoreDataMemberAttribute"
                    : name == "System.Runtime.Serialization.DataMemberAttribute",
                SerializerFamily.JavaScript => isIgnore
                    ? name == "System.Web.Script.Serialization.ScriptIgnoreAttribute"
                    : false,
                _ => false
            };
        }

        private static bool HasExplicitSerializedName(AttributeData attribute)
        {
            if (attribute.ConstructorArguments.Any(IsNonEmptyString))
                return true;

            return attribute.NamedArguments.Any(argument =>
                IsSerializedNameProperty(argument.Key) && IsNonEmptyString(argument.Value));
        }

        private static bool IsSerializedNameProperty(string name)
        {
            return name is "Name" or "PropertyName" or "ElementName" or "AttributeName"
                or "ArrayName";
        }

        private static bool IsNonEmptyString(TypedConstant constant)
        {
            return constant.Kind == TypedConstantKind.Primitive
                && constant.Value is string text
                && !string.IsNullOrEmpty(text);
        }

        private static bool TryConvertToInt64(object? value, out long numeric)
        {
            try
            {
                if (value != null)
                {
                    numeric = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                    return true;
                }
            }
            catch (Exception exception) when (exception is FormatException
                or InvalidCastException or OverflowException)
            {
                // A malformed or future enum value is conservatively treated as
                // conditional, so the CLR member name remains protected.
            }

            numeric = 0;
            return false;
        }

        private static bool IsTypeLookupApi(IMethodSymbol method)
        {
            if (method.Name != "GetType" || !method.Parameters.Any(parameter => parameter.Type.SpecialType == SpecialType.System_String))
                return false;

            var type = method.ContainingType?.ToDisplayString();
            return type is "System.Type" or "System.Reflection.Assembly" or "System.Reflection.Module";
        }

        private static bool IsStringActivatorApi(IMethodSymbol method)
        {
            return method.ContainingType?.ToDisplayString() == "System.Activator"
                && method.Name == "CreateInstance"
                && method.Parameters.Any(parameter => parameter.Name == "typeName"
                    && parameter.Type.SpecialType == SpecialType.System_String);
        }

        private static IArgumentOperation? FindStringArgument(IInvocationOperation invocation, string preferredName)
        {
            return invocation.Arguments.FirstOrDefault(argument =>
                       argument.Parameter?.Name == preferredName
                       && argument.Parameter.Type.SpecialType == SpecialType.System_String)
                ?? invocation.Arguments.FirstOrDefault(argument =>
                    argument.Parameter?.Type.SpecialType == SpecialType.System_String);
        }

        private static bool TryGetConstantString(IOperation? operation, out string? value)
        {
            operation = operation == null ? null : Unwrap(operation);
            if (operation?.ConstantValue is { HasValue: true, Value: string text })
            {
                value = text;
                return true;
            }

            value = null;
            return false;
        }

        private static bool TryGetTypeOfOperand(IOperation? operation, out ITypeSymbol type)
        {
            if (operation != null && Unwrap(operation) is ITypeOfOperation typeOf)
            {
                type = typeOf.TypeOperand;
                return true;
            }

            type = null!;
            return false;
        }

        private static bool TryGetReflectedTypeOperand(
            IInvocationOperation invocation,
            out ITypeSymbol type)
        {
            if (TryGetTypeOfOperand(invocation.Instance, out type))
                return true;

            foreach (var argument in invocation.Arguments)
            {
                if (argument.Parameter?.Type.ToDisplayString() == "System.Type"
                    && TryGetTypeOfOperand(argument.Value, out type))
                {
                    return true;
                }
            }

            type = null!;
            return false;
        }

        private static IOperation Unwrap(IOperation operation)
        {
            while (operation is IConversionOperation conversion)
                operation = conversion.Operand;
            return operation;
        }

        private static IEnumerable<ISymbol> GetMembers(INamedTypeSymbol type, ReflectedMemberKind kind)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            IEnumerable<INamedTypeSymbol> types = kind == ReflectedMemberKind.NestedType
                ? new[] { type }
                : GetTypeHierarchy(type);

            foreach (var current in types)
            {
                foreach (var member in current.GetMembers())
                {
                    if (!MemberKindMatches(member, kind))
                    {
                        continue;
                    }

                    // Accessors are returned as methods by reflection, but the
                    // property/event is the declaration actually renamed by RoX.
                    var canonical = RenameSafetySymbolKey.Canonicalize(member);
                    if (!canonical.Locations.Any(location => location.IsInSource))
                        continue;

                    var key = RenameSafetySymbolKey.Create(canonical);
                    if (seen.Add(key))
                        yield return canonical;
                }
            }
        }

        private static IEnumerable<INamedTypeSymbol> GetTypeHierarchy(INamedTypeSymbol type)
        {
            var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
            for (var current = type; current != null; current = current.BaseType)
            {
                if (seen.Add(current))
                    yield return current;
            }

            foreach (var contract in type.AllInterfaces)
            {
                if (seen.Add(contract))
                    yield return contract;
            }
        }

        private static bool MemberKindMatches(ISymbol member, ReflectedMemberKind kind)
        {
            return kind switch
            {
                ReflectedMemberKind.Method => member is IMethodSymbol method
                    && method.MethodKind is MethodKind.Ordinary
                        or MethodKind.PropertyGet
                        or MethodKind.PropertySet
                        or MethodKind.EventAdd
                        or MethodKind.EventRemove,
                ReflectedMemberKind.Property => member is IPropertySymbol,
                ReflectedMemberKind.Field => member is IFieldSymbol,
                ReflectedMemberKind.Event => member is IEventSymbol,
                ReflectedMemberKind.NestedType => member is INamedTypeSymbol,
                ReflectedMemberKind.Any => member is IMethodSymbol or IPropertySymbol
                    or IFieldSymbol or IEventSymbol or INamedTypeSymbol,
                _ => false
            };
        }

        private static bool NameMatches(ISymbol symbol, string requestedName)
        {
            if (string.Equals(symbol.Name, requestedName, StringComparison.Ordinal)
                || string.Equals(symbol.MetadataName, requestedName, StringComparison.Ordinal)
                || string.Equals(symbol.Name, requestedName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (symbol is IPropertySymbol property)
            {
                return string.Equals("get_" + property.Name, requestedName, StringComparison.Ordinal)
                    || string.Equals("set_" + property.Name, requestedName, StringComparison.Ordinal);
            }

            if (symbol is IEventSymbol @event)
            {
                return string.Equals("add_" + @event.Name, requestedName, StringComparison.Ordinal)
                    || string.Equals("remove_" + @event.Name, requestedName, StringComparison.Ordinal);
            }

            return false;
        }

        private static bool IsExternallyVisible(ISymbol symbol)
        {
            if (symbol is INamespaceSymbol)
                return true;

            if (symbol is IParameterSymbol or ITypeParameterSymbol)
                return symbol.ContainingSymbol != null && IsExternallyVisible(symbol.ContainingSymbol);

            var accessibility = symbol.DeclaredAccessibility;
            var visibleAccessibility = accessibility is Accessibility.Public
                or Accessibility.Protected
                or Accessibility.ProtectedOrInternal;
            if (!visibleAccessibility)
                return false;

            return symbol.ContainingType == null || IsExternallyVisible(symbol.ContainingType);
        }

        private static bool IsPublicReflectionCandidate(ISymbol symbol)
        {
            return symbol.DeclaredAccessibility is Accessibility.Public
                or Accessibility.Protected
                or Accessibility.ProtectedOrInternal;
        }

        private static Location? FirstSourceLocation(ISymbol symbol)
        {
            return symbol.Locations.FirstOrDefault(location => location.IsInSource);
        }

        private static string ApiName(IMethodSymbol method)
        {
            return $"{method.ContainingType?.ToDisplayString()}.{method.Name}";
        }

        private enum ReflectedMemberKind
        {
            Method,
            Property,
            Field,
            Event,
            NestedType,
            Any
        }

        private enum SerializationOperation
        {
            Serialize,
            Deserialize
        }

        private enum SerializerFamily
        {
            SystemTextJson,
            NewtonsoftJson,
            Xml,
            DataContract,
            JavaScript
        }

        private sealed class AnalysisBuilder
        {
            private readonly HashSet<string> _preserved = new(StringComparer.Ordinal);
            private readonly Dictionary<string, List<RenameSafetyReason>> _reasons = new(StringComparer.Ordinal);

            // The same members are preserved again by every reflection call RoX cannot
            // resolve. These keep that repeat work constant: which reasons a symbol
            // already has, and which declarations drive its name.
            private readonly Dictionary<string, HashSet<RenameSafetyReason>> _reasonSets = new(StringComparer.Ordinal);
            private readonly Dictionary<ISymbol, ISymbol[]> _renameDrivers = new(SymbolEqualityComparer.Default);
            private readonly List<RenameSafetyDiagnostic> _diagnostics = new();

            public AnalysisBuilder(RenameSafetyMode mode)
            {
                Mode = mode;
            }

            public RenameSafetyMode Mode { get; }

            public void Preserve(
                ISymbol symbol,
                RenameSafetyReasonKind kind,
                string description,
                string? api = null,
                Location? location = null)
            {
                if (Mode == RenameSafetyMode.Aggressive)
                    return;

                symbol = RenameSafetySymbolKey.Canonicalize(symbol);
                PreserveCore(symbol, kind, description, api, location);

                // Override and interface implementations inherit the name assigned
                // to their base/contract declaration. Preserve those rename-map
                // drivers as well, otherwise protecting only the observed derived
                // member would have no effect.
                if (!_renameDrivers.TryGetValue(symbol, out var drivers))
                {
                    drivers = GetRenameDrivers(symbol).ToArray();
                    _renameDrivers.Add(symbol, drivers);
                }

                foreach (var driver in drivers)
                    PreserveCore(driver, kind, description, api, location);
            }

            private void PreserveCore(
                ISymbol symbol,
                RenameSafetyReasonKind kind,
                string description,
                string? api,
                Location? location)
            {
                symbol = RenameSafetySymbolKey.Canonicalize(symbol);
                if (symbol is not INamespaceSymbol
                    && !symbol.Locations.Any(candidate => candidate.IsInSource))
                {
                    return;
                }

                var key = RenameSafetySymbolKey.Create(symbol);
                _preserved.Add(key);
                if (!_reasons.TryGetValue(key, out var reasons))
                {
                    reasons = new List<RenameSafetyReason>();
                    _reasons.Add(key, reasons);
                    _reasonSets.Add(key, new HashSet<RenameSafetyReason>());
                }

                var source = location ?? FirstSourceLocation(symbol);
                var reason = new RenameSafetyReason(
                    kind,
                    key,
                    description,
                    api,
                    source?.SourceTree?.FilePath,
                    source?.SourceSpan);
                if (_reasonSets[key].Add(reason))
                    reasons.Add(reason);
            }

            private static IEnumerable<ISymbol> GetRenameDrivers(ISymbol symbol)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var pending = new Stack<ISymbol>();
                pending.Push(symbol);

                while (pending.Count > 0)
                {
                    var current = RenameSafetySymbolKey.Canonicalize(pending.Pop());
                    foreach (var related in GetImmediateRenameDrivers(current))
                    {
                        var canonical = RenameSafetySymbolKey.Canonicalize(related);
                        var key = RenameSafetySymbolKey.Create(canonical);
                        if (!seen.Add(key))
                            continue;

                        yield return canonical;
                        pending.Push(canonical);
                    }
                }
            }

            private static IEnumerable<ISymbol> GetImmediateRenameDrivers(ISymbol symbol)
            {
                switch (symbol)
                {
                    case IMethodSymbol method:
                        if (method.OverriddenMethod != null)
                            yield return method.OverriddenMethod;
                        foreach (var contract in method.ExplicitInterfaceImplementations)
                            yield return contract;
                        break;

                    case IPropertySymbol property:
                        if (property.OverriddenProperty != null)
                            yield return property.OverriddenProperty;
                        foreach (var contract in property.ExplicitInterfaceImplementations)
                            yield return contract;
                        break;

                    case IEventSymbol @event:
                        if (@event.OverriddenEvent != null)
                            yield return @event.OverriddenEvent;
                        foreach (var contract in @event.ExplicitInterfaceImplementations)
                            yield return contract;
                        break;
                }

                if (symbol.ContainingType == null)
                    yield break;

                foreach (var contractType in symbol.ContainingType.AllInterfaces)
                {
                    foreach (var contractMember in contractType.GetMembers())
                    {
                        var implementation = symbol.ContainingType
                            .FindImplementationForInterfaceMember(contractMember);
                        if (implementation != null
                            && SymbolEqualityComparer.Default.Equals(
                                RenameSafetySymbolKey.Canonicalize(implementation),
                                symbol))
                        {
                            yield return contractMember;
                        }
                    }
                }
            }

            public void Diagnostic(
                RenameSafetyDiagnosticKind kind,
                string message,
                string? api,
                Location? location)
            {
                var id = kind switch
                {
                    RenameSafetyDiagnosticKind.DynamicReflectionName => "ROXREN001",
                    RenameSafetyDiagnosticKind.UnresolvedReflectionTarget => "ROXREN002",
                    RenameSafetyDiagnosticKind.UnresolvedReflectionName => "ROXREN003",
                    RenameSafetyDiagnosticKind.DynamicSerializationType => "ROXREN004",
                    _ => "ROXREN000"
                };
                _diagnostics.Add(new RenameSafetyDiagnostic(
                    kind,
                    id,
                    message,
                    api,
                    location?.SourceTree?.FilePath,
                    location?.SourceSpan));
            }

            public RenameSafetyAnalysisResult ToResult()
            {
                return new RenameSafetyAnalysisResult(Mode, _preserved, _reasons, _diagnostics);
            }
        }

        private sealed class SourceInventory
        {
            private readonly IReadOnlyList<Compilation> _compilations;
            private readonly Dictionary<string, List<INamedTypeSymbol>> _typesByName;
            private readonly Dictionary<string, INamedTypeSymbol> _typesByIdentity;

            // Member lists are asked for once per reflection call site and do not
            // change during an analysis.
            private readonly Dictionary<ReflectedMemberKind, ISymbol[]> _membersByKind = new();
            private readonly Dictionary<(ReflectedMemberKind Kind, string TypeIdentity), ISymbol[]> _membersByType = new();
            private readonly Dictionary<string, INamedTypeSymbol[]> _assignableByIdentity = new(StringComparer.Ordinal);
            private readonly Dictionary<SerializerFamily, Dictionary<INamedTypeSymbol, ISymbol[]>> _serializableMembers = new();
            private readonly Dictionary<(SerializerFamily, SerializationOperation, RenameSafetyMode), ISymbol[]>
                _serializationFallbackMembers = new();

            private SourceInventory(
                IReadOnlyList<Compilation> compilations,
                IReadOnlyList<INamedTypeSymbol> types,
                Dictionary<string, List<INamedTypeSymbol>> typesByName,
                Dictionary<string, INamedTypeSymbol> typesByIdentity)
            {
                _compilations = compilations;
                Types = types;
                _typesByName = typesByName;
                _typesByIdentity = typesByIdentity;
            }

            public IReadOnlyList<INamedTypeSymbol> Types { get; }

            public static SourceInventory Create(IEnumerable<Compilation> compilations)
            {
                var compilationList = compilations.ToArray();
                var types = new List<INamedTypeSymbol>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var compilation in compilationList)
                    CollectTypes(compilation.Assembly.GlobalNamespace, types, seen);

                var lookup = new Dictionary<string, List<INamedTypeSymbol>>(StringComparer.Ordinal);
                foreach (var type in types)
                {
                    foreach (var name in GetLookupNames(type))
                    {
                        if (!lookup.TryGetValue(name, out var matches))
                        {
                            matches = new List<INamedTypeSymbol>();
                            lookup.Add(name, matches);
                        }

                        matches.Add(type);
                    }
                }

                var identities = types.ToDictionary(
                    GetTypeIdentity,
                    type => type,
                    StringComparer.Ordinal);

                return new SourceInventory(compilationList, types, lookup, identities);
            }

            public IEnumerable<ISymbol> GetMembers(ReflectedMemberKind kind)
            {
                if (!_membersByKind.TryGetValue(kind, out var members))
                {
                    members = EnumerateMembers(kind).ToArray();
                    _membersByKind.Add(kind, members);
                }

                return members;
            }

            public IEnumerable<ISymbol> GetMembers(
                INamedTypeSymbol type,
                ReflectedMemberKind kind)
            {
                var cacheKey = (kind, GetTypeIdentity(type));
                if (!_membersByType.TryGetValue(cacheKey, out var members))
                {
                    members = EnumerateMembers(type, kind).ToArray();
                    _membersByType.Add(cacheKey, members);
                }

                return members;
            }

            private IEnumerable<ISymbol> EnumerateMembers(ReflectedMemberKind kind)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var type in Types)
                {
                    foreach (var member in ReflectionContractAnalyzer.GetMembers(type, kind))
                    {
                        var key = RenameSafetySymbolKey.Create(member);
                        if (seen.Add(key))
                            yield return member;
                    }
                }
            }

            private IEnumerable<ISymbol> EnumerateMembers(
                INamedTypeSymbol type,
                ReflectedMemberKind kind)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var sourceType in ResolveSourceTypes(type))
                {
                    foreach (var member in ReflectionContractAnalyzer.GetMembers(sourceType, kind))
                    {
                        var key = RenameSafetySymbolKey.Create(member);
                        if (seen.Add(key))
                            yield return member;
                    }
                }
            }

            public IEnumerable<INamedTypeSymbol> ResolveSourceTypes(INamedTypeSymbol type)
            {
                var identity = GetTypeIdentity(type);
                if (_typesByIdentity.TryGetValue(identity, out var sourceType))
                    yield return sourceType;
            }

            public IEnumerable<INamedTypeSymbol> ResolveTypes(string reflectionName)
            {
                var normalized = NormalizeReflectionTypeName(reflectionName);
                var seen = new HashSet<string>(StringComparer.Ordinal);

                foreach (var compilation in _compilations)
                {
                    var direct = compilation.GetTypeByMetadataName(normalized);
                    if (direct != null && direct.Locations.Any(location => location.IsInSource))
                    {
                        var key = RenameSafetySymbolKey.Create(direct);
                        if (seen.Add(key))
                            yield return direct;
                    }
                }

                if (_typesByName.TryGetValue(normalized, out var matches))
                {
                    foreach (var match in matches)
                    {
                        var key = RenameSafetySymbolKey.Create(match);
                        if (seen.Add(key))
                            yield return match;
                    }
                }
            }

            public IEnumerable<INamedTypeSymbol> GetAssignableSourceTypes(INamedTypeSymbol baseType)
            {
                var baseIdentity = GetTypeIdentity(baseType.OriginalDefinition);
                if (!_assignableByIdentity.TryGetValue(baseIdentity, out var assignable))
                {
                    assignable = Types.Where(candidate => IsSameOrDerived(candidate, baseIdentity)).ToArray();
                    _assignableByIdentity.Add(baseIdentity, assignable);
                }

                return assignable;
            }

            /// <summary>
            /// The serializable members of a type for one serializer family, in the
            /// order <see cref="ReflectionContractAnalyzer.GetSerializableMembers"/>
            /// yields them.
            /// </summary>
            public ISymbol[] GetSerializableMembers(INamedTypeSymbol type, SerializerFamily family)
            {
                // Keyed by the type as given, not by its definition: the members of
                // Wrapper<A> and Wrapper<B> have different types, and the caller
                // follows those types.
                if (!_serializableMembers.TryGetValue(family, out var byType))
                {
                    byType = new Dictionary<INamedTypeSymbol, ISymbol[]>(SymbolEqualityComparer.Default);
                    _serializableMembers.Add(family, byType);
                }

                if (!byType.TryGetValue(type, out var members))
                {
                    members = ReflectionContractAnalyzer.GetSerializableMembers(type, family).ToArray();
                    byType.Add(type, members);
                }

                return members;
            }

            /// <summary>
            /// The members an unresolved serializer call may name. They depend on the
            /// serializer and the direction, not on the call site.
            /// </summary>
            public ISymbol[] GetSerializationFallbackMembers(
                SerializerFamily family,
                SerializationOperation operation,
                RenameSafetyMode mode,
                Func<IEnumerable<ISymbol>> enumerate)
            {
                var cacheKey = (family, operation, mode);
                if (!_serializationFallbackMembers.TryGetValue(cacheKey, out var members))
                {
                    members = enumerate().ToArray();
                    _serializationFallbackMembers.Add(cacheKey, members);
                }

                return members;
            }

            private static bool IsSameOrDerived(INamedTypeSymbol candidate, string baseIdentity)
            {
                if (GetTypeIdentity(candidate.OriginalDefinition) == baseIdentity)
                    return true;

                for (var current = candidate.BaseType; current != null; current = current.BaseType)
                {
                    if (GetTypeIdentity(current.OriginalDefinition) == baseIdentity)
                        return true;
                }

                return candidate.AllInterfaces.Any(contract =>
                    GetTypeIdentity(contract.OriginalDefinition) == baseIdentity);
            }

            // Formatting an assembly identity and a metadata name is slow, and one
            // serializer call site compares every source type's whole hierarchy.
            private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<INamedTypeSymbol, string>
                TypeIdentities = new();

            private static string GetTypeIdentity(INamedTypeSymbol type)
            {
                return TypeIdentities.GetValue(type.OriginalDefinition, static definition =>
                {
                    var assembly = definition.ContainingAssembly?.Identity.ToString() ?? string.Empty;
                    return assembly + "|" + GetMetadataName(definition, nestedSeparator: '+');
                });
            }

            private static void CollectTypes(
                INamespaceSymbol namespaceSymbol,
                ICollection<INamedTypeSymbol> types,
                ISet<string> seen)
            {
                foreach (var child in namespaceSymbol.GetNamespaceMembers())
                    CollectTypes(child, types, seen);
                foreach (var type in namespaceSymbol.GetTypeMembers())
                    CollectType(type, types, seen);
            }

            private static void CollectType(
                INamedTypeSymbol type,
                ICollection<INamedTypeSymbol> types,
                ISet<string> seen)
            {
                if (type.Locations.Any(location => location.IsInSource))
                {
                    var key = RenameSafetySymbolKey.Create(type);
                    if (seen.Add(key))
                        types.Add(type);
                }

                foreach (var nested in type.GetTypeMembers())
                    CollectType(nested, types, seen);
            }

            private static IEnumerable<string> GetLookupNames(INamedTypeSymbol type)
            {
                var metadataName = GetMetadataName(type, nestedSeparator: '+');
                yield return metadataName;
                yield return metadataName.Replace('+', '.');
                yield return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
                yield return type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                    .Replace("global::", string.Empty, StringComparison.Ordinal);
            }

            private static string GetMetadataName(INamedTypeSymbol type, char nestedSeparator)
            {
                if (type.ContainingType != null)
                    return GetMetadataName(type.ContainingType, nestedSeparator) + nestedSeparator + type.MetadataName;

                var namespaceName = type.ContainingNamespace?.ToDisplayString();
                return string.IsNullOrEmpty(namespaceName)
                    ? type.MetadataName
                    : namespaceName + "." + type.MetadataName;
            }

            private static string NormalizeReflectionTypeName(string value)
            {
                value = value.Trim();
                var bracketDepth = 0;
                for (var index = 0; index < value.Length; index++)
                {
                    switch (value[index])
                    {
                        case '[':
                            bracketDepth++;
                            break;
                        case ']':
                            bracketDepth--;
                            break;
                        case ',' when bracketDepth == 0:
                            return value[..index].Trim();
                    }
                }

                return value;
            }
        }
    }
}
