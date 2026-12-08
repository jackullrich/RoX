using Microsoft.CodeAnalysis;
using System;
using System.IO;
using System.Text;

namespace RoX.RoXRenamer
{
    internal static class RenameMapKey
    {
        private static readonly SymbolDisplayFormat DisplayFormat =
            SymbolDisplayFormat.FullyQualifiedFormat;

        public static string Create(RenameableSymbol entry, Solution solution)
        {
            var symbol = GetRenameKey(entry.Symbol);
            var documentationId = DocumentationCommentId.CreateDeclarationId(symbol);
            if (!string.IsNullOrEmpty(documentationId))
                return "doc:" + documentationId;

            var document = entry.DocumentId == null
                ? null
                : solution.GetDocument(entry.DocumentId);
            var project = document?.Project;

            var projectName = project?.Name ?? "";
            var relativePath = GetRelativePath(document, entry.FilePath);
            var container = DocumentationCommentId.CreateDeclarationId(symbol.ContainingSymbol)
                ?? symbol.ContainingSymbol?.ToDisplayString(DisplayFormat)
                ?? "";

            return string.Join(":",
                "src",
                Encode(projectName),
                Encode(relativePath),
                entry.Category,
                Encode(entry.OriginalName),
                entry.SourceSpan.Start.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Encode(container));
        }

        private static string GetRelativePath(Document? document, string? fallbackFilePath)
        {
            var filePath = document?.FilePath ?? fallbackFilePath;
            if (string.IsNullOrWhiteSpace(filePath))
                return document?.Name ?? "";

            var projectDir = Path.GetDirectoryName(document?.Project.FilePath ?? "");
            if (string.IsNullOrWhiteSpace(projectDir))
                return filePath;

            try
            {
                return Path.GetRelativePath(projectDir, filePath);
            }
            catch
            {
                return filePath;
            }
        }

        private static string Encode(string value)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
                .TrimEnd('=')
                .Replace('+', '-')
                .Replace('/', '_');
        }

        private static ISymbol GetRenameKey(ISymbol symbol)
        {
            if (symbol is IMethodSymbol { ReducedFrom: not null } method)
                symbol = method.ReducedFrom;

            return symbol.OriginalDefinition;
        }
    }
}
