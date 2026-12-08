using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoX;
using RoX.VMObfuscation;
using System.Reflection;

if (args.Length is < 2 or > 4)
{
    Console.Error.WriteLine("Usage: RoX.VMLab <fixture.cs> <report.json> [benchmark.json [plain|diverse]]");
    return 1;
}
var profile = VMInstructionProfile.Plain;
if (args.Length == 4 && (!Enum.TryParse(args[3], true, out profile) || !Enum.IsDefined(profile)))
    throw new ArgumentException("Instruction profile must be plain or diverse.");
using var workspace = new AdhocWorkspace();
var id = ProjectId.CreateNewId();
var solution = workspace.CurrentSolution.AddProject(ProjectInfo.Create(id, VersionStamp.Create(),
    "VMWorkloads", "VMWorkloads", LanguageNames.CSharp,
    parseOptions: new CSharpParseOptions(LanguageVersion.CSharp12),
    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
        optimizationLevel: OptimizationLevel.Release)));
var tpa = (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
    ?? throw new InvalidOperationException("No runtime reference assemblies.");
foreach (var reference in tpa.Split(Path.PathSeparator).Distinct())
    solution = solution.AddMetadataReference(id, MetadataReference.CreateFromFile(reference));
solution = solution.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(args[0]),
    SourceText.From(File.ReadAllText(args[0])));
var baseline = await Compile(solution);
RNG.Seed(1337);
var vm = new VMObfuscator { ReportPath = args[1], InstructionProfile = profile };
var transformed = await vm.VirtualizeAsync(solution);
// Reparse the serialized source rather than trusting only in-memory Roslyn trees.
foreach (var document in transformed.Projects.Single().Documents)
{
    var root = await document.GetSyntaxRootAsync() ?? throw new InvalidOperationException("Missing syntax.");
    transformed = transformed.WithDocumentText(document.Id, SourceText.From(root.NormalizeWhitespace().ToFullString()));
}
var output = await Compile(transformed);
var expected = Invoke(baseline.Assembly);
var actual = Invoke(output.Assembly);
if (!Equals(expected, actual)) throw new InvalidOperationException($"Runtime mismatch: {expected} != {actual}");
foreach (var group in vm.LastReport.Methods.GroupBy(m => (m.Status, m.Reason)).OrderByDescending(g => g.Count()))
    Console.WriteLine($"{group.Count(),3} {group.Key.Status}: {group.Key.Reason}");
Console.WriteLine($"Seed=1337; runtime={Environment.Version}; behavior={actual}; serialized output compiled and matched.");
if (args.Length >= 3)
    VMBenchmarks.Run(baseline.Assembly, output.Assembly, vm.LastReport, baseline.Bytes, output.Bytes, args[2]);
return 0;

static object? Invoke(Assembly assembly) => assembly.GetType("Samples")!
    .GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);

static async Task<(Assembly Assembly, int Bytes)> Compile(Solution solution)
{
    var compilation = (await solution.Projects.Single().GetCompilationAsync())!
        .WithAssemblyName("VMLab_" + Guid.NewGuid().ToString("N"));
    using var stream = new MemoryStream();
    var result = compilation.Emit(stream);
    if (!result.Success) throw new InvalidOperationException(string.Join("\n",
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
    var bytes = stream.ToArray();
    return (Assembly.Load(bytes), bytes.Length);
}
