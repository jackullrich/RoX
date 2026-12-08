namespace RoX.Tests;

internal static class UntrustedMethodImplFixture
{
    internal const string Attribute = """
        namespace System.Runtime.CompilerServices
        {
            public sealed class MethodImplAttribute : global::System.Attribute
            {
                public MethodImplAttribute(MethodImplOptions value) { }
            }
        }
        """;
    internal const string Options = """
        namespace System.Runtime.CompilerServices
        {
            public static class MethodImplOptions
            {
                public const short NoInlining = 0;
            }
        }
        """;
}
