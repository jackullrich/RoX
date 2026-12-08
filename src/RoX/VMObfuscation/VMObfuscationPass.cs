using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace RoX.VMObfuscation
{
    public sealed class VMObfuscationPass : IObfuscationPass
    {
        public string Name => "VM Obfuscation";
        public string CliName => "vm";
        public string Description => "Virtualizes method bodies into custom bytecode with a stack-based interpreter";

        // Opt-in: the stack interpreter does not yet reproduce the full C# type
        // system (notably managed references, nullable value lifting, and async
        // state machines). Both frontends fail closed, but the pass remains explicit
        // while the supported surface grows. Enable it with --enable vm.
        public bool EnabledByDefault => false;
        public AttributeTargetingSupport AttributeTargeting
            => AttributeTargetingSupport.Targetable;

        public async Task<Solution> ExecuteAsync(PassContext context)
        {
            var options = context.GetOptions<VMOptions>();
            var pass = new VMObfuscator();
            pass.ApplyOptions(options);
            return await pass.VirtualizeAsync(
                context.Solution,
                context.CancellationToken,
                context.TargetPolicy);
        }
    }

    public sealed class VMObfuscator
    {
        public int Probability { get; set; } = 100;
        public int MinStatements { get; set; } = 3;
        public string? ReportPath { get; set; }
        public VMInstructionProfile InstructionProfile { get; set; }
        public VMReport LastReport { get; private set; } = new();

        public void ApplyOptions(VMOptions options)
        {
            Probability = options.Probability;
            MinStatements = options.MinStatements;
            ReportPath = options.ReportPath;
            InstructionProfile = options.InstructionProfile;
        }

        public Task<Solution> VirtualizeAsync(
            Solution solution,
            CancellationToken cancellationToken = default)
            => VirtualizeAsync(solution, cancellationToken, targetPolicy: null);

        public async Task<Solution> VirtualizeAsync(
            Solution solution,
            CancellationToken cancellationToken,
            ObfuscationTargetPolicy? targetPolicy)
        {
            if (!Enum.IsDefined(InstructionProfile)) throw new ArgumentOutOfRangeException(nameof(InstructionProfile));
            LastReport = new VMReport();
            Solution newSln = solution;

            foreach (var projId in newSln.ProjectIds)
            {
                var proj = newSln.GetProject(projId);
                if (proj == null) continue;

                // Generate per-project randomized opcode mapping
                var mapping = VMOpcodeMapping.GenerateRandom(InstructionProfile);

                // Generate interpreter class
                var (interpreterUnit, interpreterClassName) = InterpreterSyntaxGen.Generate(mapping);

                // Find the Exec method name from the generated interpreter
                var execMethodName = interpreterUnit.DescendantNodes()
                    .OfType<MethodDeclarationSyntax>()
                    .First().Identifier.Text;

                // Collect existing doc IDs before injection
                var existingDocIds = new HashSet<DocumentId>(proj.DocumentIds);

                // Phase 1: Compile all eligible methods
                var compiledMethods = new List<VMMethodData>();
                var methodKeys = new Dictionary<string, int>(); // method key -> index

                foreach (var docId in proj.DocumentIds)
                {
                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(cancellationToken);
                    if (root == null) continue;

                    var model = await doc.GetSemanticModelAsync(cancellationToken);
                    if (model == null) continue;

                    var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>();

                    foreach (var method in methods)
                    {
                        var symbol = model.GetDeclaredSymbol(method, cancellationToken);
                        void Record(string status, string reason, string? frontend = null, int bytes = 0)
                        {
                            LastReport.Methods.Add(new VMMethodReport(proj.Name,
                                symbol?.ToDisplayString() ?? method.Identifier.Text,
                                doc.FilePath ?? doc.Name,
                                method.GetLocation().GetLineSpan().StartLinePosition.Line + 1,
                                status, reason, frontend, bytes));
                        }
                        if (symbol == null)
                        {
                            Record("unsupported", "Method symbol could not be resolved.");
                            continue;
                        }

                        if (targetPolicy != null
                            && !targetPolicy.IsSelected(
                                docId,
                                symbol,
                                "vm",
                                enabledByDefault: false))
                        {
                            Record("excluded-policy", "Excluded by attribute or symbol targeting.");
                            continue;
                        }

                        if (!VMMethodFilter.IsStructuralCandidate(method, MinStatements))
                        {
                            var status = VMMethodFilter.IsStructuralCandidate(method, 0)
                                ? "below-minimum" : "unsupported-shape";
                            Record(status, VMMethodFilter.ExplainRejection(method, model, MinStatements));
                            continue;
                        }

                        bool legacyEligible = VMMethodFilter.IsEligible(
                                method,
                                model,
                                MinStatements)
                            || VMMethodFilter.IsStructuredCleanupEligible(
                                method,
                                model,
                                MinStatements);
                        bool semanticCandidate = !legacyEligible
                            && VMSemanticVMCompiler.ShouldAttempt(method)
                            && VMMethodFilter.PassesSharedSafetyChecks(
                                method,
                                model,
                                MinStatements);
                        if (!legacyEligible && !semanticCandidate)
                        {
                            Record("unsupported", VMMethodFilter.ExplainRejection(method, model, MinStatements));
                            continue;
                        }

                        if (!RNG.Roll(Probability))
                        {
                            Record("excluded-probability", $"Not selected at probability {Probability}%.");
                            continue;
                        }

                        var key = MethodStubRewriter.GetMethodKey(symbol);
                        if (methodKeys.ContainsKey(key))
                        {
                            Record("duplicate", "Method key was already compiled.");
                            continue;
                        }

                        try
                        {
                            VMCompilationResult result;
                            if (semanticCandidate)
                            {
                                var attempt = VMSemanticVMCompiler.Compile(
                                    method,
                                    model,
                                    mapping,
                                    cancellationToken);
                                if (!attempt.IsSuccess || attempt.Result == null)
                                {
                                    Record(attempt.CompilerFailure ? "compiler-failure" : "unsupported", string.Join("; ", attempt.Diagnostics), "semantic");
                                    Console.WriteLine(
                                        $"[!] VM: Semantic frontend skipped {symbol.ToDisplayString()}: "
                                        + string.Join("; ", attempt.Diagnostics));
                                    continue;
                                }

                                result = attempt.Result;
                            }
                            else
                            {
                                var compiler = new VMCompiler(model, mapping);
                                result = compiler.Compile(method);
                            }

                            var paramNames = method.ParameterList.Parameters
                                .Select(p => p.Identifier.Text).ToList();

                            var returnType = CallTableBuilder.FormatType(symbol.ReturnType);

                            var methodData = new VMMethodData
                            {
                                Index = compiledMethods.Count,
                                Result = result,
                                MethodName = symbol.Name,
                                IsStatic = symbol.IsStatic,
                                ReturnsVoid = symbol.ReturnsVoid,
                                ReturnTypeDisplay = returnType,
                                ParameterTypeDisplays = symbol.Parameters
                                    .Select(p => CallTableBuilder.FormatType(p.Type)).ToList(),
                                ParameterNames = paramNames,
                            };

                            methodKeys[key] = compiledMethods.Count;
                            compiledMethods.Add(methodData);
                            Record("virtualized", "Compiled successfully.", semanticCandidate ? "semantic" : "legacy",
                                result.Bytecode.Length);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Record(ex is NotSupportedException ? "unsupported" : "compiler-failure",
                                $"{ex.GetType().Name}: {ex.Message}", semanticCandidate ? "semantic" : "legacy");
                            Console.WriteLine(
                                $"[!] VM: Skipping {symbol.ToDisplayString()} after compiler failure: "
                                + $"{ex.GetType().Name}: {ex.Message}");
                        }
                    }
                }

                if (compiledMethods.Count == 0)
                    continue;

                var bridgesByHost = new Dictionary<string, List<VMBridgeMethod>>();
                var bridgeKeys = new HashSet<string>();
                foreach (var methodData in compiledMethods)
                {
                    foreach (var bridge in methodData.Result.CallTable.Bridges)
                    {
                        if (!bridgeKeys.Add(bridge.Key))
                            continue;

                        if (!bridgesByHost.TryGetValue(bridge.HostTypeKey, out var list))
                        {
                            list = new List<VMBridgeMethod>();
                            bridgesByHost[bridge.HostTypeKey] = list;
                        }

                        list.Add(bridge);
                    }
                }

                // Phase 2: Generate VMData class
                var (dataUnit, dataClassName) = VMDataSyntaxGen.Generate(compiledMethods, interpreterClassName);

                // Phase 3: Build stub info for each compiled method
                var stubs = new Dictionary<string, MethodStubInfo>();
                foreach (var (key, index) in methodKeys)
                {
                    var m = compiledMethods[index];
                    stubs[key] = new MethodStubInfo
                    {
                        InterpreterClassName = interpreterClassName,
                        ExecMethodName = execMethodName,
                        DataClassName = dataClassName,
                        MethodIndex = index,
                        NumLocals = m.Result.NumLocals,
                        MaxStack = m.Result.MaxStack,
                        IsStatic = m.IsStatic,
                        ParameterNames = m.ParameterNames,
                    };
                }

                // Phase 4: Inject interpreter document
                string? interpFilePath = null;
                if (proj.FilePath != null)
                {
                    var projDir = Path.GetDirectoryName(proj.FilePath);
                    if (projDir != null)
                        interpFilePath = Path.Combine(projDir, interpreterClassName + ".cs");
                }
                var interpDoc = proj.AddDocument(
                    interpreterClassName + ".cs", interpreterUnit, filePath: interpFilePath);
                newSln = interpDoc.Project.Solution;

                // Re-fetch project
                proj = newSln.GetProject(projId);
                if (proj == null) continue;

                // Phase 5: Inject data document
                string? dataFilePath = null;
                if (proj.FilePath != null)
                {
                    var projDir = Path.GetDirectoryName(proj.FilePath);
                    if (projDir != null)
                        dataFilePath = Path.Combine(projDir, dataClassName + ".cs");
                }
                var dataDoc = proj.AddDocument(
                    dataClassName + ".cs", dataUnit, filePath: dataFilePath);
                newSln = dataDoc.Project.Solution;

                // Re-fetch project
                proj = newSln.GetProject(projId);
                if (proj == null) continue;

                // Phase 6: Inject bridge methods into source types
                if (bridgesByHost.Count > 0)
                {
                    var injectedHosts = new HashSet<string>();
                    foreach (var docId in proj.DocumentIds)
                    {
                        if (!existingDocIds.Contains(docId))
                            continue;

                        var doc = newSln.GetDocument(docId);
                        if (doc == null) continue;

                        var root = await doc.GetSyntaxRootAsync(cancellationToken);
                        if (root == null) continue;

                        var model = await doc.GetSemanticModelAsync(cancellationToken);
                        if (model == null) continue;

                        var bridgeRewriter = new VMBridgeRewriter(bridgesByHost, injectedHosts, model);
                        var newRoot = bridgeRewriter.Visit(root);
                        if (bridgeRewriter.RewrittenCount > 0)
                            newSln = newSln.WithDocumentSyntaxRoot(docId, newRoot!);
                    }

                    // The call table already refers to every bridge by name. One that
                    // found no declaration to live in would leave output that cannot
                    // compile.
                    var missingHosts = bridgesByHost.Keys.Where(host => !injectedHosts.Contains(host)).ToList();
                    if (missingHosts.Count > 0)
                    {
                        throw new InvalidOperationException(
                            "VM bridge host declaration not found for "
                            + string.Join(", ", missingHosts.OrderBy(host => host, StringComparer.Ordinal))
                            + "; refusing incomplete output.");
                    }
                }

                // Phase 7: Rewrite method bodies
                int rewrittenTotal = 0;
                foreach (var docId in proj.DocumentIds)
                {
                    if (!existingDocIds.Contains(docId))
                        continue;

                    var doc = newSln.GetDocument(docId);
                    if (doc == null) continue;

                    var root = await doc.GetSyntaxRootAsync(cancellationToken);
                    if (root == null) continue;

                    var model = await doc.GetSemanticModelAsync(cancellationToken);
                    if (model == null) continue;

                    var rewriter = new MethodStubRewriter(stubs, model);
                    var newRoot = rewriter.Visit(root);

                    if (rewriter.RewrittenCount > 0)
                    {
                        newSln = newSln.WithDocumentSyntaxRoot(docId, newRoot!);
                        rewrittenTotal += rewriter.RewrittenCount;
                    }
                }

                if (rewrittenTotal != compiledMethods.Count)
                    throw new InvalidOperationException("VM compiled/replaced method counts disagree; refusing incomplete output.");
                Console.WriteLine($"[+] Virtualized {rewrittenTotal} methods in {proj.Name} ({compiledMethods.Sum(m => m.Result.Bytecode.Length)} bytes of bytecode)");
            }

            Console.WriteLine($"[+] VM coverage: {LastReport.Virtualized}/{LastReport.Considered} method declarations virtualized.");
            if (!string.IsNullOrWhiteSpace(ReportPath))
            {
                LastReport.Save(ReportPath);
                Console.WriteLine($"[+] VM report: {ReportPath}");
            }
            return newSln;
        }

    }
}
