using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FindSymbols;
using Microsoft.CodeAnalysis.Rename;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.NamespaceFlattening
{
    internal class NamespaceFlattenRewriter : CSharpSyntaxRewriter
    {
        private readonly string _targetNamespace;
        private readonly HashSet<string> _projectNamespaces;
        private readonly Dictionary<string, string> _globalNamespaceMap;
        private readonly Dictionary<string, string> _relativeNamespaceMap;
        private readonly SemanticModel? _model;

        public int FlattenedCount { get; private set; }

        public NamespaceFlattenRewriter(
            string targetNamespace,
            HashSet<string> projectNamespaces,
            Dictionary<string, string> globalNamespaceMap,
            HashSet<string> typeNames,
            SemanticModel? model = null)
        {
            _targetNamespace = targetNamespace;
            _projectNamespaces = projectNamespaces;
            _globalNamespaceMap = globalNamespaceMap;
            _relativeNamespaceMap = BuildRelativeNamespaceMap(globalNamespaceMap, typeNames);
            _model = model;
        }

        public override SyntaxNode? VisitCompilationUnit(CompilationUnitSyntax node)
        {
            node = (CompilationUnitSyntax)base.VisitCompilationUnit(node)!;

            var newUsings = new List<UsingDirectiveSyntax>();

            foreach (var u in node.Usings)
            {
                var result = ProcessUsing(u);
                if (result == null) continue;
                newUsings.Add(result);
            }

            // If this file has no namespace declaration, add using for the flat namespace
            // so unqualified type references resolve
            if (!node.DescendantNodes().OfType<BaseNamespaceDeclarationSyntax>().Any())
            {
                if (!newUsings.Any(u => u.Name?.ToString() == _targetNamespace
                    && !u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword)
                    && u.Alias == null))
                {
                    newUsings.Insert(0, UsingDirective(ParseName(_targetNamespace)));
                }
            }

            newUsings = DeduplicateUsings(newUsings);
            return node.WithUsings(List(newUsings));
        }

        public override SyntaxNode? VisitNamespaceDeclaration(NamespaceDeclarationSyntax node)
        {
            // Capture the original namespace name before it's rewritten — needed to
            // resolve relative usings declared inside this namespace.
            var enclosingNamespace = node.Name.ToString();

            // Visit children first so nested namespaces are processed bottom-up
            node = (NamespaceDeclarationSyntax)base.VisitNamespaceDeclaration(node)!;

            // Unwrap any child namespace declarations — pull their members up. Child
            // namespaces were already visited (bottom-up), so their usings are processed;
            // pull those up too or they are lost, dropping the using and breaking
            // unqualified references inside the unwrapped members (CS0246).
            var newMembers = new SyntaxList<MemberDeclarationSyntax>();
            var pulledUpUsings = new List<UsingDirectiveSyntax>();
            foreach (var member in node.Members)
            {
                if (member is NamespaceDeclarationSyntax childNs)
                {
                    newMembers = newMembers.AddRange(childNs.Members);
                    pulledUpUsings.AddRange(childNs.Usings);
                }
                else
                {
                    newMembers = newMembers.Add(member);
                }
            }

            // Process using directives inside the namespace
            var newUsings = new List<UsingDirectiveSyntax>();
            foreach (var u in node.Usings)
            {
                var result = ProcessUsing(u, enclosingNamespace);
                if (result != null) newUsings.Add(result);
            }

            newUsings.AddRange(pulledUpUsings);
            newUsings = DeduplicateUsings(newUsings);
            FlattenedCount++;

            return node
                .WithName(ParseName(_targetNamespace))
                .WithMembers(newMembers)
                .WithUsings(List(newUsings));
        }

        public override SyntaxNode? VisitFileScopedNamespaceDeclaration(FileScopedNamespaceDeclarationSyntax node)
        {
            var enclosingNamespace = node.Name.ToString();

            node = (FileScopedNamespaceDeclarationSyntax)base.VisitFileScopedNamespaceDeclaration(node)!;

            var newUsings = new List<UsingDirectiveSyntax>();
            foreach (var u in node.Usings)
            {
                var result = ProcessUsing(u, enclosingNamespace);
                if (result != null) newUsings.Add(result);
            }

            newUsings = DeduplicateUsings(newUsings);
            FlattenedCount++;

            return node
                .WithName(ParseName(_targetNamespace))
                .WithUsings(List(newUsings));
        }

        /// <summary>
        /// Rewrite qualified names (type references) that use old project namespaces.
        /// Uses the global namespace map so cross-project references get the correct flat namespace.
        /// </summary>
        public override SyntaxNode? VisitQualifiedName(QualifiedNameSyntax node)
        {
            // Skip names inside using directives — handled by ProcessUsing
            if (node.Ancestors().OfType<UsingDirectiveSyntax>().Any())
                return base.VisitQualifiedName(node);

            // Skip if this node is the Left child of another QualifiedName —
            // the outermost parent will handle the full prefix replacement.
            if (node.Parent is QualifiedNameSyntax parent && parent.Left == node)
                return node;

            if (TryRewriteNamespaceQualifiedText(node.ToString(), out var rewritten))
            {
                var parsed = ParseName(rewritten);
                var visited = (NameSyntax)base.Visit(parsed)!;
                return visited.WithTriviaFrom(node);
            }

            // Fallback: use semantic model to detect partial namespace qualifiers.
            // Walk the Left chain recursively to find the deepest namespace boundary.
            // E.g., "Data.Native.NTSTATUS" where Data is a namespace, Native is a type.
            var strippedNode = TryStripNamespacePrefix(node);
            if (strippedNode != null)
                return strippedNode;

            return base.VisitQualifiedName(node);
        }

        public override SyntaxNode? VisitAliasQualifiedName(AliasQualifiedNameSyntax node)
        {
            if (!node.Alias.Identifier.IsKind(SyntaxKind.GlobalKeyword))
                return base.VisitAliasQualifiedName(node);

            if (node.Parent is QualifiedNameSyntax)
                return node;

            if (!TryRewriteNamespaceQualifiedText(node.ToString(), out var rewritten))
                return base.VisitAliasQualifiedName(node);

            return ParseName(rewritten)
                .WithTriviaFrom(node);
        }

        public override SyntaxNode? VisitGenericName(GenericNameSyntax node)
        {
            if (TryRewriteNamespaceQualifiedText(node.ToString(), out var rewritten))
            {
                var parsed = ParseName(rewritten);
                var visited = (NameSyntax)base.Visit(parsed)!;
                return visited.WithTriviaFrom(node);
            }

            return base.VisitGenericName(node);
        }

        /// <summary>
        /// Rewrite member-access expressions whose left side resolves to a project
        /// namespace. E.g., Interop.Advapi32.Method() where "Interop" was reachable
        /// via "using Seatbelt;" becomes just Advapi32.Method() after flattening.
        /// Also handles cross-project references via text-based matching when the
        /// semantic model is stale (referenced project already rewritten by Phase 3).
        /// </summary>
        public override SyntaxNode? VisitMemberAccessExpression(MemberAccessExpressionSyntax node)
        {
            var allowRelativeTextRewrite = CanUseRelativeNamespaceTextRewrite(node.Expression);
            if (TryRewriteNamespaceQualifiedText(node.ToString(), out var rewrittenFull, allowRelativeTextRewrite))
            {
                var parsed = ParseExpression(rewrittenFull);
                var visited = (ExpressionSyntax)base.Visit(parsed)!;
                return visited.WithTriviaFrom(node);
            }

            // Semantic model check (works for same-project and before cross-project rewriting)
            var exprNs = GetNamespaceSymbol(node.Expression);
            var flatNs = exprNs == null ? null : LookupSolutionNamespace(exprNs.ToDisplayString());
            if (flatNs != null)
            {
                var visitedName = (SimpleNameSyntax)Visit(node.Name)!;
                return ParseExpression($"global::{flatNs}.{visitedName}")
                    .WithTriviaFrom(node);
            }
            if (exprNs != null && IsSolutionNamespace(exprNs.ToDisplayString()))
            {
                // Strip the namespace prefix — return just the member name
                var visitedName = (SimpleNameSyntax)Visit(node.Name)!;
                return visitedName.WithTriviaFrom(node);
            }

            // Text-based fallback for cross-project references where the semantic model
            // can't resolve the namespace (because the referenced project was already
            // rewritten by Phase 3).
            var exprText = node.Expression.ToString();
            flatNs = LookupSolutionNamespace(exprText, allowRelativeTextRewrite);
            if (flatNs != null)
            {
                var visitedName = (SimpleNameSyntax)Visit(node.Name)!;
                return ParseExpression($"global::{flatNs}.{visitedName}")
                    .WithTriviaFrom(node);
            }
            if (IsSolutionNamespace(exprText, allowRelativeTextRewrite))
            {
                var visitedName = (SimpleNameSyntax)Visit(node.Name)!;
                return visitedName.WithTriviaFrom(node);
            }

            return base.VisitMemberAccessExpression(node);
        }

        private bool TryRewriteNamespaceQualifiedText(
            string text,
            out string rewritten,
            bool includeRelativeNamespaces = true)
        {
            rewritten = text;
            var changed = false;

            foreach (var kvp in _globalNamespaceMap
                .OrderByDescending(kvp => kvp.Key.Length))
            {
                changed |= ReplaceNamespaceOccurrence(
                    ref rewritten,
                    "global::" + kvp.Key,
                    "global::" + kvp.Value,
                    requireLeftBoundary: false);

                changed |= ReplaceNamespaceOccurrence(
                    ref rewritten,
                    kvp.Key,
                    kvp.Value,
                    requireLeftBoundary: true);
            }

            if (includeRelativeNamespaces)
            {
                foreach (var kvp in _relativeNamespaceMap
                    .OrderByDescending(kvp => kvp.Key.Length))
                {
                    changed |= ReplaceNamespaceOccurrence(
                        ref rewritten,
                        "global::" + kvp.Key,
                        "global::" + kvp.Value,
                        requireLeftBoundary: false);

                    changed |= ReplaceNamespaceOccurrence(
                        ref rewritten,
                        kvp.Key,
                        "global::" + kvp.Value,
                        requireLeftBoundary: true);
                }
            }

            return changed;
        }

        private bool CanUseRelativeNamespaceTextRewrite(ExpressionSyntax expression)
        {
            var leftmostName = GetLeftmostSimpleName(expression);
            if (leftmostName == null || !_relativeNamespaceMap.ContainsKey(leftmostName.Identifier.ValueText))
                return true;

            if (_model == null || expression.SyntaxTree != _model.SyntaxTree)
                return true;

            var expressionSymbol = _model.GetSymbolInfo(expression).Symbol;
            if (expressionSymbol != null)
                return expressionSymbol is INamespaceSymbol;

            var leftmostSymbol = _model.GetSymbolInfo(leftmostName).Symbol;
            if (leftmostSymbol != null)
                return leftmostSymbol is INamespaceSymbol;

            return true;
        }

        private static SimpleNameSyntax? GetLeftmostSimpleName(ExpressionSyntax expression)
        {
            while (true)
            {
                switch (expression)
                {
                    case IdentifierNameSyntax identifier:
                        return identifier;
                    case GenericNameSyntax genericName:
                        return genericName;
                    case MemberAccessExpressionSyntax memberAccess:
                        expression = memberAccess.Expression;
                        continue;
                    case AliasQualifiedNameSyntax aliasQualifiedName:
                        return aliasQualifiedName.Name;
                    default:
                        return null;
                }
            }
        }

        private static Dictionary<string, string> BuildRelativeNamespaceMap(
            Dictionary<string, string> globalNamespaceMap,
            HashSet<string> typeNames)
        {
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            var ambiguous = new HashSet<string>(StringComparer.Ordinal);

            foreach (var kvp in globalNamespaceMap)
            {
                var parts = kvp.Key.Split('.');
                for (var i = 1; i < parts.Length; i++)
                {
                    var suffix = string.Join(".", parts.Skip(i));
                    if (suffix.Length == 0 || ambiguous.Contains(suffix))
                        continue;
                    if (i > 1 && suffix.IndexOf('.') < 0)
                        continue;
                    if (typeNames.Contains(parts[i]))
                        continue;

                    if (!aliases.TryGetValue(suffix, out var existing))
                    {
                        aliases[suffix] = kvp.Value;
                        continue;
                    }

                    if (existing == kvp.Value)
                        continue;

                    aliases.Remove(suffix);
                    ambiguous.Add(suffix);
                }
            }

            return aliases;
        }

        private static bool ReplaceNamespaceOccurrence(
            ref string text,
            string oldText,
            string newText,
            bool requireLeftBoundary)
        {
            var changed = false;
            var index = 0;

            while (index <= text.Length - oldText.Length)
            {
                var pos = text.IndexOf(oldText, index, StringComparison.Ordinal);
                if (pos < 0)
                    break;

                var end = pos + oldText.Length;
                if ((!requireLeftBoundary || IsNamespaceLeftBoundary(text, pos))
                    && IsNamespaceRightBoundary(text, end))
                {
                    text = text.Substring(0, pos) + newText + text.Substring(end);
                    index = pos + newText.Length;
                    changed = true;
                }
                else
                {
                    index = pos + 1;
                }
            }

            return changed;
        }

        private static bool IsNamespaceLeftBoundary(string text, int pos)
        {
            if (pos == 0)
                return true;

            var ch = text[pos - 1];
            return !char.IsLetterOrDigit(ch)
                && ch != '_'
                && ch != '.'
                && ch != ':';
        }

        private static bool IsNamespaceRightBoundary(string text, int end)
        {
            if (end >= text.Length)
                return true;

            var ch = text[end];
            return ch == '.' || !char.IsLetterOrDigit(ch) && ch != '_';
        }

        private INamespaceSymbol? GetNamespaceSymbol(SyntaxNode node)
        {
            if (_model == null) return null;
            if (node.SyntaxTree != _model.SyntaxTree) return null;

            var info = _model.GetSymbolInfo(node);
            if (info.Symbol is INamespaceSymbol ns) return ns;

            foreach (var candidate in info.CandidateSymbols)
            {
                if (candidate is INamespaceSymbol cns) return cns;
            }

            return null;
        }

        /// <summary>
        /// Recursively walk a QualifiedName's Left chain to find a namespace prefix
        /// that should be stripped. Handles cases like Data.Native.NTSTATUS where
        /// Data is a namespace but Data.Native resolves to a type.
        /// </summary>
        private NameSyntax? TryStripNamespacePrefix(QualifiedNameSyntax node)
        {
            // Check if the entire Left resolves to a namespace
            var leftNs = GetNamespaceSymbol(node.Left);
            if (leftNs != null && IsSolutionNamespace(leftNs.ToDisplayString()))
                return node.Right.WithTriviaFrom(node);

            // If Left is a QualifiedName, try stripping the namespace prefix from it
            if (node.Left is QualifiedNameSyntax leftQn)
            {
                var strippedLeft = TryStripNamespacePrefix(leftQn);
                if (strippedLeft != null)
                    return QualifiedName(strippedLeft, node.Right).WithTriviaFrom(node);
            }

            return null;
        }

        /// <summary>
        /// Process a using directive: strip same-project usings, rewrite cross-project
        /// usings to target flat namespace, rewrite using-static/alias prefixes.
        /// Returns null to strip, or the (possibly rewritten) using.
        /// </summary>
        private UsingDirectiveSyntax? ProcessUsing(UsingDirectiveSyntax u, string? enclosingNamespace = null)
        {
            var name = u.Name?.ToString();
            if (name == null) return u;

            // Using aliases — keep but rewrite prefix using global map
            if (u.Alias != null)
            {
                var rewritten = RewriteNamespacePrefix(name);
                if (rewritten != null)
                    return u.WithName(ParseName(rewritten));
                return u;
            }

            // Using static — rewrite the namespace prefix using global map
            if (u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
            {
                var rewritten = RewriteNamespacePrefix(name);
                if (rewritten != null)
                    return u.WithName(ParseName(rewritten));
                return u;
            }

            // Regular using — strip if same-project namespace
            if (IsProjectNamespace(name))
                return null;

            // Rewrite if cross-project namespace
            var crossProjectFlatNs = LookupCrossProjectNamespace(name);
            if (crossProjectFlatNs != null)
                return u.WithName(ParseName(crossProjectFlatNs));

            // Relative using resolved via the enclosing namespace — C# searches enclosing
            // namespaces outward, so `using Reactive;` inside `namespace MoreLinq.Experimental`
            // binds to MoreLinq.Reactive. The literal name isn't a map key, so without this
            // the using is left dangling once its target is flattened away (CS0246).
            var relativeFlatNs = ResolveRelativeUsingToFlat(name, enclosingNamespace);
            if (relativeFlatNs != null)
                return u.WithName(ParseName(relativeFlatNs));

            return u;
        }

        /// <summary>
        /// Resolves a (possibly relative) using name against the enclosing namespace,
        /// mirroring C#'s outward search, and maps the result to its flat namespace.
        /// Returns null if it doesn't resolve to a known (flattened) project namespace.
        /// </summary>
        private string? ResolveRelativeUsingToFlat(string usingName, string? enclosingNamespace)
        {
            if (string.IsNullOrEmpty(enclosingNamespace))
                return null;

            var parts = enclosingNamespace.Split('.');
            for (var take = parts.Length; take >= 1; take--)
            {
                var candidate = string.Join(".", parts.Take(take)) + "." + usingName;
                if (_globalNamespaceMap.TryGetValue(candidate, out var flat))
                    return flat;
            }

            return null;
        }

        /// <summary>
        /// If the name starts with any solution namespace prefix, rewrite it
        /// to use the corresponding flat namespace. Returns null if no match.
        /// </summary>
        private string? RewriteNamespacePrefix(string name)
        {
            string? bestMatch = null;
            string? targetFlatNs = null;

            foreach (var kvp in _globalNamespaceMap)
            {
                if (name == kvp.Key || name.StartsWith(kvp.Key + "."))
                {
                    if (bestMatch == null || kvp.Key.Length > bestMatch.Length)
                    {
                        bestMatch = kvp.Key;
                        targetFlatNs = kvp.Value;
                    }
                }
            }

            if (bestMatch == null) return null;

            string remainder = name.Length > bestMatch.Length
                ? name.Substring(bestMatch.Length + 1)
                : "";

            return remainder.Length > 0
                ? $"{targetFlatNs}.{remainder}"
                : targetFlatNs;
        }

        /// <summary>
        /// Look up a cross-project namespace. Returns the target flat namespace,
        /// or null if the name is not a cross-project namespace.
        /// </summary>
        private string? LookupCrossProjectNamespace(string name)
        {
            // Exact match in global map
            if (_globalNamespaceMap.TryGetValue(name, out var flatNs))
            {
                // Skip if it's the current project's flat ns (same-project)
                if (flatNs == _targetNamespace) return null;
                return flatNs;
            }

            // Parent prefix: "using A;" when "A.B" is a solution namespace
            foreach (var kvp in _globalNamespaceMap)
            {
                if (kvp.Key.StartsWith(name + "."))
                {
                    if (kvp.Value == _targetNamespace) return null;
                    return kvp.Value;
                }
            }

            return null;
        }

        /// <summary>
        /// Check if name is a namespace from the CURRENT project (same-project).
        /// </summary>
        private bool IsProjectNamespace(string name)
        {
            if (_projectNamespaces.Contains(name))
                return true;

            // Parent prefix: "using A;" when "A.B" is a project namespace
            foreach (var ns in _projectNamespaces)
            {
                if (ns.StartsWith(name + "."))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Check if name is a namespace from ANY project in the solution.
        /// </summary>
        private bool IsSolutionNamespace(string name, bool includeRelativeNamespaces = true)
        {
            if (_globalNamespaceMap.ContainsKey(name))
                return true;

            foreach (var ns in _globalNamespaceMap.Keys)
            {
                if (ns.StartsWith(name + "."))
                    return true;
            }

            if (!includeRelativeNamespaces)
                return false;

            if (_relativeNamespaceMap.ContainsKey(name))
                return true;

            foreach (var ns in _relativeNamespaceMap.Keys)
            {
                if (ns.StartsWith(name + "."))
                    return true;
            }

            return false;
        }

        private string? LookupSolutionNamespace(string name, bool includeRelativeNamespaces = true)
        {
            if (_globalNamespaceMap.TryGetValue(name, out var exact))
                return exact;

            foreach (var ns in _globalNamespaceMap.Keys)
            {
                if (ns.StartsWith(name + "."))
                    return _globalNamespaceMap[ns];
            }

            if (!includeRelativeNamespaces)
                return null;

            if (_relativeNamespaceMap.TryGetValue(name, out var relativeExact))
                return relativeExact;

            foreach (var ns in _relativeNamespaceMap.Keys)
            {
                if (ns.StartsWith(name + "."))
                    return _relativeNamespaceMap[ns];
            }

            return null;
        }

        private static List<UsingDirectiveSyntax> DeduplicateUsings(List<UsingDirectiveSyntax> usings)
        {
            var seen = new HashSet<string>();
            var result = new List<UsingDirectiveSyntax>();

            foreach (var u in usings)
            {
                var key = "";
                if (u.StaticKeyword.IsKind(SyntaxKind.StaticKeyword))
                    key += "static ";
                if (u.Alias != null)
                    key += u.Alias.Name.ToString() + " = ";
                key += u.Name?.ToString() ?? "";

                if (seen.Add(key))
                {
                    result.Add(((UsingDirectiveSyntax)u.NormalizeWhitespace())
                        .WithTrailingTrivia(ElasticCarriageReturnLineFeed));
                }
            }

            return result;
        }
    }

    public class NamespaceFlattenPass
    {
        public int FlattenedCount { get; private set; }
        public int CollisionRenameCount { get; private set; }

        public async Task<Solution> FlattenAsync(
            Solution solution, CancellationToken ct = default)
        {
            Solution newSln = solution;

            // ── Phase 1: Assign flat namespaces and build global namespace map ──

            var projectOrder = newSln.ProjectIds.ToList();
            var projectOrderIndex = projectOrder
                .Select((id, index) => (id, index))
                .ToDictionary(x => x.id, x => x.index);
            var projectFlatNs = new Dictionary<ProjectId, string>();
            var projectNamespaces = new Dictionary<ProjectId, HashSet<string>>();
            var globalNamespaceMap = new Dictionary<string, string>();
            var globalTypeNames = new HashSet<string>(StringComparer.Ordinal);

            foreach (var projId in projectOrder)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                var namespaces = new HashSet<string>();
                foreach (var docId in proj.DocumentIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    foreach (var nsDecl in root.DescendantNodes()
                        .OfType<BaseNamespaceDeclarationSyntax>())
                    {
                        var fullName = GetFullNamespaceName(nsDecl);
                        namespaces.Add(fullName);

                        // Also add parent namespace prefixes.
                        // "namespace A.B.C { }" implies A and A.B are also valid namespaces.
                        var segments = fullName.Split('.');
                        for (int i = 1; i < segments.Length; i++)
                            namespaces.Add(string.Join(".", segments.Take(i)));
                    }

                    foreach (var typeDecl in root.DescendantNodes().OfType<BaseTypeDeclarationSyntax>())
                        globalTypeNames.Add(typeDecl.Identifier.ValueText);
                    foreach (var delegateDecl in root.DescendantNodes().OfType<DelegateDeclarationSyntax>())
                        globalTypeNames.Add(delegateDecl.Identifier.ValueText);
                }

                projectNamespaces[projId] = namespaces;
            }

            // Projects that contribute to the same namespace hierarchy must share a
            // flat namespace, otherwise identical namespaces across projects can be
            // rebound arbitrarily during rewrite.
            var components = BuildProjectComponents(projectOrder, projectNamespaces);
            foreach (var component in components)
            {
                var flatNs = "_" + RNG.NextString(12);
                foreach (var projId in component)
                    projectFlatNs[projId] = flatNs;
            }

            foreach (var projId in projectOrder)
            {
                if (!projectFlatNs.TryGetValue(projId, out var flatNs))
                    continue;
                if (!projectNamespaces.TryGetValue(projId, out var namespaces))
                    continue;

                foreach (var ns in namespaces)
                {
                    if (!globalNamespaceMap.ContainsKey(ns))
                        globalNamespaceMap[ns] = flatNs;
                }
            }

            // ── Phase 2: Detect and rename colliding types ──

            var collisionPlan = new List<(ProjectId projId, string typeName,
                string containingNs, string newName)>();

            foreach (var component in components)
            {
                var componentTypes = new List<(ProjectId projId, INamedTypeSymbol type, string containingNs)>();

                foreach (var projId in component)
                {
                    if (!projectNamespaces.TryGetValue(projId, out var projNs))
                        continue;
                    if (projNs.Count == 0) continue;

                    var proj = newSln.GetProject(projId);
                    if (proj == null) continue;

                    var compilation = await proj.GetCompilationAsync(ct);
                    if (compilation == null) continue;

                    var types = new List<(INamedTypeSymbol type, string containingNs)>();
                    CollectNamespaceTypes(compilation.GlobalNamespace, projNs, types);

                    foreach (var (type, containingNs) in types)
                        componentTypes.Add((projId, type, containingNs));
                }

                if (componentTypes.Count == 0)
                    continue;

                var usedNames = new HashSet<string>(
                    componentTypes.Select(t => t.type.Name),
                    StringComparer.Ordinal);

                // Group by simple name, find collisions
                var groups = componentTypes.GroupBy(t => t.type.Name)
                    .Where(g => g.Count() > 1);

                foreach (var group in groups)
                {
                    // Keep the first, rename the rest
                    foreach (var (projId, type, nsName) in group
                        .OrderBy(t => projectOrderIndex[t.projId])
                        .ThenBy(t => t.containingNs, StringComparer.Ordinal)
                        .Skip(1))
                    {
                        var lastSeg = nsName.Contains('.')
                            ? nsName.Substring(nsName.LastIndexOf('.') + 1)
                            : nsName;
                        var baseName = $"{type.Name}_{lastSeg}";
                        var newName = baseName;
                        int suffix = 1;
                        while (!usedNames.Add(newName))
                            newName = $"{baseName}_{suffix++}";

                        collisionPlan.Add((projId, type.Name, nsName, newName));
                    }
                }
            }

            // Execute collision renames
            foreach (var (projId, typeName, containingNs, newName) in collisionPlan)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                var symbols = await SymbolFinder.FindSourceDeclarationsAsync(
                    proj, typeName, false, ct);

                var target = symbols.OfType<INamedTypeSymbol>()
                    .FirstOrDefault(s =>
                        s.ContainingNamespace.ToDisplayString() == containingNs);

                if (target == null)
                {
                    Console.WriteLine(
                        $"[!] Collision rename: could not find {containingNs}.{typeName}");
                    continue;
                }

                try
                {
                    newSln = await Renamer.RenameSymbolAsync(
                        newSln, target, new SymbolRenameOptions(), newName, ct);
                    CollisionRenameCount++;
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"[!] Collision rename failed for {containingNs}.{typeName}: {ex.Message}");
                }
            }

            // ── Phase 3: Rewrite all documents ──

            foreach (var projId in newSln.ProjectIds)
            {
                if (!projectFlatNs.TryGetValue(projId, out var targetNs))
                    continue;
                if (!projectNamespaces.TryGetValue(projId, out var projNs))
                    continue;
                if (projNs.Count == 0) continue;

                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                foreach (var docId in proj.DocumentIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    var model = await doc.GetSemanticModelAsync(ct);

                    var rewriter = new NamespaceFlattenRewriter(
                        targetNs, projNs, globalNamespaceMap, globalTypeNames, model);
                    var newRoot = rewriter.Visit(root);

                    if (newRoot!.ToString() != root.ToString())
                    {
                        newSln = newSln.WithDocumentSyntaxRoot(docId, newRoot);
                        FlattenedCount += rewriter.FlattenedCount;
                    }
                }
            }

            return newSln;
        }

        /// <summary>
        /// Recursively collect all named types from project namespaces.
        /// Only includes types whose containing namespace is in the project's declared set.
        /// </summary>
        private static void CollectNamespaceTypes(
            INamespaceSymbol ns,
            HashSet<string> projectNamespaces,
            List<(INamedTypeSymbol type, string containingNs)> result)
        {
            var nsName = ns.ToDisplayString();

            if (projectNamespaces.Contains(nsName))
            {
                foreach (var type in ns.GetTypeMembers())
                {
                    if (type.IsImplicitlyDeclared) continue;
                    result.Add((type, nsName));
                }
            }

            foreach (var child in ns.GetNamespaceMembers())
                CollectNamespaceTypes(child, projectNamespaces, result);
        }

        private static List<List<ProjectId>> BuildProjectComponents(
            IReadOnlyList<ProjectId> projectOrder,
            Dictionary<ProjectId, HashSet<string>> projectNamespaces)
        {
            var components = new List<List<ProjectId>>();
            var seen = new HashSet<ProjectId>();

            foreach (var projId in projectOrder)
            {
                if (!seen.Add(projId))
                    continue;

                var queue = new Queue<ProjectId>();
                var component = new List<ProjectId>();
                queue.Enqueue(projId);

                while (queue.Count > 0)
                {
                    var current = queue.Dequeue();
                    component.Add(current);

                    if (!projectNamespaces.TryGetValue(current, out var currentNamespaces))
                        continue;

                    foreach (var candidate in projectOrder)
                    {
                        if (seen.Contains(candidate))
                            continue;
                        if (!projectNamespaces.TryGetValue(candidate, out var candidateNamespaces))
                            continue;
                        if (!SharesNamespace(currentNamespaces, candidateNamespaces))
                            continue;

                        seen.Add(candidate);
                        queue.Enqueue(candidate);
                    }
                }

                components.Add(component);
            }

            return components;
        }

        private static bool SharesNamespace(HashSet<string> left, HashSet<string> right)
        {
            if (left.Count > right.Count)
                (left, right) = (right, left);

            foreach (var ns in left)
            {
                if (right.Contains(ns))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Build the fully-qualified namespace name for a declaration,
        /// handling nested namespace syntax (namespace A { namespace B { } }).
        /// </summary>
        private static string GetFullNamespaceName(BaseNamespaceDeclarationSyntax nsDecl)
        {
            var parts = new List<string>();
            parts.Add(nsDecl.Name.ToString());

            var parent = nsDecl.Parent;
            while (parent is BaseNamespaceDeclarationSyntax parentNs)
            {
                parts.Insert(0, parentNs.Name.ToString());
                parent = parentNs.Parent;
            }

            return string.Join(".", parts);
        }
    }

    public sealed class NamespaceFlattenObfuscationPass : IObfuscationPass
    {
        public string Name => "Namespace Flattening";
        public string CliName => "ns-flatten";
        public string Description => "Collapses all namespaces into one random flat namespace per project";
        public bool EnabledByDefault => false;
        public PassPhase Phase => PassPhase.Naming;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.GlobalOnly;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var pass = new NamespaceFlattenPass();
            var result = await pass.FlattenAsync(context.Solution, context.CancellationToken);
            Console.WriteLine($"[+] Resolved {pass.CollisionRenameCount} type name collisions");
            Console.WriteLine($"[+] Flattened {pass.FlattenedCount} namespace declarations");
            return result;
        }
    }
}
