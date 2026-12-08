namespace RoX.Tests;

internal static class UntrustedDefaultHandlerFixture
{
    internal const string Source = """
        using System.Runtime.CompilerServices;
        namespace System.Runtime.CompilerServices
        {
            [InterpolatedStringHandler]
            public ref struct DefaultInterpolatedStringHandler
            {
                private string text;
                public DefaultInterpolatedStringHandler(int literalLength, int formattedCount) { text = ""; }
                public void AppendLiteral(string value) { text += value; }
                public void AppendFormatted<T>(T value, [CallerArgumentExpression("value")] string expression = "") { text += expression; }
                public string ToStringAndClear() { return text; }
            }
        }
        public static class Program
        {
            public static string Run()
            {
                uint n = 1;
                for (int i = 0; i < 2; i++) n += 1;
                return $"{n + 1}";
            }
            public static string Other() { return "default-handler-other"; }
        }
        """;
}
