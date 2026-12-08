using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.DelegateProxy
{
    internal enum ProxyCallKind
    {
        Method,
        Constructor
    }

    internal sealed class CollectedInvocation
    {
        public ProxyCallKind Kind { get; init; }
        public int SpanStart { get; init; }
        public int SpanEnd { get; init; }
        public string MethodKey { get; init; } = "";
        public bool IsStatic { get; init; }
        public string ContainingTypeDisplay { get; init; } = "";
        public string MethodName { get; init; } = "";
        public string ReturnTypeDisplay { get; init; } = "";
        public bool ReturnsVoid { get; init; }
        public List<string> ParameterTypeDisplays { get; init; } = new();

        // False when the thunk signature involves a ref-like type. Such calls keep the
        // direct wrapper shape and are never placed in a computed call table.
        public bool TableCompatible { get; init; }
    }

    public readonly struct CallSiteInfo
    {
        public int SpanStart { get; }
        public int SpanEnd { get; }
        public string WrapperName { get; }
        public bool IsStatic { get; }
        internal ProxyCallKind Kind { get; }

        // Table shape only: WrapperName is the table accessor and TableSeed the
        // call-site constant it resolves to the callee's slot.
        internal bool UsesTable { get; }
        internal int TableSeed { get; }

        internal CallSiteInfo(
            int spanStart,
            int spanEnd,
            string wrapperName,
            bool isStatic,
            ProxyCallKind kind)
        {
            SpanStart = spanStart;
            SpanEnd = spanEnd;
            WrapperName = wrapperName;
            IsStatic = isStatic;
            Kind = kind;
            UsesTable = false;
            TableSeed = 0;
        }

        internal CallSiteInfo(
            int spanStart,
            int spanEnd,
            string accessorName,
            bool isStatic,
            ProxyCallKind kind,
            int tableSeed)
        {
            SpanStart = spanStart;
            SpanEnd = spanEnd;
            WrapperName = accessorName;
            IsStatic = isStatic;
            Kind = kind;
            UsesTable = true;
            TableSeed = tableSeed;
        }
    }

    public class InvocationCollector : CSharpSyntaxWalker
    {
        private readonly SemanticModel _model;
        private readonly int _probability;
        private readonly ObfuscationTargetPolicy? _targetPolicy;
        private readonly DocumentId? _documentId;
        private List<(int Start, int End)>? _conditionalRegions;

        private static readonly SymbolDisplayFormat QualifiedFormat = new(
            globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Included,
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.ExpandNullable);

        internal Dictionary<int, CollectedInvocation> Collected { get; } = new();
        public int EligibleCount { get; private set; }

        public InvocationCollector(SemanticModel model, int probability)
            : this(model, probability, targetPolicy: null, documentId: null)
        {
        }

        public InvocationCollector(
            SemanticModel model,
            int probability,
            ObfuscationTargetPolicy? targetPolicy,
            DocumentId? documentId)
        {
            if (targetPolicy != null && documentId == null)
                throw new ArgumentNullException(nameof(documentId));

            _model = model;
            _probability = probability;
            _targetPolicy = targetPolicy;
            _documentId = documentId;
        }

        // True when the node sits inside a #if/#endif region. RoX parses with one set of
        // preprocessor symbols (e.g. DEBUG), so such code may be excluded under another
        // build configuration; lifting references out of it into an always-compiled proxy
        // table would dangle (CS0234). Computed once per document.
        private bool IsInConditionalRegion(SyntaxNode node)
        {
            _conditionalRegions ??= ComputeConditionalRegions(node.SyntaxTree.GetRoot());

            var position = node.SpanStart;
            foreach (var (start, end) in _conditionalRegions)
            {
                if (position >= start && position < end)
                    return true;
            }

            return false;
        }

        private static List<(int Start, int End)> ComputeConditionalRegions(SyntaxNode root)
        {
            var regions = new List<(int Start, int End)>();
            var open = new Stack<int>();

            foreach (var trivia in root.DescendantTrivia(descendIntoTrivia: true))
            {
                if (trivia.IsKind(SyntaxKind.IfDirectiveTrivia))
                {
                    open.Push(trivia.SpanStart);
                }
                else if (trivia.IsKind(SyntaxKind.EndIfDirectiveTrivia) && open.Count > 0)
                {
                    regions.Add((open.Pop(), trivia.Span.End));
                }
            }

            return regions;
        }

        public override void VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            base.VisitInvocationExpression(node);

            if (_targetPolicy != null
                && !_targetPolicy.IsSelected(
                    _documentId,
                    node,
                    _model,
                    "delegate-proxy",
                    enabledByDefault: true))
            {
                return;
            }

            var method = _model.GetSymbolInfo(node).Symbol as IMethodSymbol;
            if (method == null || !IsEligibleMethodCall(node, method))
                return;

            AddCollectedCall(node, method, ProxyCallKind.Method);
        }

        public override void VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            base.VisitObjectCreationExpression(node);

            if (_targetPolicy != null
                && !_targetPolicy.IsSelected(
                    _documentId,
                    node,
                    _model,
                    "delegate-proxy",
                    enabledByDefault: true))
            {
                return;
            }

            var ctor = _model.GetSymbolInfo(node).Symbol as IMethodSymbol;
            if (ctor == null || !IsEligibleConstructorCall(node, ctor))
                return;

            AddCollectedCall(node, ctor, ProxyCallKind.Constructor);
        }

        private void AddCollectedCall(ExpressionSyntax node, IMethodSymbol method, ProxyCallKind kind)
        {
            EligibleCount++;

            if (!RNG.Roll(_probability))
                return;

            var containingType = method.ContainingType.ToDisplayString(QualifiedFormat);
            var returnType = kind == ProxyCallKind.Constructor
                ? containingType
                : method.ReturnsVoid
                    ? "void"
                    : method.ReturnType.ToDisplayString(QualifiedFormat);
            var paramTypes = method.Parameters
                .Select(p => p.Type.ToDisplayString(QualifiedFormat))
                .ToList();

            var methodKey = kind == ProxyCallKind.Constructor
                ? $"ctor::{containingType}({string.Join(", ", paramTypes)})->{returnType}"
                : $"method::{containingType}::{method.Name}({string.Join(", ", paramTypes)})->{returnType}";

            var testCode = BuildProxyMembersCode("_t", new CollectedInvocation
            {
                Kind = kind,
                IsStatic = method.IsStatic,
                ContainingTypeDisplay = containingType,
                MethodName = method.Name,
                ReturnTypeDisplay = returnType,
                ReturnsVoid = method.ReturnsVoid && kind == ProxyCallKind.Method,
                ParameterTypeDisplays = paramTypes
            });

            if (!ProxyMembersParseCleanly(testCode))
                return;

            Collected[node.SpanStart] = new CollectedInvocation
            {
                Kind = kind,
                SpanStart = node.SpanStart,
                SpanEnd = node.Span.End,
                MethodKey = methodKey,
                IsStatic = method.IsStatic,
                ContainingTypeDisplay = containingType,
                MethodName = method.Name,
                ReturnTypeDisplay = returnType,
                ReturnsVoid = method.ReturnsVoid && kind == ProxyCallKind.Method,
                ParameterTypeDisplays = paramTypes,
                TableCompatible = IsTableCompatible(method, kind)
            };
        }

        // The table shape stores delegates in an array and hands them out through a
        // generated accessor. Signatures that involve a ref-like type stay on the
        // direct wrapper, which is the shape this pass has always emitted for them.
        private static bool IsTableCompatible(IMethodSymbol method, ProxyCallKind kind)
        {
            if (kind == ProxyCallKind.Constructor || !method.IsStatic)
            {
                if (ContainsRefLikeType(method.ContainingType))
                    return false;
            }

            if (kind == ProxyCallKind.Method && !method.ReturnsVoid && ContainsRefLikeType(method.ReturnType))
                return false;

            return !method.Parameters.Any(p => ContainsRefLikeType(p.Type));
        }

        private static bool ContainsRefLikeType(ITypeSymbol type)
        {
            if (type.IsRefLikeType)
                return true;

            return type switch
            {
                IArrayTypeSymbol array => ContainsRefLikeType(array.ElementType),
                INamedTypeSymbol named => named.TypeArguments.Any(ContainsRefLikeType)
                    || (named.ContainingType != null && ContainsRefLikeType(named.ContainingType)),
                _ => false,
            };
        }

        private bool IsEligibleMethodCall(InvocationExpressionSyntax node, IMethodSymbol method)
        {
            if (IsCompileTimeRequiredContext(node))
                return false;

            // The call may reference types/members that only exist under the build
            // configuration RoX analyzed (e.g. #if DEBUG). The proxy wrapper is emitted
            // in an always-compiled table, so it would dangle in other configurations.
            if (IsInConditionalRegion(node))
                return false;

            if (method.MethodKind == MethodKind.DelegateInvoke)
                return false;

            if (method.ContainingType.TypeKind == TypeKind.Delegate)
                return false;

            if (!IsEligibleCallable(method))
                return false;

            if (method.IsExtensionMethod)
                return false;

            // Instance methods on a value type are proxied by passing the receiver by
            // value, so any mutation of `this` is lost (e.g. List<T>.Enumerator.MoveNext()
            // would never advance). `readonly` members cannot mutate the receiver, so
            // those remain safe to proxy.
            if (!method.IsStatic && method.ContainingType.IsValueType && !method.IsReadOnly)
                return false;

            if (node.ArgumentList.Arguments.Count != method.Parameters.Length)
                return false;

            if (node.ArgumentList.Arguments.Any(a => a.NameColon != null))
                return false;

            if (node.Expression is MemberBindingExpressionSyntax)
                return false;

            if (node.Ancestors().OfType<ConditionalAccessExpressionSyntax>().Any(ca =>
                ca.WhenNotNull.Span.Contains(node.Span)))
                return false;

            if (node.Expression is MemberAccessExpressionSyntax ma &&
                ma.Expression is BaseExpressionSyntax)
                return false;

            if (node.Expression.DescendantNodesAndSelf()
                .OfType<InvocationExpressionSyntax>().Any())
                return false;

            return !Collected.ContainsKey(node.SpanStart);
        }

        private bool IsEligibleConstructorCall(ObjectCreationExpressionSyntax node, IMethodSymbol ctor)
        {
            if (IsCompileTimeRequiredContext(node))
                return false;

            if (IsInConditionalRegion(node))
                return false;

            if (node.Initializer != null)
                return false;

            if (!IsEligibleCallable(ctor))
                return false;

            var argCount = node.ArgumentList?.Arguments.Count ?? 0;
            if (argCount != ctor.Parameters.Length)
                return false;

            if (node.ArgumentList?.Arguments.Any(a => a.NameColon != null) == true)
                return false;

            if (node.Ancestors().OfType<ConditionalAccessExpressionSyntax>().Any(ca =>
                ca.WhenNotNull.Span.Contains(node.Span)))
                return false;

            return !Collected.ContainsKey(node.SpanStart);
        }

        private static bool IsCompileTimeRequiredContext(SyntaxNode node)
        {
            if (node.Ancestors().OfType<AttributeArgumentSyntax>().Any())
                return true;

            if (node.AncestorsAndSelf().OfType<EqualsValueClauseSyntax>()
                .Any(evc => evc.Parent is ParameterSyntax))
                return true;

            if (node.Ancestors().OfType<CaseSwitchLabelSyntax>().Any())
                return true;

            if (node.Ancestors().OfType<CasePatternSwitchLabelSyntax>().Any())
                return true;

            return false;
        }

        private static bool IsEligibleCallable(IMethodSymbol method)
        {
            if (method.IsGenericMethod)
                return false;

            if (!IsCallableAccessibility(method.DeclaredAccessibility))
                return false;

            if (!IsUsableType(method.ContainingType))
                return false;

            if (!method.ReturnsVoid && !IsUsableType(method.ReturnType))
                return false;

            if (method.Parameters.Any(p => p.RefKind != RefKind.None || p.IsParams || !IsUsableType(p.Type)))
                return false;

            if (method.RefKind != RefKind.None)
                return false;

            if (method.IsExtern)
                return false;

            if (method.GetAttributes().Any(a =>
                a.AttributeClass?.Name is "DllImportAttribute" or "LibraryImportAttribute"))
                return false;

            return !method.IsAbstract;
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

            // A constructed framework type can look valid while one of its type
            // arguments is unresolved (for example Channel<MissingMetadataType>).
            // Emitting that partially qualified error symbol into the always-compiled
            // proxy table turns a tolerable workspace-resolution gap into CS0246.
            // Fail closed and leave the original call in place unless the complete
            // recursive type graph is usable.
            if (type.TypeArguments.Any(argument => !IsUsableType(argument)))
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

        private static bool ProxyMembersParseCleanly(string code)
        {
            return DelegateProxyPass.ParseProxyMembers(code).Count > 0;
        }

        private static string BuildProxyMembersCode(string proxyName, CollectedInvocation inv)
        {
            return DelegateProxyPass.BuildProxyMembersCode(proxyName, inv);
        }
    }

    public class CallSiteRewriter : CSharpSyntaxRewriter
    {
        private readonly Dictionary<int, CallSiteInfo> _callSiteMap;
        private readonly string _tableClassName;
        private const string AnnotationKind = "DelegateProxy";

        public int RewrittenCount { get; private set; }

        public CallSiteRewriter(Dictionary<int, CallSiteInfo> callSiteMap, string tableClassName)
        {
            _callSiteMap = callSiteMap;
            _tableClassName = tableClassName;
        }

        public override SyntaxNode? VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            node = (InvocationExpressionSyntax)base.VisitInvocationExpression(node)!;

            if (!TryGetCallSite(node, ProxyCallKind.Method, out var info))
                return node;

            var newExpr = BuildTargetExpression(info)
                .WithTriviaFrom(node.Expression);

            ArgumentListSyntax newArgs;
            if (info.IsStatic)
            {
                newArgs = node.ArgumentList;
            }
            else
            {
                var instanceExpr = node.Expression is MemberAccessExpressionSyntax mas
                    ? mas.Expression
                    : (ExpressionSyntax)ThisExpression();

                var argList = new List<ArgumentSyntax>
                {
                    Argument(instanceExpr.WithoutTrivia())
                };
                argList.AddRange(node.ArgumentList.Arguments);
                newArgs = ArgumentList(SeparatedList(argList));
            }

            RewrittenCount++;

            return node
                .WithExpression(newExpr)
                .WithArgumentList(newArgs)
                .WithoutAnnotations(AnnotationKind);
        }

        public override SyntaxNode? VisitObjectCreationExpression(ObjectCreationExpressionSyntax node)
        {
            node = (ObjectCreationExpressionSyntax)base.VisitObjectCreationExpression(node)!;

            if (!TryGetCallSite(node, ProxyCallKind.Constructor, out var info))
                return node;

            var newExpr = BuildTargetExpression(info);

            RewrittenCount++;

            return InvocationExpression(newExpr, node.ArgumentList ?? ArgumentList())
                .WithTriviaFrom(node)
                .WithoutAnnotations(AnnotationKind);
        }

        // Direct shape: `Table.Wrapper`. Table shape: `Table.Accessor(seed)`. Either
        // way the result is a delegate the caller invokes with the original arguments.
        private ExpressionSyntax BuildTargetExpression(CallSiteInfo info)
        {
            var member = MemberAccessExpression(
                SyntaxKind.SimpleMemberAccessExpression,
                IdentifierName(_tableClassName),
                IdentifierName(info.WrapperName));

            if (!info.UsesTable)
                return member;

            return InvocationExpression(
                member,
                ArgumentList(SingletonSeparatedList(Argument(
                    LiteralExpression(
                        SyntaxKind.NumericLiteralExpression,
                        Literal(info.TableSeed))))));
        }

        private bool TryGetCallSite(SyntaxNode node, ProxyCallKind kind, out CallSiteInfo info)
        {
            info = default;

            var annotation = node.GetAnnotations(AnnotationKind).FirstOrDefault();
            if (annotation == null || !int.TryParse(annotation.Data, out int spanStart))
                return false;

            return _callSiteMap.TryGetValue(spanStart, out info) && info.Kind == kind;
        }
    }

    public sealed class DelegateProxyPass
    {
        public int ProxiedCount { get; private set; }
        public int EligibleCount { get; private set; }
        public int ProxyProbability { get; set; } = 50;
        public DelegateProxyProfile Profile { get; set; } = DelegateProxyProfile.Direct;

        /// <summary>Call sites routed through a computed call table.</summary>
        public int TableRoutedCount { get; private set; }

        /// <summary>
        /// Call sites the table shape was chosen for that fell back to the direct
        /// wrapper because no verified seed was found for their slot.
        /// </summary>
        public int TableFallbackCount { get; private set; }

        // Test seam: lets a test supply a resolver that cannot reach every slot so the
        // fallback to the direct shape is exercised. Null means a resolver from RNG.
        internal Func<ProxyIndexResolver>? IndexResolverFactory { get; set; }

        private const string AnnotationKind = "DelegateProxy";

        public Task<Solution> RunPassAsync(
            Solution solution,
            CancellationToken ct = default)
            => RunPassAsync(solution, ct, targetPolicy: null);

        public async Task<Solution> RunPassAsync(
            Solution solution,
            CancellationToken ct,
            ObfuscationTargetPolicy? targetPolicy)
        {
            Solution newSln = solution;

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                var perDoc = new Dictionary<DocumentId, Dictionary<int, CollectedInvocation>>();

                foreach (var docId in proj.DocumentIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    var model = await doc.GetSemanticModelAsync(ct);
                    if (model == null) continue;

                    var collector = new InvocationCollector(
                        model,
                        ProxyProbability,
                        targetPolicy,
                        docId);
                    collector.Visit(root);

                    EligibleCount += collector.EligibleCount;

                    if (collector.Collected.Count > 0)
                        perDoc[docId] = collector.Collected;
                }

                if (perDoc.Count == 0)
                    continue;

                var uniqueMethods = new Dictionary<string, CollectedInvocation>();
                foreach (var collected in perDoc.Values)
                {
                    foreach (var inv in collected.Values)
                        uniqueMethods.TryAdd(inv.MethodKey, inv);
                }

                var proxyNames = uniqueMethods.Keys
                    .ToDictionary(k => k, _ => "_" + RNG.NextString(8));

                // The direct profile builds no plan and so draws nothing more from RNG:
                // its output stays byte-identical to the pass before tables existed.
                // A plan whose members do not all parse is dropped as a whole, which
                // sends every call site of the project back to the direct shape.
                ProxyTablePlan? tablePlan = null;
                IReadOnlyList<MemberDeclarationSyntax>? tableMembers = null;
                if (Profile != DelegateProxyProfile.Direct)
                {
                    tablePlan = ProxyTablePlan.Create(Profile, perDoc, uniqueMethods, proxyNames, IndexResolverFactory);
                    if (tablePlan != null && !tablePlan.TryBuildMembers(out tableMembers))
                    {
                        tablePlan = null;
                        tableMembers = null;
                    }
                }

                var perDocCallSites = new Dictionary<DocumentId, Dictionary<int, CallSiteInfo>>();
                int projProxied = 0;
                int projTableRouted = 0;

                foreach (var (docId, collected) in perDoc)
                {
                    var sites = new Dictionary<int, CallSiteInfo>();
                    foreach (var (spanStart, inv) in collected)
                    {
                        if (tablePlan != null && tablePlan.TryGetRoute(docId, spanStart, out var route))
                        {
                            sites[spanStart] = new CallSiteInfo(
                                inv.SpanStart,
                                inv.SpanEnd,
                                route.AccessorName,
                                inv.IsStatic,
                                inv.Kind,
                                route.Seed);
                            projTableRouted++;
                        }
                        else
                        {
                            sites[spanStart] = new CallSiteInfo(
                                inv.SpanStart,
                                inv.SpanEnd,
                                proxyNames[inv.MethodKey],
                                inv.IsStatic,
                                inv.Kind);
                        }

                        projProxied++;
                    }
                    perDocCallSites[docId] = sites;
                }

                ProxiedCount += projProxied;
                TableRoutedCount += projTableRouted;
                TableFallbackCount += tablePlan?.FallbackCount ?? 0;

                var tableClassName = "_" + RNG.NextString(12);
                var wrapperMembers = new List<MemberDeclarationSyntax>();

                foreach (var (key, inv) in uniqueMethods)
                {
                    // A callee reached only through tables needs just its thunk, which
                    // the plan emits; every other callee keeps the full direct wrapper.
                    if (tablePlan != null && !tablePlan.NeedsDirectWrapper(key))
                        continue;

                    var code = BuildProxyMembersCode(proxyNames[key], inv);
                    wrapperMembers.AddRange(ParseProxyMembers(code));
                }

                if (tableMembers != null)
                    wrapperMembers.AddRange(tableMembers);

                if (wrapperMembers.Count == 0)
                    continue;

                var classDecl = ClassDeclaration(tableClassName)
                    .AddModifiers(
                        Token(SyntaxKind.InternalKeyword),
                        Token(SyntaxKind.StaticKeyword))
                    .AddMembers(wrapperMembers.ToArray());

                var unit = CompilationUnit()
                    .AddMembers(classDecl)
                    .NormalizeWhitespace();

                string? docFilePath = null;
                if (proj.FilePath != null)
                {
                    var projDir = Path.GetDirectoryName(proj.FilePath);
                    if (projDir != null)
                        docFilePath = Path.Combine(projDir, tableClassName + ".cs");
                }

                var tableDoc = proj.AddDocument(
                    tableClassName + ".cs", unit, filePath: docFilePath);
                newSln = tableDoc.Project.Solution;

                foreach (var (docId, callSites) in perDocCallSites)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    root = AnnotateNodes(root, callSites);

                    var rewriter = new CallSiteRewriter(callSites, tableClassName);
                    var transformed = rewriter.Visit(root);

                    if (rewriter.RewrittenCount > 0)
                        newSln = newSln.WithDocumentSyntaxRoot(docId, transformed!);
                }

                Console.WriteLine($"[+] Injected {uniqueMethods.Count} delegate proxy slot(s) into {tableClassName} for {proj.Name}");

                if (tablePlan != null)
                {
                    Console.WriteLine(
                        $"[+] Routed {projTableRouted} call site(s) through {tablePlan.GroupCount} computed call table(s) "
                        + $"({tablePlan.SlotCount} slot(s), {tablePlan.FallbackCount} fallback(s) to direct) for {proj.Name}");
                }
            }

            return newSln;
        }

        internal void ApplyOptions(DelegateProxyOptions options)
        {
            ProxyProbability = options.ProxyProbability;
            Profile = options.Profile;
        }

        internal static string GetThunkName(string proxyName)
        {
            return proxyName + "_T";
        }

        // Receiver first for instance methods, then the declared parameters: the
        // parameter types of the thunk and of any delegate that can hold it.
        internal static List<string> GetThunkParameterTypes(CollectedInvocation inv)
        {
            var types = new List<string>();

            if (inv.Kind == ProxyCallKind.Method && !inv.IsStatic)
                types.Add(inv.ContainingTypeDisplay);

            types.AddRange(inv.ParameterTypeDisplays);
            return types;
        }

        internal static string GetThunkReturnType(CollectedInvocation inv)
        {
            return inv.ReturnsVoid ? "void" : inv.ReturnTypeDisplay;
        }

        internal static string BuildThunkSignature(IReadOnlyList<string> parameterTypes)
        {
            return string.Join(", ", parameterTypes.Select((type, index) => $"{type} _p{index}"));
        }

        /// <summary>
        /// The thunk of <see cref="BuildProxyMembersCode"/> on its own, for callees that
        /// are only reached through a computed call table.
        /// </summary>
        internal static string BuildThunkCode(string proxyName, CollectedInvocation inv)
        {
            var parameterTypes = GetThunkParameterTypes(inv);
            var ret = GetThunkReturnType(inv);
            var signature = BuildThunkSignature(parameterTypes);
            var thunkBody = BuildThunkBody(inv, parameterTypes.Count);

            return $@"
[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
private static {ret} {GetThunkName(proxyName)}({signature}) {thunkBody}
";
        }

        internal static string BuildProxyMembersCode(string proxyName, CollectedInvocation inv)
        {
            var parms = new List<string>();
            int pi = 0;

            if (inv.Kind == ProxyCallKind.Method && !inv.IsStatic)
                parms.Add($"{inv.ContainingTypeDisplay} _p{pi++}");

            foreach (var pt in inv.ParameterTypeDisplays)
                parms.Add($"{pt} _p{pi++}");

            var delegateName = proxyName + "_D";
            var fieldName = proxyName + "_F";
            var thunkName = proxyName + "_T";
            var ret = inv.ReturnsVoid ? "void" : inv.ReturnTypeDisplay;
            var signature = string.Join(", ", parms);
            var thunkBody = BuildThunkBody(inv, pi);

            return $@"
internal delegate {ret} {delegateName}({signature});
private static {delegateName} {fieldName};
internal static {delegateName} {proxyName}
{{
    get
    {{
        return {fieldName} ?? ({fieldName} = {thunkName});
    }}
}}
[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
private static {ret} {thunkName}({signature}) {thunkBody}
";
        }

        internal static IReadOnlyList<MemberDeclarationSyntax> ParseProxyMembers(string code)
        {
            var root = CSharpSyntaxTree.ParseText("internal static class _ProxyHost { " + code + " }")
                .GetCompilationUnitRoot();

            if (root.ContainsDiagnostics)
                return Array.Empty<MemberDeclarationSyntax>();

            var host = root.Members.OfType<ClassDeclarationSyntax>().FirstOrDefault();
            if (host == null)
                return Array.Empty<MemberDeclarationSyntax>();

            return host.Members.ToList();
        }

        private static string BuildThunkBody(CollectedInvocation inv, int parameterCount)
        {
            if (inv.Kind == ProxyCallKind.Constructor)
            {
                var args = Enumerable.Range(0, parameterCount).Select(i => $"_p{i}");
                return $"{{ return new {inv.ContainingTypeDisplay}({string.Join(", ", args)}); }}";
            }

            var fwdArgs = new List<string>();
            for (int i = inv.IsStatic ? 0 : 1; i < parameterCount; i++)
                fwdArgs.Add($"_p{i}");

            var call = inv.IsStatic
                ? $"{inv.ContainingTypeDisplay}.{inv.MethodName}({string.Join(", ", fwdArgs)})"
                : $"_p0.{inv.MethodName}({string.Join(", ", fwdArgs)})";

            var body = inv.ReturnsVoid
                ? $"{{ {call}; }}"
                : $"{{ return {call}; }}";

            return body;
        }

        private static SyntaxNode AnnotateNodes(
            SyntaxNode root,
            IReadOnlyDictionary<int, CallSiteInfo> callSites)
        {
            var invocations = root.DescendantNodes()
                .OfType<InvocationExpressionSyntax>()
                .Where(inv => callSites.TryGetValue(inv.SpanStart, out var info)
                    && info.Kind == ProxyCallKind.Method
                    && inv.Span.End == info.SpanEnd)
                .ToList();

            root = root.ReplaceNodes(invocations,
                (original, rewritten) => rewritten.WithAdditionalAnnotations(
                    new SyntaxAnnotation(AnnotationKind, original.SpanStart.ToString())));

            var creations = root.DescendantNodes()
                .OfType<ObjectCreationExpressionSyntax>()
                .Where(creation => callSites.TryGetValue(creation.SpanStart, out var info)
                    && info.Kind == ProxyCallKind.Constructor
                    && creation.Span.End == info.SpanEnd)
                .ToList();

            return root.ReplaceNodes(creations,
                (original, rewritten) => rewritten.WithAdditionalAnnotations(
                    new SyntaxAnnotation(AnnotationKind, original.SpanStart.ToString())));
        }
    }

    public sealed class DelegateProxyObfuscationPass : IObfuscationPass
    {
        public string Name => "Delegate Proxy";
        public string CliName => "delegate-proxy";
        public string Description => "Replaces direct method and constructor calls with generated indirections";
        public bool EnabledByDefault => true;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<DelegateProxyOptions>();
            var pass = new DelegateProxyPass();
            pass.ApplyOptions(options);
            var result = await pass.RunPassAsync(
                context.Solution,
                context.CancellationToken,
                context.TargetPolicy);
            Console.WriteLine($"[+] Proxied {pass.ProxiedCount} / {pass.EligibleCount} eligible invocations");
            return result;
        }
    }
}
