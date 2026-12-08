using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.ConstantEncoding;
using RoX.DelegateProxy;
using Xunit;

namespace RoX.Tests;

// Every test here seeds the global RNG, so the class joins the non-parallel RNG
// collection and restores the unseeded generator after each test.
[Collection("Global RNG")]
public sealed class DelegateProxyTableTests : IDisposable
{
    // Static calls, instance calls, constructors, void and value-returning targets, a
    // readonly struct receiver, framework callees, and calls made from static field
    // initializers, an instance field initializer and a static constructor.
    private const string WorkloadSource = """
        namespace Demo;

        public sealed class Counter
        {
            private int _value;

            public Counter(int start)
            {
                _value = start;
            }

            public int Add(int amount)
            {
                _value += amount;
                return _value;
            }

            public void Reset()
            {
                _value = 0;
            }

            internal static int Twice(int value)
            {
                return value * 2;
            }

            internal static int Triple(int value)
            {
                return value * 3;
            }

            internal static int Negate(int value)
            {
                return -value;
            }

            internal static string Label(string prefix, int value)
            {
                return string.Concat(prefix, value.ToString());
            }
        }

        public readonly struct Point
        {
            public Point(int x, int y)
            {
                X = x;
                Y = y;
            }

            public int X { get; }

            public int Y { get; }

            public int Sum()
            {
                return X + Y;
            }
        }

        public static class Log
        {
            private static readonly System.Text.StringBuilder Buffer = new System.Text.StringBuilder();

            public static void Write(string text)
            {
                Buffer.Append(text);
                Buffer.Append(';');
            }

            public static string Dump()
            {
                return Buffer.ToString();
            }
        }

        public static class Defaults
        {
            public static readonly int Seeded = Counter.Twice(21);
            public static readonly Counter Shared = new Counter(Counter.Triple(5));
            public static readonly string Banner;

            static Defaults()
            {
                Banner = Counter.Label("init", Shared.Add(Seeded));
                Log.Write(Banner);
            }
        }

        public class Holder
        {
            private static readonly int Offset = Counter.Negate(-7);
            private readonly int _own = Counter.Twice(4);

            public int Read()
            {
                return Offset + _own;
            }
        }

        public static class Program
        {
            public static string Run()
            {
                var counter = new Counter(3);
                int a = counter.Add(4);
                int b = Counter.Twice(a);
                int c = Counter.Triple(b);
                counter.Reset();
                int d = counter.Add(Counter.Negate(c));
                var point = new Point(a, b);
                int e = point.Sum();
                var holder = new Holder();
                Log.Write(Counter.Label("a", a));
                Log.Write(Counter.Label("e", e));

                int total = 0;
                for (int i = 0; i < 5; i++)
                {
                    total += Counter.Twice(i) + Counter.Triple(i);
                }

                return string.Concat(
                    Counter.Label("r", d + total + holder.Read() + Defaults.Seeded),
                    "|",
                    Log.Dump());
            }
        }
        """;

    private const string WorkloadResult = "r65|a7;e21;init57;";

    // The source the direct-profile pin below was captured from. Do not edit it
    // without re-capturing the pin.
    private const string PinSource = """
        namespace Demo;

        public sealed class Counter
        {
            private int _value;

            public Counter(int start)
            {
                _value = start;
            }

            public int Add(int amount)
            {
                _value += amount;
                return _value;
            }

            public void Reset()
            {
                _value = 0;
            }

            internal static int Twice(int value)
            {
                return value * 2;
            }

            internal static string Label(string prefix, int value)
            {
                return string.Concat(prefix, value.ToString());
            }
        }

        public static class Program
        {
            public static string Run()
            {
                var counter = new Counter(3);
                int a = counter.Add(4);
                int b = Counter.Twice(a);
                counter.Reset();
                int c = counter.Add(b);
                return Counter.Label("v", c + System.Math.Max(a, b));
            }
        }
        """;

    public void Dispose()
    {
        RNG.Reset();
    }

    public static IEnumerable<object[]> ProfilesAndSeeds()
    {
        foreach (var profile in new[] { DelegateProxyProfile.Table, DelegateProxyProfile.Mixed })
        {
            for (int seed = 1; seed <= 8; seed++)
                yield return new object[] { profile, seed };
        }
    }

    [Theory]
    [MemberData(nameof(ProfilesAndSeeds))]
    public async Task TableAndMixed_CompileAndPreserveRuntimeBehavior(DelegateProxyProfile profile, int seed)
    {
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            TestWorkspaceBuilder.CreateProject(WorkloadSource).Solution, "Demo.Program", "Run");
        Assert.Equal(WorkloadResult, original);

        var (solution, pass) = await RunPassAsync(WorkloadSource, profile, seed);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution));
        Assert.True(pass.ProxiedCount >= 20, $"Only {pass.ProxiedCount} call sites were proxied.");
        Assert.Equal(0, pass.TableFallbackCount);

        if (profile == DelegateProxyProfile.Table)
        {
            Assert.Equal(pass.ProxiedCount, pass.TableRoutedCount);
        }
        else
        {
            Assert.InRange(pass.TableRoutedCount, 1, pass.ProxiedCount - 1);
        }

        Assert.Equal(pass.TableRoutedCount, (await GetTableCallSitesAsync(solution)).Count);

        var obfuscated = await TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Program", "Run");
        Assert.Equal(original, obfuscated);
    }

    [Theory]
    [InlineData(DelegateProxyProfile.Table)]
    [InlineData(DelegateProxyProfile.Mixed)]
    public async Task TableAndMixed_ReentrantStaticInitializationSeesAReadyTable(DelegateProxyProfile profile)
    {
        // First's initializer calls into Second, whose initializer calls back into
        // First while First is still initializing. Every one of those calls is proxied.
        const string source = """
            namespace Demo;

            public static class First
            {
                public static readonly int Value = Second.Compute(2);

                internal static int Helper(int value)
                {
                    return value + 1;
                }
            }

            public static class Second
            {
                private static readonly int Base = First.Helper(10);

                internal static int Compute(int value)
                {
                    return Base * value;
                }
            }

            public static class Program
            {
                public static int Run()
                {
                    return First.Value + Second.Compute(3);
                }
            }
            """;

        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            TestWorkspaceBuilder.CreateProject(source).Solution, "Demo.Program", "Run");
        Assert.Equal(55, original);

        for (int seed = 1; seed <= 4; seed++)
        {
            var (solution, pass) = await RunPassAsync(source, profile, seed);

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution));
            Assert.Equal(3, pass.ProxiedCount);
            Assert.Equal(original, await TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Program", "Run"));
        }
    }

    [Fact]
    public async Task Table_UsesTypedTablesWithLazyInitializationAndNoDirectWrappers()
    {
        var (solution, _) = await RunPassAsync(WorkloadSource, DelegateProxyProfile.Table, seed: 11);
        var helper = await GetHelperRootAsync(solution);
        var helperClass = helper.DescendantNodes().OfType<ClassDeclarationSyntax>().Single();

        // Every table is an array of a delegate type generated for exactly one
        // signature, never object, Delegate or a cast.
        var delegateNames = helperClass.Members.OfType<DelegateDeclarationSyntax>()
            .Select(d => d.Identifier.ValueText)
            .ToHashSet();
        var tableFields = helperClass.Members.OfType<FieldDeclarationSyntax>().ToList();

        Assert.NotEmpty(tableFields);
        Assert.Equal(delegateNames.Count, tableFields.Count);
        foreach (var field in tableFields)
        {
            var arrayType = Assert.IsType<ArrayTypeSyntax>(field.Declaration.Type);
            Assert.Contains(arrayType.ElementType.ToString(), delegateNames);

            // Lazy: no field initializer and no static constructor to order against.
            Assert.All(field.Declaration.Variables, variable => Assert.Null(variable.Initializer));
        }

        Assert.Empty(helperClass.Members.OfType<ConstructorDeclarationSyntax>());
        Assert.Empty(helperClass.Members.OfType<PropertyDeclarationSyntax>());
        Assert.DoesNotContain(
            helper.DescendantNodes().OfType<CastExpressionSyntax>(),
            cast => cast.Type.ToString() != "uint" && cast.Type.ToString() != "int");

        var helperText = helper.ToFullString();
        Assert.DoesNotContain("DynamicInvoke", helperText);
        Assert.DoesNotContain("object", helperText);
        Assert.Contains("throw new global::System.InvalidOperationException()", helperText);

        // One resolver: int (int, int).
        Assert.Single(GetResolverMethods(helper));
    }

    [Fact]
    public async Task Direct_IsByteIdenticalToThePassBeforeTablesExisted()
    {
        // Captured from the pass as it was before the table profile was added, with
        // seed 20261109 and ProxyProbability 100 over PinSource: the SHA-256 of every
        // document (name, newline, text; joined by "\n---\n"; CRLF folded to LF) and
        // the next RNG value after the pass. A change to either means the direct
        // profile no longer reproduces earlier output or draws differently from RNG.
        const string expectedHash = "994129E24DEC69BF0A85C92DC5A41C81BFAAFA2755158498BD2CDA88DF44E486";
        const int expectedNextRandom = 1941356489;

        RNG.Seed(20261109);
        var defaultPass = new DelegateProxyPass { ProxyProbability = 100 };
        var defaultSolution = await defaultPass.RunPassAsync(
            TestWorkspaceBuilder.CreateProject(PinSource).Solution);
        var defaultNext = RNG.NextInt32();

        RNG.Seed(20261109);
        var explicitPass = new DelegateProxyPass();
        explicitPass.ApplyOptions(new DelegateProxyOptions
        {
            ProxyProbability = 100,
            Profile = DelegateProxyProfile.Direct,
        });
        var explicitSolution = await explicitPass.RunPassAsync(
            TestWorkspaceBuilder.CreateProject(PinSource).Solution);
        var explicitNext = RNG.NextInt32();

        Assert.Equal(DelegateProxyProfile.Direct, new DelegateProxyOptions().Profile);
        Assert.Equal(DelegateProxyProfile.Direct, defaultPass.Profile);

        Assert.Equal(expectedHash, await HashSolutionAsync(defaultSolution));
        Assert.Equal(expectedNextRandom, defaultNext);
        Assert.Equal(expectedHash, await HashSolutionAsync(explicitSolution));
        Assert.Equal(expectedNextRandom, explicitNext);

        Assert.Equal(9, defaultPass.ProxiedCount);
        Assert.Equal(0, defaultPass.TableRoutedCount);

        // And no table helper of any kind.
        var helper = await GetHelperRootAsync(defaultSolution);
        Assert.Empty(helper.DescendantNodes().OfType<ArrayTypeSyntax>());
        Assert.Empty(GetResolverMethods(helper));
        Assert.Empty(await GetTableCallSitesAsync(defaultSolution));
    }

    [Theory]
    [InlineData(DelegateProxyProfile.Table)]
    [InlineData(DelegateProxyProfile.Mixed)]
    public async Task TableAndMixed_SameSeedIsByteIdentical_DifferentSeedsChangeTheResolver(
        DelegateProxyProfile profile)
    {
        var (first, _) = await RunPassAsync(WorkloadSource, profile, seed: 1337);
        var (second, _) = await RunPassAsync(WorkloadSource, profile, seed: 1337);
        var (other, _) = await RunPassAsync(WorkloadSource, profile, seed: 7331);

        Assert.Equal(await JoinSolutionAsync(first), await JoinSolutionAsync(second));
        Assert.NotEqual(await JoinSolutionAsync(first), await JoinSolutionAsync(other));

        // Names differ between seeds anyway, so compare the arithmetic itself: the
        // operators and constants of the resolver body with identifiers ignored.
        var firstArithmetic = DescribeArithmetic(GetResolverMethods(await GetHelperRootAsync(first)).Single());
        var secondArithmetic = DescribeArithmetic(GetResolverMethods(await GetHelperRootAsync(second)).Single());
        var otherArithmetic = DescribeArithmetic(GetResolverMethods(await GetHelperRootAsync(other)).Single());

        Assert.Equal(firstArithmetic, secondArithmetic);
        Assert.NotEqual(firstArithmetic, otherArithmetic);
    }

    [Fact]
    public void IndexResolver_ShapeAndConstantsComeFromTheSeed()
    {
        var descriptions = new List<string>();
        var shapes = new HashSet<IndexResolverShape>();

        for (int seed = 1; seed <= 24; seed++)
        {
            RNG.Seed(seed);
            var resolver = ProxyIndexResolver.Create();
            shapes.Add(resolver.Shape);
            descriptions.Add(resolver.BuildMethodCode("R"));

            RNG.Seed(seed);
            Assert.Equal(resolver.BuildMethodCode("R"), ProxyIndexResolver.Create().BuildMethodCode("R"));
        }

        Assert.Equal(Enum.GetValues<IndexResolverShape>().Length, shapes.Count);
        Assert.Equal(descriptions.Count, descriptions.Distinct().Count());
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public async Task IndexResolver_EmittedCodeComputesWhatThePassEvaluates(int shapeValue, bool overflowChecks)
    {
        var shape = (IndexResolverShape)shapeValue;
        Assert.True(Enum.IsDefined(shape));

        RNG.Seed(4242 + shapeValue);
        var resolver = ProxyIndexResolver.Create(shape);

        var keys = new List<int> { 0, 1, -1, 2, int.MaxValue, int.MinValue, 12345, -98765, 0x7F00FF00 };
        for (int i = 0; i < 120; i++)
            keys.Add(unchecked((int)RNG.NextUInt32()));
        var slotCounts = new[] { 1, 2, 3, 5, 7, 8, 16, 31, 100, 1000, 65537 };

        var expected = new StringBuilder();
        foreach (var key in keys)
        {
            foreach (var slotCount in slotCounts)
                expected.Append(resolver.Evaluate(key, slotCount)).Append(',');
        }

        var keyList = string.Join(", ", keys.Select(key =>
            "unchecked((int)0x" + unchecked((uint)key).ToString("X8", CultureInfo.InvariantCulture) + "u)"));
        var source = $$"""
            public static class Probe
            {
                {{resolver.BuildMethodCode("Resolve")}}

                public static string Run()
                {
                    int[] keys = new int[] { {{keyList}} };
                    int[] slotCounts = new int[] { {{string.Join(", ", slotCounts)}} };
                    var result = new System.Text.StringBuilder();
                    foreach (int key in keys)
                    {
                        foreach (int slotCount in slotCounts)
                        {
                            result.Append(Resolve(key, slotCount)).Append(',');
                        }
                    }

                    return result.ToString();
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var options = (CSharpCompilationOptions)project.CompilationOptions!;
        project = project.WithCompilationOptions(options.WithOverflowChecks(overflowChecks));

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(project.Solution));
        var actual = await TestWorkspaceBuilder.CompileAndInvokeAsync(project.Solution, "Probe", "Run");
        Assert.Equal(expected.ToString(), actual);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void IndexResolver_FindsAVerifiedSeedForEverySlot(int shapeValue)
    {
        RNG.Seed(900 + shapeValue);
        var resolver = ProxyIndexResolver.Create((IndexResolverShape)shapeValue);

        foreach (var slotCount in new[] { 1, 2, 7, 64, 257 })
        {
            int salt = RNG.NextInt32();
            for (int slot = 0; slot < slotCount; slot++)
            {
                Assert.True(resolver.TryFindSeed(salt, slotCount, slot, out int seed));
                Assert.True(seed >= 0);
                Assert.Equal(slot, resolver.Evaluate(seed ^ salt, slotCount));
            }
        }
    }

    [Fact]
    public void IndexResolver_ReportsFailureForAnUnreachableSlot()
    {
        RNG.Seed(5);

        // `x | 1` is always odd, so slot 0 of a two-slot table cannot be reached.
        var resolver = new ProxyIndexResolver(
            IndexResolverShape.XorOrShift,
            new[] { new IndexStep(IndexStepKind.Or, 1u) });

        Assert.False(resolver.TryFindSeed(salt: 0, slotCount: 2, slot: 0, out _));
        Assert.True(resolver.TryFindSeed(salt: 0, slotCount: 2, slot: 1, out int seed));
        Assert.Equal(1, resolver.Evaluate(seed, 2));
        Assert.False(resolver.TryFindSeed(salt: 0, slotCount: 2, slot: 2, out _));
    }

    [Fact]
    public async Task Table_FallsBackToDirectWhenNoSeedReachesTheSlot()
    {
        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            TestWorkspaceBuilder.CreateProject(WorkloadSource).Solution, "Demo.Program", "Run");

        int fallbacks = 0;
        int routed = 0;

        for (int seed = 1; seed <= 4; seed++)
        {
            RNG.Seed(seed);
            var pass = new DelegateProxyPass
            {
                ProxyProbability = 100,
                Profile = DelegateProxyProfile.Table,

                // `x % 1` is always 0: only slot 0 of each table is reachable, so every
                // callee that is not in slot 0 has to fall back.
                IndexResolverFactory = () => new ProxyIndexResolver(
                    IndexResolverShape.ModularFold,
                    new[] { new IndexStep(IndexStepKind.Modulus, 1u) }),
            };

            var solution = await pass.RunPassAsync(TestWorkspaceBuilder.CreateProject(WorkloadSource).Solution);

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution));
            Assert.Equal(pass.ProxiedCount, pass.TableRoutedCount + pass.TableFallbackCount);
            Assert.Equal(pass.TableRoutedCount, (await GetTableCallSitesAsync(solution)).Count);
            Assert.Equal(original, await TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Program", "Run"));

            fallbacks += pass.TableFallbackCount;
            routed += pass.TableRoutedCount;
        }

        Assert.True(fallbacks > 0, "The restricted resolver never forced a fallback.");
        Assert.True(routed > 0, "The restricted resolver never routed a call through a table.");
    }

    [Fact]
    public async Task Table_RepeatedCalleeDoesNotShareOneSeed()
    {
        const string source = """
            namespace Demo;

            public static class Program
            {
                internal static int Step(int value)
                {
                    return value + 3;
                }

                public static int Run()
                {
                    int value = 0;
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    value = Step(value);
                    return value;
                }
            }
            """;

        var (solution, pass) = await RunPassAsync(source, DelegateProxyProfile.Table, seed: 77);

        Assert.Equal(12, pass.TableRoutedCount);
        var seeds = (await GetTableCallSitesAsync(solution)).Select(site => site.Seed).ToList();
        Assert.Equal(12, seeds.Count);
        Assert.Equal(12, seeds.Distinct().Count());
        Assert.Equal(36, await TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Program", "Run"));
    }

    [Fact]
    public async Task Table_RefLikeSignaturesKeepTheDirectShape()
    {
        const string source = """
            using System;

            namespace Demo;

            public static class Program
            {
                internal static int Sum(ReadOnlySpan<int> values)
                {
                    int total = 0;
                    foreach (int value in values)
                    {
                        total += value;
                    }

                    return total;
                }

                internal static int Scale(int value)
                {
                    return value * 10;
                }

                public static int Run()
                {
                    int[] data = new int[] { 1, 2, 3, 4 };
                    ReadOnlySpan<int> span = data;
                    return Scale(Sum(span));
                }
            }
            """;

        var original = await TestWorkspaceBuilder.CompileAndInvokeAsync(
            TestWorkspaceBuilder.CreateProject(source).Solution, "Demo.Program", "Run");
        Assert.Equal(100, original);

        var (solution, pass) = await RunPassAsync(source, DelegateProxyProfile.Table, seed: 3);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(solution));
        Assert.Equal(2, pass.ProxiedCount);
        Assert.Equal(1, pass.TableRoutedCount);
        Assert.Equal(0, pass.TableFallbackCount);

        // The span call still goes through a direct wrapper property; no table holds
        // a delegate with a ref-like parameter.
        var helper = await GetHelperRootAsync(solution);
        Assert.Single(helper.DescendantNodes().OfType<PropertyDeclarationSyntax>());
        var tableDelegates = helper.DescendantNodes().OfType<FieldDeclarationSyntax>()
            .Select(field => field.Declaration.Type)
            .OfType<ArrayTypeSyntax>()
            .Select(array => array.ElementType.ToString())
            .ToHashSet();
        Assert.Single(tableDelegates);
        Assert.All(
            helper.DescendantNodes().OfType<DelegateDeclarationSyntax>()
                .Where(d => tableDelegates.Contains(d.Identifier.ValueText)),
            d => Assert.DoesNotContain("Span", d.ParameterList.ToString()));

        Assert.Equal(original, await TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Program", "Run"));
    }

    [Theory]
    [InlineData(ConstantEncodingProfile.Stateful)]
    [InlineData(ConstantEncodingProfile.Masked)]
    [InlineData(ConstantEncodingProfile.Mba)]
    public async Task Table_ThenConstantEncoding_StillResolvesTheSameSlots(ConstantEncodingProfile constantProfile)
    {
        var (proxied, pass) = await RunPassAsync(WorkloadSource, DelegateProxyProfile.Table, seed: 2026);
        var seedsBefore = await GetTableCallSitesAsync(proxied);
        Assert.Equal(pass.TableRoutedCount, seedsBefore.Count);
        Assert.Contains(seedsBefore, site => site.Seed >= 2);

        var encoder = new ConstantEncoder
        {
            Profile = constantProfile,
            EncodeProbability = 100,
            StateProbability = 100,
        };
        var encoded = await encoder.EncodeAsync(proxied);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(encoded));
        Assert.True(encoder.EncodedCount > 0);

        // No call site still passes a plain literal seed that the encoder could
        // have rewritten, and the resolver's own constants were encoded too.
        Assert.DoesNotContain(await GetTableCallSitesAsync(encoded), site => site.Seed >= 2);
        var helperId = proxied.Projects.Single().Documents.Single(d => d.Name != "Test1.cs").Id;
        var helperAfter = (await encoded.GetDocument(helperId)!.GetSyntaxRootAsync())!;
        var resolverBefore = GetResolverMethods(await GetHelperRootAsync(proxied)).Single();
        var resolverConstants = resolverBefore.DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.NumericLiteralToken) && token.Text.StartsWith("0x"))
            .Select(token => token.Text)
            .ToList();
        Assert.NotEmpty(resolverConstants);

        var resolverAfter = GetResolverMethods(helperAfter).Single().ToString();
        Assert.All(resolverConstants, constant => Assert.DoesNotContain(constant, resolverAfter));

        Assert.Equal(
            WorkloadResult,
            await TestWorkspaceBuilder.CompileAndInvokeAsync(encoded, "Demo.Program", "Run"));
    }

    [Theory]
    [InlineData(DelegateProxyProfile.Table, false)]
    [InlineData(DelegateProxyProfile.Mixed, false)]
    [InlineData(DelegateProxyProfile.Table, true)]
    [InlineData(DelegateProxyProfile.Mixed, true)]
    public async Task TableAndMixed_SurviveTheRestOfThePipelineAtFullProbability(
        DelegateProxyProfile profile,
        bool everyRegisteredPass)
    {
        for (int seed = 101; seed <= 103; seed++)
        {
            RNG.Seed(seed);
            var project = TestWorkspaceBuilder.CreateProject(WorkloadSource);

            // Either the default pass set, or all registered passes including the
            // opt-in vm, opaque-pred and ns-flatten.
            var registry = ObfuscationPipeline.CreateDefaultRegistry();
            var pipeline = ObfuscationPipeline.Build(
                registry,
                everyRegisteredPass ? registry.Select(pass => pass.CliName).ToList() : null);

            var passNames = pipeline.Passes.Select(pass => pass.CliName).ToList();
            Assert.Contains("delegate-proxy", passNames);
            Assert.Contains("string-encrypt", passNames);
            Assert.Contains("const-encode", passNames);
            Assert.Contains("control-flow", passNames);
            Assert.Contains("rename", passNames);
            Assert.Equal(everyRegisteredPass ? registry.Count : 8, passNames.Count);

            var context = new PassContext { Solution = project.Solution };
            context.SetOptions(new DelegateProxyOptions { ProxyProbability = 100, Profile = profile });
            context.SetOptions(new OpaquePredicateOptions { WrapProbability = 100 });
            context.SetOptions(new ConstantEncoderOptions { EncodeProbability = 100, StateProbability = 100 });
            context.SetOptions(new StringEncryptionOptions
            {
                StateProbability = 100,
                SinkProbability = 100,
                CompareProbability = 100,
            });
            context.SetOptions(new VMOptions { Probability = 100, MinStatements = 1 });

            await pipeline.ExecuteAsync(context);

            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(context.Solution));
            Assert.True(
                await CountTableFieldsAsync(context.Solution) > 0,
                $"Seed {seed}: no computed call table survived the pipeline.");

            // The entry point is public API, which balanced rename safety preserves.
            Assert.Equal(
                WorkloadResult,
                await TestWorkspaceBuilder.CompileAndInvokeAsync(context.Solution, "Demo.Program", "Run"));
        }
    }

    [Theory]
    [InlineData(DelegateProxyProfile.Table)]
    [InlineData(DelegateProxyProfile.Mixed)]
    public async Task TableAndMixed_BuildOneHelperPerProjectInAMultiProjectSolution(DelegateProxyProfile profile)
    {
        const string librarySource = """
            namespace Support;

            public static class MessageFactory
            {
                public static string BuildMessage(string name)
                {
                    return string.Concat(Prefix(), name);
                }

                internal static string Prefix()
                {
                    return "Hello, ";
                }
            }
            """;

        const string appSource = """
            using Support;

            namespace Consumer;

            public static class Runner
            {
                public static string Execute(string user)
                {
                    return MessageFactory.BuildMessage(Trim(user));
                }

                internal static string Trim(string value)
                {
                    return value.Trim();
                }
            }
            """;

        RNG.Seed(31);
        var solution = TestWorkspaceBuilder.CreateSolution(
            new TestWorkspaceBuilder.TestProjectSpec("Support", new[] { librarySource }),
            new TestWorkspaceBuilder.TestProjectSpec("Consumer", new[] { appSource }, new[] { "Support" }));

        var pass = new DelegateProxyPass { ProxyProbability = 100, Profile = profile };
        var result = await pass.RunPassAsync(solution);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(result));
        Assert.Equal(5, pass.ProxiedCount);
        Assert.True(pass.TableRoutedCount > 0);
        Assert.All(result.Projects, project => Assert.Equal(2, project.Documents.Count()));
    }

    [Theory]
    [InlineData("direct", true, DelegateProxyProfile.Direct)]
    [InlineData("table", true, DelegateProxyProfile.Table)]
    [InlineData("MIXED", true, DelegateProxyProfile.Mixed)]
    [InlineData(" Table ", true, DelegateProxyProfile.Table)]
    [InlineData("tables", false, DelegateProxyProfile.Direct)]
    [InlineData("1", false, DelegateProxyProfile.Direct)]
    [InlineData("", false, DelegateProxyProfile.Direct)]
    public void ProfileOption_AcceptsOnlyTheThreeProfileNames(
        string text,
        bool expectedValid,
        DelegateProxyProfile expectedProfile)
    {
        var valid = Program.TryParseDelegateProxyProfile(text, out var profile);

        Assert.Equal(expectedValid, valid);
        if (expectedValid)
            Assert.Equal(expectedProfile, profile);
    }

    // A computed call table is a static array field whose element type is a delegate
    // declared next to it. Names are irrelevant, so this still holds after renaming.
    private static async Task<int> CountTableFieldsAsync(Solution solution)
    {
        int count = 0;

        foreach (var document in solution.Projects.Single().Documents)
        {
            var root = (await document.GetSyntaxRootAsync())!;
            foreach (var type in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
            {
                var delegateNames = type.Members.OfType<DelegateDeclarationSyntax>()
                    .Select(d => d.Identifier.ValueText)
                    .ToHashSet();

                count += type.Members.OfType<FieldDeclarationSyntax>()
                    .Count(field => field.Modifiers.Any(SyntaxKind.StaticKeyword)
                        && field.Declaration.Type is ArrayTypeSyntax array
                        && delegateNames.Contains(array.ElementType.ToString()));
            }
        }

        return count;
    }

    private static async Task<(Solution Solution, DelegateProxyPass Pass)> RunPassAsync(
        string source,
        DelegateProxyProfile profile,
        int seed)
    {
        RNG.Seed(seed);
        var project = TestWorkspaceBuilder.CreateProject(source);
        var pass = new DelegateProxyPass
        {
            ProxyProbability = 100,
            Profile = profile,
        };

        return (await pass.RunPassAsync(project.Solution), pass);
    }

    private static async Task<SyntaxNode> GetHelperRootAsync(Solution solution)
    {
        var helper = solution.Projects.Single().Documents.Single(document => document.Name != "Test1.cs");
        return (await helper.GetSyntaxRootAsync())!;
    }

    // Table call sites have the shape `Helper.Accessor(seed)(arguments)`.
    private static async Task<List<(string Accessor, int Seed)>> GetTableCallSitesAsync(Solution solution)
    {
        var sites = new List<(string, int)>();
        var document = solution.Projects.Single().Documents.Single(d => d.Name == "Test1.cs");
        var root = (await document.GetSyntaxRootAsync())!;

        foreach (var outer in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            if (outer.Expression is not InvocationExpressionSyntax inner
                || inner.Expression is not MemberAccessExpressionSyntax access
                || inner.ArgumentList.Arguments.Count != 1)
            {
                continue;
            }

            // A seed the constant encoder has rewritten is no longer a literal and is
            // reported as -1.
            var argument = inner.ArgumentList.Arguments[0].Expression;
            int seed = argument is LiteralExpressionSyntax literal
                && literal.IsKind(SyntaxKind.NumericLiteralExpression)
                && literal.Token.Value is int value
                    ? value
                    : -1;
            sites.Add((access.Name.Identifier.ValueText, seed));
        }

        return sites;
    }

    private static List<MethodDeclarationSyntax> GetResolverMethods(SyntaxNode helperRoot)
    {
        return helperRoot.DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Where(method => method.ReturnType.ToString() == "int"
                && method.ParameterList.Parameters.Count == 2
                && method.ParameterList.Parameters.All(p => p.Type?.ToString() == "int"))
            .ToList();
    }

    private static string DescribeArithmetic(MethodDeclarationSyntax resolver)
    {
        var parts = resolver.Body!.DescendantTokens()
            .Where(token => token.IsKind(SyntaxKind.NumericLiteralToken)
                || token.Parent is BinaryExpressionSyntax binary && binary.OperatorToken == token)
            .Select(token => token.Text);
        return string.Join(" ", parts);
    }

    private static async Task<string> JoinSolutionAsync(Solution solution)
    {
        var texts = await Task.WhenAll(solution.Projects.Single().Documents
            .Select(async document => document.Name + "\n" + (await document.GetTextAsync()).ToString()));
        return string.Join("\n---\n", texts).Replace("\r\n", "\n");
    }

    private static async Task<string> HashSolutionAsync(Solution solution)
    {
        var joined = await JoinSolutionAsync(solution);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined)));
    }
}
