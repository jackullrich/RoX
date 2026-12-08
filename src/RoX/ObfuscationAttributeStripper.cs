using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RoX
{
    /// <summary>
    /// Removes consumed BCL <see cref="System.Reflection.ObfuscationAttribute"/>
    /// directives from the final solution.
    /// </summary>
    public static class ObfuscationAttributeStripper
    {
        public static Task<Solution> StripAsync(
            Solution solution,
            IEnumerable<string> recognizedFeatureCliNames,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(recognizedFeatureCliNames);
            return StripCoreAsync(
                solution,
                recognizedFeatureCliNames,
                recognizeDefaultFeature: true,
                cancellationToken: cancellationToken);
        }

        public static Task<Solution> StripAsync(
            Solution solution,
            IEnumerable<(string CliName, bool EnabledByDefault)> recognizedFeatures,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(recognizedFeatures);
            var features = recognizedFeatures.ToArray();
            return StripCoreAsync(
                solution,
                features.Select(feature => feature.CliName),
                recognizeDefaultFeature: features.Any(feature => feature.EnabledByDefault),
                cancellationToken: cancellationToken);
        }

        private static async Task<Solution> StripCoreAsync(
            Solution solution,
            IEnumerable<string> recognizedFeatureCliNames,
            bool recognizeDefaultFeature,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(solution);

            var recognized = new HashSet<string>(
                recognizedFeatureCliNames
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Select(name => name.Trim()),
                StringComparer.OrdinalIgnoreCase);

            if (recognized.Count > 0)
                recognized.Add("all");
            if (recognizeDefaultFeature)
                recognized.Add("default");

            var updated = solution;
            foreach (var projectId in solution.ProjectIds)
            {
                var project = solution.GetProject(projectId);
                if (project == null)
                    continue;

                foreach (var documentId in project.DocumentIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var document = solution.GetDocument(documentId);
                    if (document == null)
                        continue;

                    var root = await document.GetSyntaxRootAsync(cancellationToken);
                    var semanticModel = await document.GetSemanticModelAsync(cancellationToken);
                    if (root == null || semanticModel == null)
                        continue;

                    var nodesToRemove = new List<SyntaxNode>();
                    foreach (var attributeList in root.DescendantNodes(descendIntoTrivia: false)
                        .OfType<AttributeListSyntax>())
                    {
                        var attributesToRemove = attributeList.Attributes
                            .Where(attribute => ShouldStrip(attribute, semanticModel, recognized))
                            .ToArray();
                        if (attributesToRemove.Length == 0)
                            continue;

                        // Removing the sole AttributeSyntax child leaves an empty `[]`.
                        // Remove its list instead, while mixed lists remove only the
                        // consumed children. KeepExteriorTrivia preserves comments and
                        // directives attached to either form.
                        if (attributesToRemove.Length == attributeList.Attributes.Count)
                            nodesToRemove.Add(attributeList);
                        else
                            nodesToRemove.AddRange(attributesToRemove);
                    }

                    if (nodesToRemove.Count == 0)
                        continue;

                    var rewritten = root.RemoveNodes(
                        nodesToRemove,
                        SyntaxRemoveOptions.KeepExteriorTrivia);
                    if (rewritten != null)
                        updated = updated.WithDocumentSyntaxRoot(documentId, rewritten);
                }
            }

            return updated;
        }

        private static bool ShouldStrip(
            AttributeSyntax attribute,
            SemanticModel semanticModel,
            HashSet<string> recognizedFeatures)
        {
            if (semanticModel.GetSymbolInfo(attribute).Symbol is not IMethodSymbol constructor
                || !ObfuscationAttributeFacts.IsBclObfuscationAttribute(constructor.ContainingType))
            {
                return false;
            }

            var stripAfterObfuscation = true;
            var feature = "all";

            if (attribute.ArgumentList != null)
            {
                foreach (var argument in attribute.ArgumentList.Arguments)
                {
                    var name = argument.NameEquals?.Name.Identifier.ValueText;
                    if (name == null)
                        continue;

                    if (name == "StripAfterObfuscation")
                    {
                        var value = semanticModel.GetConstantValue(argument.Expression);
                        if (!value.HasValue || value.Value is not bool boolValue)
                            return false;
                        stripAfterObfuscation = boolValue;
                    }
                    else if (name == "Feature")
                    {
                        if (argument.Expression.IsKind(SyntaxKind.NullLiteralExpression))
                        {
                            feature = "all";
                            continue;
                        }

                        var value = semanticModel.GetConstantValue(argument.Expression);
                        if (!value.HasValue
                            || (value.Value != null && value.Value is not string))
                        {
                            return false;
                        }
                        feature = ObfuscationAttributeFacts.NormalizeFeature(value.Value as string);
                    }
                }
            }

            return stripAfterObfuscation && recognizedFeatures.Contains(feature);
        }
    }
}
