using System;
using System.IO;
using System.Threading.Tasks;

public static class Samples
{
    public static int IntegerLoop(int n)
    {
        int sum = 0;
        for (int i = 0; i < n; i++) sum += i;
        return sum;
    }
    public static int ByteChecksum(byte[] data)
    {
        int sum = 0;
        for (int i = 0; i < data.Length; i++) sum += data[i];
        return sum;
    }
    public static uint UnsignedMix(uint x)
    {
        uint mixed = x * 16777619u;
        uint shifted = mixed >> 5;
        return shifted ^ x;
    }
    public static int CharacterScore(char value)
    {
        int score = value + 1;
        int doubled = score * 2;
        return doubled;
    }
    public static string ReferenceChain(Node node)
    {
        string name = node?.Next?.Name ?? "missing";
        string prefix = "node:";
        return prefix + name;
    }
    public static string ResourceRead(string text)
    {
        using var reader = new StringReader(text);
        string first = reader.ReadLine();
        return first ?? "empty";
    }
    public static int WithFinally(int n)
    {
        int value = n;
        try { value += 2; } finally { value += 3; }
        return value;
    }
    public static async Task<int> Async(int n)
    {
        int value = await Task.FromResult(n);
        int result = value + 1;
        return result;
    }
    public static T Generic<T>(T value)
    {
        int a = 1;
        int b = a + 1;
        return value;
    }
    public static int ByRef(ref int value)
    {
        value += 1;
        int result = value * 2;
        return result;
    }
    public static int Small() { return 1; }
    // The expression-bodied driver stays outside virtualization.
    public static string Run() => IntegerLoop(32) + ":" + ByteChecksum(new byte[] { 0, 127, 128, 255 })
        + ":" + UnsignedMix(uint.MaxValue) + ":" + CharacterScore('z')
        + ":" + ReferenceChain(null) + ":" + ResourceRead("hello") + ":" + WithFinally(7);
}
public sealed class Node
{
    public Node Next;
    public string Name;
}
