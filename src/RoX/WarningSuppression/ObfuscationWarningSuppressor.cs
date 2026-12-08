using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace RoX.WarningSuppression
{
    /// <summary>
    /// Prepends a <c>#pragma warning disable</c> for the compiler warnings that
    /// obfuscation legitimately introduces, so projects that build with
    /// warnings-as-errors still compile the obfuscated output. Obfuscation defeats
    /// static analysis in ways that are correct at runtime but look suspicious to the
    /// compiler:
    /// <list type="bullet">
    ///   <item>nullable flow analysis (delegate proxies forwarding non-nullable
    ///   parameters, generated DTOs with non-nullable fields) — CS8600-range;</item>
    ///   <item>P/Invoke wrappers that route a <c>ref</c>/marshalled struct through an
    ///   indirection, so its fields look never-assigned — CS0649;</item>
    ///   <item>control-flow flattening and junk code that produce unreachable
    ///   statements and unused locals/fields — CS0162/CS0168/CS0219/etc.</item>
    /// </list>
    /// These are false positives on machine-generated output, not real defects.
    ///
    /// A pragma is used rather than directives like <c>#nullable disable</c> because
    /// source files often contain their own <c>#nullable enable</c> regions (Seatbelt
    /// does): a top-level directive would be overridden inside those regions, whereas
    /// <c>#pragma warning disable</c> suppresses the diagnostic regardless of the
    /// surrounding context. Only changed/added documents are touched, and only in C# 8+
    /// projects, since the nullable codes don't exist on older compilers.
    /// </summary>
    public static class ObfuscationWarningSuppressor
    {
        private const string SuppressionPragma =
            "#pragma warning disable " +
            // Nullable reference-type diagnostics.
            "CS8600, CS8601, CS8602, CS8603, CS8604, CS8605, CS8607, CS8608, CS8609, " +
            "CS8610, CS8611, CS8612, CS8613, CS8614, CS8615, CS8616, CS8617, CS8618, " +
            "CS8619, CS8620, CS8621, CS8622, CS8624, CS8625, CS8629, CS8631, CS8633, " +
            "CS8634, CS8643, CS8644, CS8645, CS8654, CS8655, CS8667, CS8714, CS8762, " +
            "CS8763, CS8764, CS8765, CS8766, CS8767, CS8768, CS8769, CS8770, CS8774, " +
            "CS8775, CS8776, CS8777, CS8794, CS8795, CS8819, " +
            // Unused / unreachable / unassigned, introduced by obfuscation indirection.
            "CS0067, CS0162, CS0164, CS0168, CS0169, CS0219, CS0414, CS0649, CS1717";

        // Sentinel used to detect (and avoid re-adding) the pragma idempotently.
        private const string PragmaMarker = "warning disable CS8600";

        public static async Task<Solution> ApplyAsync(
            Solution originalSolution,
            Solution modifiedSolution,
            CancellationToken cancellationToken = default)
        {
            var solution = modifiedSolution;

            var changedDocIds = new HashSet<DocumentId>(
                modifiedSolution.GetChanges(originalSolution)
                    .GetProjectChanges()
                    .SelectMany(change => change.GetChangedDocuments().Concat(change.GetAddedDocuments())));

            foreach (var docId in changedDocIds)
            {
                var doc = solution.GetDocument(docId);
                if (doc == null)
                    continue;

                if (doc.Project.ParseOptions is not CSharpParseOptions parseOptions
                    || parseOptions.LanguageVersion.MapSpecifiedToEffectiveVersion() < LanguageVersion.CSharp8)
                    continue;

                var root = await doc.GetSyntaxRootAsync(cancellationToken);
                if (root == null)
                    continue;

                var updated = Prepend(root);
                if (updated != null)
                    solution = solution.WithDocumentSyntaxRoot(docId, updated);
            }

            return solution;
        }

        /// <summary>
        /// Returns <paramref name="root"/> with a leading suppression pragma, or
        /// <c>null</c> when no change is needed (empty file, or one the pragma was
        /// already applied to).
        /// </summary>
        public static SyntaxNode? Prepend(SyntaxNode root)
        {
            var firstToken = root.GetFirstToken(includeZeroWidth: true);
            if (firstToken.IsKind(SyntaxKind.None))
                return null;

            // Idempotent: don't stack the pragma if it's already there.
            if (firstToken.LeadingTrivia.ToFullString().Contains(PragmaMarker))
                return null;

            var directive = SyntaxFactory.ParseLeadingTrivia(SuppressionPragma + "\r\n");
            var newLeading = directive.AddRange(firstToken.LeadingTrivia);
            return root.ReplaceToken(firstToken, firstToken.WithLeadingTrivia(newLeading));
        }
    }
}
