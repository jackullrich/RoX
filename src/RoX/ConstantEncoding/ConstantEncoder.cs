using Microsoft.CodeAnalysis;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace RoX.ConstantEncoding
{
    public class ConstantEncoder
    {
        public int EncodedCount { get; private set; }
        public int EligibleCount { get; private set; }
        public int HelperSlotCount { get; private set; }

        public ConstantEncodingProfile Profile { get; set; } = ConstantEncodingProfile.Stateful;
        public int EncodeProbability { get; set; } = 50;
        public int MinAbsValue { get; set; } = 2;
        public int MinBases { get; set; } = 4;
        public int MaxBases { get; set; } = 8;
        public int StateProbability { get; set; } = 100;

        internal void ApplyOptions(ConstantEncoderOptions options)
        {
            Profile = options.Profile;
            EncodeProbability = options.EncodeProbability;
            MinAbsValue = options.MinAbsValue;
            MinBases = options.MinBases;
            MaxBases = options.MaxBases;
            StateProbability = options.StateProbability;
        }

        public Task<Solution> EncodeAsync(
            Solution solution,
            CancellationToken ct = default)
            => EncodeAsync(solution, ct, targetPolicy: null);

        public async Task<Solution> EncodeAsync(
            Solution solution,
            CancellationToken ct,
            ObfuscationTargetPolicy? targetPolicy)
        {
            Solution newSln = solution;
            var options = new ConstantEncoderOptions
            {
                Profile = Profile,
                EncodeProbability = EncodeProbability,
                MinAbsValue = MinAbsValue,
                MinBases = MinBases,
                MaxBases = MaxBases,
                StateProbability = StateProbability,
            };

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                var helperRegistry = new ConstantHelperRegistry();
                var existingDocIds = proj.DocumentIds.ToList();

                foreach (var docId in existingDocIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(ct);
                    if (root == null) continue;

                    var model = await doc.GetSemanticModelAsync(ct);
                    if (model == null) continue;

                    var rewriter = new ConstantLiteralRewriter(
                        model,
                        options,
                        helperRegistry,
                        docId,
                        targetPolicy);

                    var newRoot = rewriter.Visit(root);

                    if (rewriter.EncodedCount > 0)
                        newSln = newSln.WithDocumentSyntaxRoot(docId, newRoot!);

                    EncodedCount += rewriter.EncodedCount;
                    EligibleCount += rewriter.EligibleCount;
                }

                if (helperRegistry.Used)
                {
                    proj = newSln.GetProject(projId);
                    if (proj == null) continue;

                    string? docFilePath = null;
                    if (proj.FilePath != null)
                    {
                        var projDir = Path.GetDirectoryName(proj.FilePath);
                        if (projDir != null)
                            docFilePath = Path.Combine(projDir, helperRegistry.ClassName + ".cs");
                    }

                    var helperDoc = proj.AddDocument(
                        helperRegistry.ClassName + ".cs",
                        helperRegistry.GenerateHelperText(),
                        filePath: docFilePath);
                    newSln = helperDoc.Project.Solution;
                    HelperSlotCount += helperRegistry.SlotCount;
                }
            }

            return newSln;
        }
    }

    public sealed class ConstantEncodingPass : IObfuscationPass
    {
        public string Name => "Constant Encoding";
        public string CliName => "const-encode";
        public string Description => "Replaces numeric literals with stateful helper-backed reconstruction expressions";
        public bool EnabledByDefault => true;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<ConstantEncoderOptions>();
            var pass = new ConstantEncoder();
            pass.ApplyOptions(options);
            var result = await pass.EncodeAsync(
                context.Solution,
                context.CancellationToken,
                context.TargetPolicy);
            Console.WriteLine($"[+] Encoded {pass.EncodedCount} / {pass.EligibleCount} eligible constants ({options.Profile}, {pass.HelperSlotCount} helper slot(s))");
            return result;
        }
    }
}
