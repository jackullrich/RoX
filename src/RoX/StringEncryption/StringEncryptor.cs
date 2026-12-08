using Microsoft.CodeAnalysis;
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
namespace RoX.StringEncryption
{
    public sealed class StringEncryptor
    {
        public Task<Solution> EncryptAsync(
            Solution solution,
            CancellationToken cancellationToken = default)
            => EncryptAsync(solution, cancellationToken, targetPolicy: null);

        public async Task<Solution> EncryptAsync(
            Solution solution,
            CancellationToken cancellationToken,
            ObfuscationTargetPolicy? targetPolicy)
        {
            return await EncryptAsync(
                solution,
                new StringEncryptionOptions(),
                cancellationToken,
                targetPolicy);
        }

        public Task<Solution> EncryptAsync(
            Solution solution,
            StringEncryptionOptions options,
            CancellationToken cancellationToken = default)
            => EncryptAsync(solution, options, cancellationToken, targetPolicy: null);

        public async Task<Solution> EncryptAsync(
            Solution solution,
            StringEncryptionOptions options,
            CancellationToken cancellationToken,
            ObfuscationTargetPolicy? targetPolicy)
        {
            if (options.Profile == StringEncryptionProfile.Legacy)
            {
                var context = new PassContext { Solution = solution, CancellationToken = cancellationToken };
                return await EncryptLegacyAsync(context, targetPolicy);
            }

            return await EncryptMixedAsync(solution, options, cancellationToken, targetPolicy);
        }

        private async Task<Solution> EncryptMixedAsync(
            Solution solution,
            StringEncryptionOptions options,
            CancellationToken cancellationToken,
            ObfuscationTargetPolicy? targetPolicy)
        {
            Solution newSln = solution;

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                var registry = new StringHelperRegistry(options);
                var existingDocIds = proj.DocumentIds.ToList();

                int totalReplaced = 0;
                foreach (var docId in existingDocIds)
                {
                    var rewrite = await RewriteDocumentAsync(
                        proj,
                        docId,
                        registry,
                        options,
                        targetPolicy,
                        cancellationToken);
                    if (rewrite.NewRoot == null || rewrite.ReplacedCount == 0)
                        continue;

                    newSln = newSln.WithDocumentSyntaxRoot(rewrite.DocumentId, rewrite.NewRoot);
                    totalReplaced += rewrite.ReplacedCount;
                }

                if (registry.Slots.Count > 0)
                {
                    proj = newSln.GetProject(projId);
                    if (proj == null) continue;

                    string? docFilePath = null;
                    if (proj.FilePath != null)
                    {
                        var projDir = Path.GetDirectoryName(proj.FilePath);
                        if (projDir != null)
                            docFilePath = Path.Combine(projDir, registry.ClassName + ".cs");
                    }

                    var helperDoc = proj.AddDocument(
                        registry.ClassName + ".cs",
                        registry.GenerateHelperUnit(),
                        filePath: docFilePath);
                    newSln = helperDoc.Project.Solution;
                }

                Console.WriteLine($"[+] Encrypted {totalReplaced} strings in {proj.Name} ({registry.Slots.Count} mixed helper slot(s))");
            }

            return newSln;
        }

        internal async Task<Solution> EncryptLegacyAsync(
            PassContext context,
            ObfuscationTargetPolicy? targetPolicy)
        {
            Solution newSln = context.Solution;
            var cancellationToken = context.CancellationToken;
            var projects = context.Solution.Projects
                .OrderBy(project => project.FilePath ?? project.Name, StringComparer.Ordinal)
                .ThenBy(project => project.Name, StringComparer.Ordinal)
                .ThenBy(project => project.AssemblyName, StringComparer.Ordinal);

            foreach (var inputProject in projects)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var proj = newSln.GetProject(inputProject.Id)!;
                var existingDocIds = context.GetPassInputDocuments(proj.Id);

                // Generate a unique cipher for this project
                var cipher = CipherPipeline.Generate();
                var descriptor = CreateDecryptorDescriptor();

                // Build decryptor class as a Roslyn syntax tree (no verbatim strings)
                var decryptorUnit = DecryptorSyntaxGen.GenerateDecryptorUnit(cipher, descriptor);

                // Compute a file path so the renamer can find this document by path
                string? docFilePath = null;
                if (proj.FilePath != null)
                {
                    var projDir = Path.GetDirectoryName(proj.FilePath);
                    if (projDir != null)
                        docFilePath = Path.Combine(projDir, descriptor.ClassName + ".cs");
                }

                // Inject decryptor document into the project
                var decryptorDoc = proj.AddDocument(
                    descriptor.ClassName + ".cs",
                    decryptorUnit,
                    filePath: docFilePath);
                proj = decryptorDoc.Project;
                newSln = proj.Solution;

                int totalReplaced = 0;
                // Each rewrite consumes the shared RNG, so finish it before starting the next.
                foreach (var docId in existingDocIds)
                {
                    var rewrite = await RewriteLegacyDocumentAsync(
                        proj,
                        docId,
                        cipher,
                        descriptor,
                        targetPolicy,
                        cancellationToken);
                    if (rewrite.NewRoot == null || rewrite.ReplacedCount == 0)
                        continue;

                    newSln = newSln.WithDocumentSyntaxRoot(rewrite.DocumentId, rewrite.NewRoot);
                    totalReplaced += rewrite.ReplacedCount;
                }

                Console.WriteLine($"[+] Encrypted {totalReplaced} strings in {proj.Name} ({cipher.ForwardOps.Count}-op legacy cipher)");
            }

            return newSln;
        }

        private static async Task<DocumentRewrite> RewriteDocumentAsync(
            Project project,
            DocumentId documentId,
            StringHelperRegistry registry,
            StringEncryptionOptions options,
            ObfuscationTargetPolicy? targetPolicy,
            CancellationToken cancellationToken)
        {
            var document = project.GetDocument(documentId);
            if (document == null)
                return default;

            var root = await document.GetSyntaxRootAsync(cancellationToken);
            if (root == null)
                return default;

            var model = await document.GetSemanticModelAsync(cancellationToken);
            if (model == null)
                return default;

            var rewriter = new StringLiteralRewriter(
                model,
                registry,
                options,
                documentId,
                targetPolicy);
            var newRoot = rewriter.Visit(root);
            return new DocumentRewrite(documentId, newRoot, rewriter.ReplacedCount);
        }

        private static async Task<DocumentRewrite> RewriteLegacyDocumentAsync(
            Project project,
            DocumentId documentId,
            CipherPipeline cipher,
            DecryptorDescriptor descriptor,
            ObfuscationTargetPolicy? targetPolicy,
            CancellationToken cancellationToken)
        {
            var document = project.GetDocument(documentId);
            if (document == null)
                return default;

            var root = await document.GetSyntaxRootAsync(cancellationToken);
            if (root == null)
                return default;

            // The semantic model lets the rewriter detect interpolated strings whose
            // target type is FormattableString/IFormattable, which must not be
            // converted to string.Format(...).
            var model = await document.GetSemanticModelAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            var rewriter = new StringLiteralRewriter(
                cipher,
                descriptor,
                model,
                documentId,
                targetPolicy);
            var newRoot = rewriter.Visit(root);
            return new DocumentRewrite(documentId, newRoot, rewriter.ReplacedCount);
        }

        private static DecryptorDescriptor CreateDecryptorDescriptor()
        {
            return new DecryptorDescriptor(
                "RoX" + GenerateIdentifier(14),
                GenerateIdentifier(12));
        }

        private static string GenerateIdentifier(int length)
        {
            const string firstChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
            const string restChars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

            Span<char> buffer = stackalloc char[length];
            buffer[0] = firstChars[RNG.NextInt32(firstChars.Length)];

            for (var i = 1; i < length; i++)
                buffer[i] = restChars[RNG.NextInt32(restChars.Length)];

            return new string(buffer);
        }

        private readonly record struct DocumentRewrite(
            DocumentId DocumentId,
            SyntaxNode? NewRoot,
            int ReplacedCount);
    }

    public sealed class StringEncryptionPass : IObfuscationPass
    {
        public string Name => "String Encryption";
        public string CliName => "string-encrypt";
        public string Description => "Encrypts string literals with a per-project cipher";
        public bool EnabledByDefault => true;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<StringEncryptionOptions>();
            var pass = new StringEncryptor();
            if (options.Profile == StringEncryptionProfile.Legacy)
                return await pass.EncryptLegacyAsync(context, context.TargetPolicy);

            return await pass.EncryptAsync(
                context.Solution,
                options,
                context.CancellationToken,
                context.TargetPolicy);
        }
    }
}
