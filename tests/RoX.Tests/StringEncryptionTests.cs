using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.StringEncryption;
using Xunit;

namespace RoX.Tests;

public sealed class StringEncryptionTests
{
    [Theory]
    [InlineData(StringEncryptionProfile.Mixed)]
    [InlineData(StringEncryptionProfile.Pooled)]
    public async Task EncryptAsync_RewritesRuntimeStringsAndPreservesConstantContexts(StringEncryptionProfile profile)
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class DemoCharAttribute : Attribute
            {
                public DemoCharAttribute(char value)
                {
                }
            }

            public static class Sample
            {
                public static string Greeting = "hello";
                public const string ConstField = "const value";
                public static char Marker = 'h';
                public const char ConstMarker = 'c';

                [Obsolete("attribute text")]
                [DemoChar('!')]
                public static string Format(string name = "fallback")
                {
                    const string localConst = "inside";

                    return name switch
                    {
                        "one" => $"hi {name}",
                        _ => localConst
                    };
                }

                public static char Pick(char value = '?')
                {
                    const char localChar = 'z';

                    return value switch
                    {
                        'a' => 'b',
                        _ => localChar
                    };
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(project.Solution,
            new StringEncryptionOptions { Profile = profile });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var rewrittenProject = rewrittenSolution.Projects.Single();
        Assert.Equal(2, rewrittenProject.Documents.Count());

        var originalDocument = rewrittenProject.Documents.Single(document => document.Name == "Test1.cs");
        var root = (CompilationUnitSyntax)(await originalDocument.GetSyntaxRootAsync())!;

        var sampleClass = root.DescendantNodes().OfType<ClassDeclarationSyntax>()
            .Single(declaration => declaration.Identifier.ValueText == "Sample");

        var greetingField = sampleClass.Members.OfType<FieldDeclarationSyntax>()
            .Single(member => member.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "Greeting"));
        Assert.IsType<InvocationExpressionSyntax>(greetingField.Declaration.Variables.Single().Initializer!.Value);

        var constField = sampleClass.Members.OfType<FieldDeclarationSyntax>()
            .Single(member => member.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "ConstField"));
        Assert.Contains(constField.Modifiers, modifier => modifier.RawKind == (int)SyntaxKind.ConstKeyword);
        Assert.IsType<LiteralExpressionSyntax>(constField.Declaration.Variables.Single().Initializer!.Value);

        var markerField = sampleClass.Members.OfType<FieldDeclarationSyntax>()
            .Single(member => member.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "Marker"));
        Assert.IsType<ElementAccessExpressionSyntax>(markerField.Declaration.Variables.Single().Initializer!.Value);

        var constMarkerField = sampleClass.Members.OfType<FieldDeclarationSyntax>()
            .Single(member => member.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "ConstMarker"));
        Assert.Contains(constMarkerField.Modifiers, modifier => modifier.RawKind == (int)SyntaxKind.ConstKeyword);
        Assert.IsType<LiteralExpressionSyntax>(constMarkerField.Declaration.Variables.Single().Initializer!.Value);

        var formatMethod = sampleClass.Members.OfType<MethodDeclarationSyntax>()
            .Single(member => member.Identifier.ValueText == "Format");
        var parameter = formatMethod.ParameterList.Parameters.Single();
        Assert.IsType<LiteralExpressionSyntax>(parameter.Default!.Value);

        var localDeclaration = formatMethod.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
            .Single(statement => statement.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "localConst"));
        Assert.Contains(localDeclaration.Modifiers, modifier => modifier.RawKind == (int)SyntaxKind.ConstKeyword);
        Assert.IsType<LiteralExpressionSyntax>(localDeclaration.Declaration.Variables.Single().Initializer!.Value);

        var switchArm = formatMethod.DescendantNodes().OfType<SwitchExpressionArmSyntax>().First();
        Assert.IsType<ConstantPatternSyntax>(switchArm.Pattern);

        var attributeArgument = formatMethod.AttributeLists
            .SelectMany(list => list.Attributes)
            .Single(attribute => attribute.Name.ToString() == "Obsolete")
            .ArgumentList!.Arguments.Single();
        Assert.IsType<LiteralExpressionSyntax>(attributeArgument.Expression);

        var charAttributeArgument = formatMethod.AttributeLists
            .SelectMany(list => list.Attributes)
            .Single(attribute => attribute.Name.ToString() == "DemoChar")
            .ArgumentList!.Arguments.Single();
        Assert.IsType<LiteralExpressionSyntax>(charAttributeArgument.Expression);

        var pickMethod = sampleClass.Members.OfType<MethodDeclarationSyntax>()
            .Single(member => member.Identifier.ValueText == "Pick");
        var charParameter = pickMethod.ParameterList.Parameters.Single();
        Assert.IsType<LiteralExpressionSyntax>(charParameter.Default!.Value);

        var charLocalDeclaration = pickMethod.DescendantNodes().OfType<LocalDeclarationStatementSyntax>()
            .Single(statement => statement.Declaration.Variables.Any(variable => variable.Identifier.ValueText == "localChar"));
        Assert.Contains(charLocalDeclaration.Modifiers, modifier => modifier.RawKind == (int)SyntaxKind.ConstKeyword);
        Assert.IsType<LiteralExpressionSyntax>(charLocalDeclaration.Declaration.Variables.Single().Initializer!.Value);

        var charSwitchArm = pickMethod.DescendantNodes().OfType<SwitchExpressionArmSyntax>().First();
        Assert.IsType<ConstantPatternSyntax>(charSwitchArm.Pattern);

        var decryptorDocument = rewrittenProject.Documents.Single(document => document.Name != "Test1.cs");
        var decryptorText = await decryptorDocument.GetTextAsync();
        if (profile == StringEncryptionProfile.Mixed)
            Assert.Contains("Encoding.Unicode.GetString", decryptorText.ToString());
        else
            Assert.Contains("byte[] _pool", decryptorText.ToString());
    }

    [Fact]
    public async Task EncryptAsync_PreservesConstantsReferencedFromCompileTimeContexts()
    {
        const string constantsSource = """
            namespace Demo;

            public static class Constants
            {
                public const string Kind = "kind";
                public const char Marker = 'm';
            }
            """;

        const string consumerSource = """
            using System;

            namespace Demo;

            public sealed class KindAttribute : Attribute
            {
                public KindAttribute(string value) { }
            }

            [Kind(Constants.Kind)]
            public static class Consumer
            {
                public static int Match(string value = Constants.Kind)
                {
                    return value switch
                    {
                        Constants.Kind => Constants.Marker,
                        _ => 0,
                    };
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(constantsSource, consumerSource);
        var rewritten = await new StringEncryptor().EncryptAsync(project.Solution);

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewritten);
        Assert.Empty(errors);

        var constantsText = (await rewritten.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();

        Assert.Contains("const string Kind = \"kind\"", constantsText);
        Assert.Contains("const char Marker = 'm'", constantsText);
    }

    [Fact]
    public async Task EncryptAsync_DoesNotProxyNonStringComparisons()
    {
        // bool.Equals("x") binds to object.Equals; rewriting it to the compare helper
        // (whose parameter is typed string) forwarded the bool and failed (CS1503).
        // The genuine string comparison must still be rewritten and compile.
        const string source = """
            namespace Demo;

            public sealed class Item
            {
                public bool Flag;
            }

            public static class Sample
            {
                public static bool Check(Item item, string name)
                {
                    bool a = item.Flag.Equals("active");
                    bool b = name == "admin";
                    return a || b;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            project.Solution,
            new StringEncryptionOptions { CompareProbability = 100 });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task EncryptAsync_RewritesLiteralInsideInterpolationHole()
    {
        // The replacement helper call is global::-qualified; inside an interpolation
        // hole the first ':' starts a format specifier, so the unparenthesized
        // `{global::Helper.X()}` previously parsed `global` as the expression (CS0103).
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static string Make()
                {
                    return $"{"hello"}";
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            project.Solution,
            new StringEncryptionOptions());

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task EncryptAsync_MixedProfile_EmitsDiverseStateSinkAndCompareShapes()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Logger
            {
                public void Info(string value)
                {
                    Console.WriteLine(value);
                }
            }

            public static class Sample
            {
                public static string Build(string name, Logger logger)
                {
                    var pair = "alpha" + "bravo";
                    Console.WriteLine("sink-static");
                    logger.Info("sink-instance");

                    if ("admin" == name)
                    {
                        return pair + "match";
                    }

                    if (name != "guest")
                    {
                        return name.Equals("root") ? $"hello {name}" : "fallback";
                    }

                    return "tail";
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            project.Solution,
            new StringEncryptionOptions
            {
                StateProbability = 100,
                SinkProbability = 100,
                CompareProbability = 100,
            });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var rewrittenProject = rewrittenSolution.Projects.Single();
        var originalText = (await rewrittenProject.Documents
            .Single(document => document.Name == "Test1.cs")
            .GetTextAsync()).ToString();
        var helperText = (await rewrittenProject.Documents
            .Single(document => document.Name != "Test1.cs")
            .GetTextAsync()).ToString();

        Assert.Contains("ref __rox_sa", originalText);
        Assert.Contains("ref __rox_sc", originalText);
        Assert.Contains("Console.WriteLine", helperText);
        Assert.Contains(".Info(", helperText);
        Assert.Contains("StringComparison.Ordinal", helperText);
        Assert.Contains("delegate", helperText);
        Assert.Contains("MethodImplOptions.NoInlining", helperText);
        Assert.Contains("struct Ctx", helperText);
        Assert.Contains("Convert.FromBase64String", helperText);
        Assert.Contains("_up(_pack", helperText);
        Assert.Contains("_sp(_even", helperText);
        Assert.Contains("private static readonly string[] _p", helperText);
        Assert.Contains("private static string _open(int i", helperText);
        Assert.Contains("private static string _ret(int i", helperText);
        Assert.DoesNotContain("internal static string _s", helperText);
        Assert.DoesNotContain("\"alpha\"", originalText + helperText);
        Assert.DoesNotContain("\"admin\"", originalText + helperText);
        Assert.DoesNotContain("\"sink-static\"", originalText + helperText);
    }

    [Fact]
    public async Task EncryptAsync_MixedProfile_PreservesConditionalDirectivesAroundStatements()
    {
        const string source = """
            #define HTTP
            using System;

            namespace Demo;

            public static class Sample
            {
                public static string Build(bool enabled)
                {
            #if HTTP
                    if (enabled)
                        return "http";
            #endif
                    throw new ArgumentException("unsupported");
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            project.Solution,
            new StringEncryptionOptions
            {
                StateProbability = 100,
                SinkProbability = 100,
                CompareProbability = 100,
            });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));
    }

    [Theory]
    [InlineData(StringEncryptionProfile.Mixed)]
    [InlineData(StringEncryptionProfile.Legacy)]
    [InlineData(StringEncryptionProfile.Pooled)]
    public async Task EncryptAsync_PreservesPatternAndEnumConstants(StringEncryptionProfile profile)
    {
        // Relational, property, list, and combinator patterns and enum member values
        // all need compile-time constants (CS9135 / CS0133), so the char and string
        // literals inside them have to stay as written.
        const string source = """
            namespace Demo;

            public enum Marker : ushort
            {
                Plus = '+',
                Minus = '-',
            }

            public static class Sample
            {
                public static bool IsSlug(char c)
                {
                    return c is >= 'a' and <= 'z' or >= '0' and <= '9';
                }

                public static bool IsOutside(string name)
                {
                    return name.Length == 0 || name[0] is < 'a' or > 'z';
                }

                public static bool IsKeyword(string text)
                {
                    return text is "if" or "else" or not { Length: > 2 };
                }

                public static bool IsQuoted(char[] items)
                {
                    return items is ['"', .., '"'];
                }

                public static string Classify(char c)
                {
                    return c switch
                    {
                        >= 'A' and <= 'Z' => "upper",
                        '_' or '-' => "separator",
                        _ => "other",
                    };
                }

                public static string Run()
                {
                    return string.Join(
                        "|",
                        IsSlug('q'), IsSlug('Q'), IsOutside("zeta"), IsOutside("Zeta"),
                        IsKeyword("else"), IsKeyword("while"), IsQuoted("\"x\"".ToCharArray()),
                        Classify('K'), Classify('-'), Classify('k'), (char)Marker.Plus);
                }
            }
            """;

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(original));
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            original,
            new StringEncryptionOptions { Profile = profile });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));

        var originalRoot = (await original.Projects.Single().Documents.Single().GetSyntaxRootAsync())!;
        var root = (await rewrittenSolution.Projects.Single()
            .Documents.Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync())!;

        static string[] ConstantContexts(Microsoft.CodeAnalysis.SyntaxNode node) => node.DescendantNodes()
            .Where(candidate => candidate is PatternSyntax or EnumMemberDeclarationSyntax)
            .Select(candidate => candidate.ToString())
            .ToArray();

        Assert.Equal(ConstantContexts(originalRoot), ConstantContexts(root));

        // Literals outside those contexts are still encrypted.
        var text = root.ToFullString();
        Assert.DoesNotContain("\"upper\"", text);
        Assert.DoesNotContain("\"separator\"", text);

        Assert.Equal(
            "True|False|False|True|True|False|True|upper|separator|other|+",
            await TestWorkspaceBuilder.CompileAndInvokeAsync(rewrittenSolution, "Demo.Sample", "Run"));
    }

    [Theory]
    [InlineData(0, 0, StringEncryptionProfile.Mixed)]
    [InlineData(35, 60, StringEncryptionProfile.Mixed)]
    [InlineData(100, 100, StringEncryptionProfile.Mixed)]
    [InlineData(0, 0, StringEncryptionProfile.Pooled)]
    [InlineData(35, 60, StringEncryptionProfile.Pooled)]
    [InlineData(100, 100, StringEncryptionProfile.Pooled)]
    public async Task EncryptAsync_MixedProfile_SurvivesConditionalAndRepeatedEvaluation(
        int sinkProbability,
        int compareProbability,
        StringEncryptionProfile profile)
    {
        // State-bound wrappers chain a rolling key through every call in a statement,
        // so a wrapper that is skipped or repeated would corrupt every later string in
        // that statement. Each statement mixes such a construct with a plain literal.
        const string source = """
            using System;
            using System.Linq;

            namespace Demo;

            public static class Sample
            {
                private static string Pick(bool flag)
                {
                    return (flag ? "left" : "right") + "-tail";
                }

                private static string ShortCircuit(string text)
                {
                    return (text.StartsWith("ne") && text.EndsWith("le") || text == "exact") + "-tail";
                }

                private static string Coalesce(string? text)
                {
                    return (text ?? "fallback") + "-tail";
                }

                private static string CoalesceAssign(string? text)
                {
                    return (text ??= "assigned") + "-tail";
                }

                private static string ConditionalAccess(string? text)
                {
                    return text?.Replace("needle", "thread") + "-tail";
                }

                private static string SwitchExpression(int value)
                {
                    return value switch { 1 => "one", 2 => "two", _ => "many" } + "-tail";
                }

                private static string Query(string[] items)
                {
                    return string.Join(",", from item in items where item != "skip" select item + "!") + "-tail";
                }

                private static string Jump()
                {
                    var text = "start";
                again:
                    text += "+step";
                    if (text.Length < 20)
                    {
                        goto again;
                    }

                    return text + "-tail";
                }

                public static string Run()
                {
                    return string.Join(
                        "|",
                        Pick(true), Pick(false),
                        ShortCircuit("needle"), ShortCircuit("exact"), ShortCircuit("other"),
                        Coalesce(null), Coalesce("given"),
                        CoalesceAssign(null), CoalesceAssign("given"),
                        ConditionalAccess(null), ConditionalAccess("a needle"),
                        SwitchExpression(1), SwitchExpression(2), SwitchExpression(3),
                        Query(new[] { "a", "skip", "b" }),
                        Jump());
                }
            }
            """;

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        var expected = await TestWorkspaceBuilder.CompileAndInvokeAsync(original, "Demo.Sample", "Run");
        Assert.Equal(
            "left-tail|right-tail|True-tail|True-tail|False-tail|fallback-tail|given-tail|"
            + "assigned-tail|given-tail|-tail|a thread-tail|one-tail|two-tail|many-tail|"
            + "a!,b!-tail|start+step+step+step-tail",
            expected);

        var options = new StringEncryptionOptions
        {
            Profile = profile,
            StateProbability = 100,
            SinkProbability = sinkProbability,
            CompareProbability = compareProbability,
        };

        // Wrapper shapes are drawn at random; repeat so every mutation shape is hit.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var rewrittenSolution = await new StringEncryptor().EncryptAsync(original, options);
            Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));
            Assert.Equal(
                expected,
                await TestWorkspaceBuilder.CompileAndInvokeAsync(rewrittenSolution, "Demo.Sample", "Run"));
        }
    }

    [Theory]
    [InlineData(StringEncryptionProfile.Mixed)]
    [InlineData(StringEncryptionProfile.Legacy)]
    [InlineData(StringEncryptionProfile.Pooled)]
    public async Task EncryptAsync_PreservesInterpolatedStringText(StringEncryptionProfile profile)
    {
        // Interpolated strings become string.Format calls, so literal braces have to
        // be escaped exactly once whatever the string form, and alignment and format
        // clauses have to carry over unchanged.
        var source = """
            namespace Demo;

            public static class Sample
            {
                public static string Run()
                {
                    const int Width = 6;
                    var value = 42;
                    var name = "id";
                    return string.Join(
                        "|",
                        $"new byte[] {{ {value} }};",
                        $@"C:\dir\{name} {{""quoted""}}",
                        $"tab\t{name}\u0041 {{}}",
                        $"[{value,-6}|{value,Width:X4}|{value:D5}]",
                        $QQQraw "{value}" endQQQ,
                        $$QQQ{ "{{name}}": {{value}} }QQQ,
                        $$QQQ
                            {
                              "{{name}}": {{value}}
                            }
                            QQQ);
                }
            }
            """.Replace("QQQ", "\"\"\"");

        var original = TestWorkspaceBuilder.CreateProject(source).Solution;
        var expected = ((string)(await TestWorkspaceBuilder.CompileAndInvokeAsync(
            original, "Demo.Sample", "Run"))!).Replace("\r\n", "\n");
        Assert.Equal(
            "new byte[] { 42 };|C:\\dir\\id {\"quoted\"}|tab\tidA {}|[42    |  002A|00042]|"
            + "raw \"42\" end|{ \"id\": 42 }|{\n  \"id\": 42\n}",
            expected);

        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            original,
            new StringEncryptionOptions { Profile = profile });

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution));
        Assert.Equal(
            expected,
            ((string)(await TestWorkspaceBuilder.CompileAndInvokeAsync(
                rewrittenSolution, "Demo.Sample", "Run"))!).Replace("\r\n", "\n"));
    }

    [Fact]
    public async Task EncryptAsync_LegacyProfile_UsesLegacyBase64Decryptor()
    {
        const string source = """
            namespace Demo;

            public static class Sample
            {
                public static string Build()
                {
                    return "legacy";
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            project.Solution,
            new StringEncryptionOptions { Profile = StringEncryptionProfile.Legacy });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var helperText = (await rewrittenSolution.Projects.Single().Documents
            .Single(document => document.Name != "Test1.cs")
            .GetTextAsync()).ToString();

        Assert.Contains("FromBase64String", helperText);
        Assert.DoesNotContain("struct Ctx", helperText);
    }

    [Fact]
    public async Task EncryptAsync_SinkProxy_SkipsRiskyInvocationForms()
    {
        const string source = """
            namespace Demo;

            public static class Extensions
            {
                public static string Ext(this string value, string suffix)
                {
                    return value + suffix;
                }
            }

            public sealed class Sample
            {
                public static string Named(string value)
                {
                    return value;
                }

                public static string Generic<T>(string value)
                {
                    return value;
                }

                public static string RefArg(ref string value)
                {
                    return value;
                }

                public static string ParamsArg(params string[] values)
                {
                    return string.Join(",", values);
                }

                public string Instance(string value)
                {
                    return value;
                }

                public string Run(Sample other)
                {
                    var r = "seed";
                    var a = Named(value: "named");
                    var b = Generic<int>("generic");
                    var c = RefArg(ref r);
                    var d = ParamsArg("params");
                    var e = "ext".Ext("suffix");
                    var f = other?.Instance("conditional") ?? "";
                    return a + b + c + d + e + f;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var rewrittenSolution = await new StringEncryptor().EncryptAsync(
            project.Solution,
            new StringEncryptionOptions
            {
                StateProbability = 100,
                SinkProbability = 100,
                CompareProbability = 100,
            });

        var errors = await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(rewrittenSolution);
        Assert.Empty(errors);

        var helperText = (await rewrittenSolution.Projects.Single().Documents
            .Single(document => document.Name != "Test1.cs")
            .GetTextAsync()).ToString();

        Assert.DoesNotContain(".Named(", helperText);
        Assert.DoesNotContain(".Generic(", helperText);
        Assert.DoesNotContain(".RefArg(", helperText);
        Assert.DoesNotContain(".ParamsArg(", helperText);
        Assert.DoesNotContain(".Ext(", helperText);
        Assert.DoesNotContain(".Instance(", helperText);
    }
}
