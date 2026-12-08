using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace RoX.AssemblyVersion
{
    class AssemblyInformationRandomizer
    {
        public async Task<Solution> RandomizeAsync(Solution solution)
        {
            Solution newSln = solution;

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                // Randomize AssemblyInfo.cs attributes (old-style projects)
                var asmInfoDoc = proj.Documents.Where(d => d.Name == "AssemblyInfo.cs");

                if (asmInfoDoc.Count() == 1)
                {
                    var document = asmInfoDoc.First();
                    var docRoot = await document.GetSyntaxRootAsync();
                    var docModel = await document.GetSemanticModelAsync();
                    if (docRoot != null && docModel != null)
                    {
                        var vtor = new AssemblyInfoVisitor(docModel);
                        var upd = vtor.Visit(docRoot);
                        newSln = newSln.WithDocumentSyntaxRoot(document.Id, upd);
                    }
                }

                // Randomize <InternalName> in .csproj (PE version resource field)
                if (proj.FilePath != null)
                    SetInternalName(proj.FilePath, RNG.NextString(RNG.NextInt32(8, 16)));
            }

            return newSln;
        }

        /// <summary>
        /// Sets the &lt;InternalName&gt; MSBuild property in a .csproj file.
        /// If a PropertyGroup exists, inserts into the first one; otherwise creates one.
        /// </summary>
        private static void SetInternalName(string projFilePath, string internalName)
        {
            if (!File.Exists(projFilePath)) return;

            var lines = File.ReadAllLines(projFilePath).ToList();

            // Remove any existing <InternalName> lines
            lines.RemoveAll(l => l.TrimStart().StartsWith("<InternalName>"));

            // Find the first <PropertyGroup> and insert after it
            for (int i = 0; i < lines.Count; i++)
            {
                if (lines[i].TrimStart().StartsWith("<PropertyGroup"))
                {
                    // Detect indentation from the next line, or use default
                    string indent = "    ";
                    if (i + 1 < lines.Count)
                    {
                        var nextTrimmed = lines[i + 1];
                        int spaces = nextTrimmed.Length - nextTrimmed.TrimStart().Length;
                        if (spaces > 0)
                            indent = nextTrimmed.Substring(0, spaces);
                    }

                    lines.Insert(i + 1, $"{indent}<InternalName>{internalName}</InternalName>");
                    break;
                }
            }

            File.WriteAllLines(projFilePath, lines);
        }
    }

    public sealed class AssemblyInformationRandomizerPass : IObfuscationPass
    {
        public string Name => "Assembly Info Randomizer";
        public string CliName => "asm-info";
        public string Description => "Randomizes assembly metadata (version, company, title, etc.)";
        public bool EnabledByDefault => true;
        public PassPhase Phase => PassPhase.Prepare;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.GlobalOnly;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var pass = new AssemblyInformationRandomizer();
            return await pass.RandomizeAsync(context.Solution);
        }
    }
}
