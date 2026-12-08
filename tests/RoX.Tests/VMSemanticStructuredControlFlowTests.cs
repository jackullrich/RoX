using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoX.VMObfuscation;
using Xunit;

namespace RoX.Tests;

public sealed class VMSemanticStructuredControlFlowTests
{
    [Fact]
    public async Task VirtualizeAsync_PreservesOrdinaryFinallyOnFallthroughReturnAndThrow()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));
                private static int _trace;

                private static int Fallthrough()
                {
                    int value = 1;
                    try
                    {
                        value += _node?.Next?.Value ?? 0;
                    }
                    finally
                    {
                        value *= 3;
                        _trace = _trace * 10 + 1;
                    }

                    return value;
                }

                private static int ReturnFromTry()
                {
                    _trace = _trace * 10 + 2;
                    int value = _node?.Next?.Value ?? 0;
                    try
                    {
                        return value + 5;
                    }
                    finally
                    {
                        value = 99;
                        _trace = _trace * 10 + 3;
                    }
                }

                private static int ThrowFromTry()
                {
                    int value = _node?.Next?.Value ?? 0;
                    _trace = _trace * 10 + 4;
                    try
                    {
                        throw new InvalidOperationException(value.ToString());
                    }
                    finally
                    {
                        _trace = _trace * 10 + 5;
                    }
                }

                public static int Run()
                {
                    _trace = 0;
                    int fallthrough = Fallthrough();
                    int returned = ReturnFromTry();
                    int caught = 0;
                    try
                    {
                        ThrowFromTry();
                    }
                    catch (InvalidOperationException exception)
                    {
                        caught = exception.Message == "2" ? 1 : 9;
                    }

                    return fallthrough * 1_000_000
                        + returned * 100_000
                        + caught * 10_000
                        + _trace;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(9_722_345, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        foreach (var methodName in new[] { "Fallthrough", "ReturnFromTry", "ThrowFromTry" })
        {
            var method = await GetMethodAsync(virtualized, methodName);
            AssertVirtualized(method);
            Assert.Empty(method.DescendantNodes().OfType<TryStatementSyntax>());
        }
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesNestedFinallyAndAbruptLoopExits()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));
                private static int _trace;

                private static int NestedFinalies()
                {
                    int seed = _node?.Next?.Value ?? 0;
                    _trace = seed - 2;
                    try
                    {
                        _trace = _trace * 10 + 1;
                        try
                        {
                            _trace = _trace * 10 + 2;
                        }
                        finally
                        {
                            _trace = _trace * 10 + 3;
                        }
                    }
                    finally
                    {
                        _trace = _trace * 10 + 4;
                    }

                    return _trace;
                }

                private static int BreakAndContinueAcrossFinally()
                {
                    int total = _node?.Next?.Value ?? 0;
                    _trace = 0;
                    for (int index = 0; index < 4; index++)
                    {
                        try
                        {
                            if (index == 1)
                                continue;
                            if (index == 3)
                                break;
                            total += index;
                        }
                        finally
                        {
                            _trace = _trace * 10 + index + 1;
                        }
                    }

                    return total * 10_000 + _trace;
                }

                private static void ThrowFromInnerFinally()
                {
                    int seed = _node?.Next?.Value ?? 0;
                    _trace = seed - 2;
                    try
                    {
                        try
                        {
                            _trace = _trace * 10 + 1;
                            throw new InvalidOperationException("original");
                        }
                        finally
                        {
                            _trace = _trace * 10 + 2;
                            throw new ApplicationException("replacement");
                        }
                    }
                    finally
                    {
                        _trace = _trace * 10 + 3;
                    }
                }

                public static int Run()
                {
                    int nested = NestedFinalies();
                    int crossings = BreakAndContinueAcrossFinally();
                    int exceptionKind = 0;
                    try
                    {
                        ThrowFromInnerFinally();
                    }
                    catch (ApplicationException exception)
                    {
                        exceptionKind = exception.Message == "replacement" ? 1 : 9;
                    }
                    catch (InvalidOperationException)
                    {
                        exceptionKind = 8;
                    }

                    int replacement = exceptionKind * 1_000 + _trace;
                    return nested * 1_000_000 + crossings * 10_000 + replacement;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        // 1234 proves each nested finally ran once. 41234 proves continue and break
        // both ran the loop finally. 1123 proves the inner-finally exception replaced
        // the original and neither inner nor outer cleanup executed twice.
        Assert.Equal(1_646_341_123, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        foreach (var methodName in new[]
                 {
                     "NestedFinalies",
                     "BreakAndContinueAcrossFinally",
                     "ThrowFromInnerFinally",
                 })
        {
            var method = await GetMethodAsync(virtualized, methodName);
            AssertVirtualized(method);
            Assert.Empty(method.DescendantNodes().OfType<TryStatementSyntax>());
        }
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesTypedCatchFinallyOrdering()
    {
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                private static int _trace;

                private static int Execute(bool throwFromCatch)
                {
                    _trace = 0;
                    int result = 7;
                    try
                    {
                        _trace = 1;
                        throw new InvalidOperationException("try");
                    }
                    catch (InvalidOperationException)
                    {
                        _trace = _trace * 10 + 2;
                        if (throwFromCatch)
                        {
                            _trace = _trace * 10 + 3;
                            throw new ApplicationException("catch");
                        }
                        return result;
                    }
                    finally
                    {
                        _trace = _trace * 10 + 4;
                    }
                }

                public static int Run()
                {
                    int returned = Execute(false);
                    int returnTrace = _trace;
                    int exceptionKind = 0;
                    try
                    {
                        Execute(true);
                    }
                    catch (ApplicationException exception)
                    {
                        exceptionKind = exception.Message == "catch" ? 1 : 9;
                    }
                    catch (InvalidOperationException)
                    {
                        exceptionKind = 8;
                    }

                    return returned * 1_000_000
                        + returnTrace * 1_000
                        + exceptionKind * 100
                        + _trace;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(7_125_334, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var execute = await GetMethodAsync(virtualized, "Execute");
        AssertVirtualized(execute);
        Assert.Empty(execute.DescendantNodes().OfType<TryStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_FinallyExceptionBypassesSiblingCatchAndRunsOnce()
    {
        const string source = """
            using System;

            namespace Demo;

            public static class Sample
            {
                private static int _siblingCatchCount;
                private static int _finallyCount;

                private static int Execute()
                {
                    int value = 7;
                    _siblingCatchCount += 0;
                    try
                    {
                        return value;
                    }
                    catch (ApplicationException)
                    {
                        _siblingCatchCount++;
                        return 99;
                    }
                    finally
                    {
                        _finallyCount++;
                        throw new ApplicationException("finally");
                    }
                }

                public static int Run()
                {
                    _siblingCatchCount = 0;
                    _finallyCount = 0;
                    int outerExceptionKind = 0;
                    try
                    {
                        Execute();
                    }
                    catch (ApplicationException exception)
                    {
                        outerExceptionKind = exception.Message == "finally" ? 1 : 9;
                    }

                    return outerExceptionKind * 100
                        + _siblingCatchCount * 10
                        + _finallyCount;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        // The outer caller sees the finally exception, the sibling catch remains
        // untouched, and the trailing digit proves the finally ran exactly once.
        Assert.Equal(101, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var execute = await GetMethodAsync(virtualized, "Execute");
        AssertVirtualized(execute);
        Assert.Empty(execute.DescendantNodes().OfType<TryStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesArrayForeachControlFlow()
    {
        const string source = """
            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));
                private static readonly int[] _values = { 1, 2, 3, 4 };

                public static int Run()
                {
                    int total = _node?.Next?.Value ?? 0;
                    foreach (int value in _values)
                    {
                        if (value == 3)
                            continue;
                        total += value;
                    }

                    return total;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(9, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var run = await GetMethodAsync(virtualized, "Run");
        AssertVirtualized(run);
        Assert.Empty(run.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesListForeachBreakAndReturn()
    {
        const string source = """
            using System.Collections.Generic;

            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));
                private static readonly List<int> _values =
                    new List<int> { 1, 2, 3, 4, 5 };

                public static int Run()
                {
                    int seed = _node?.Next?.Value ?? 0;
                    int breakTotal = 0;
                    foreach (int value in _values)
                    {
                        if (value == 3)
                            break;
                        breakTotal += value;
                    }

                    foreach (int value in _values)
                    {
                        if (value == 4)
                            return seed * 1_000 + breakTotal * 100 + value;
                    }

                    return -1;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(2_304, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var run = await GetMethodAsync(virtualized, "Run");
        AssertVirtualized(run);
        Assert.Empty(run.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_DisposesReferenceEnumeratorWhenReturningFromForeach()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public sealed class TrackingEnumerable
            {
                public TrackingEnumerator GetEnumerator() => new TrackingEnumerator();
            }

            public sealed class TrackingEnumerator : IDisposable
            {
                private int _current;

                public int Current => _current;

                public bool MoveNext()
                {
                    _current++;
                    return _current <= 4;
                }

                public void Dispose()
                {
                    Sample.RecordDispose();
                }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));
                private static readonly TrackingEnumerable _values =
                    new TrackingEnumerable();

                public static int Disposals { get; private set; }

                public static void RecordDispose()
                {
                    Disposals++;
                }

                private static int Iterate()
                {
                    int seed = _node?.Next?.Value ?? 0;
                    int sum = 0;
                    foreach (int value in _values)
                    {
                        sum += value;
                        if (value == 2)
                            return seed * 100 + sum;
                    }

                    return -1;
                }

                public static int Run()
                {
                    Disposals = 0;
                    int value = Iterate();
                    return value * 10 + Disposals;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(2_031, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        AssertVirtualized(iterate);
        Assert.Empty(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_LeavesDivergentPatternStructEnumeratorUnchanged()
    {
        const string source = """
            using System;
            using System.Collections;
            using System.Collections.Generic;

            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public sealed class DivergentEnumerable
            {
                public DivergentEnumerator GetEnumerator() => new DivergentEnumerator();
            }

            public struct DivergentEnumerator : IEnumerator<int>
            {
                private int _patternIndex;
                private int _interfaceIndex;

                public int Current => 10 + _patternIndex;
                int IEnumerator<int>.Current => 100 + _interfaceIndex;
                object IEnumerator.Current => 200 + _interfaceIndex;

                public bool MoveNext()
                {
                    _patternIndex++;
                    return _patternIndex <= 2;
                }

                bool IEnumerator.MoveNext()
                {
                    _interfaceIndex++;
                    return _interfaceIndex <= 3;
                }

                void IEnumerator.Reset()
                {
                    _interfaceIndex = 0;
                }

                public void Dispose()
                {
                }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));
                private static readonly DivergentEnumerable _values =
                    new DivergentEnumerable();

                public static int Run()
                {
                    int seed = _node?.Next?.Value ?? 0;
                    int sum = 0;
                    foreach (int value in _values)
                    {
                        sum += value;
                    }

                    return seed * 100 + sum;
                }
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await InvokeRunAsync(project.Solution);
        var virtualized = await VirtualizeAsync(project);

        Assert.Equal(223, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        Assert.Single(virtualized.Projects.Single().Documents);

        var run = await GetMethodAsync(virtualized, "Run");
        Assert.Single(run.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesInterfaceBackedEquivalentStructEnumerator()
    {
        const string source = """
            using System;
            using System.Collections;
            using System.Collections.Generic;

            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public sealed class EquivalentEnumerable : IEnumerable<int>
            {
                public IEnumerator<int> GetEnumerator() => new EquivalentEnumerator();
                IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            }

            public struct EquivalentEnumerator : IEnumerator<int>
            {
                private int _index;

                public int Current => 20 + _index;
                object IEnumerator.Current => Current;

                public bool MoveNext()
                {
                    _index++;
                    return _index <= 3;
                }

                public void Reset()
                {
                    _index = 0;
                }

                public void Dispose()
                {
                }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));
                private static readonly IEnumerable<int> _values =
                    new EquivalentEnumerable();

                public static int Run()
                {
                    int seed = _node?.Next?.Value ?? 0;
                    int sum = 0;
                    foreach (int value in _values)
                    {
                        if (value == 22)
                            continue;
                        sum += value;
                    }

                    return seed * 100 + sum;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(244, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var run = await GetMethodAsync(virtualized, "Run");
        AssertVirtualized(run);
        Assert.Empty(run.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_DisposesOnceWhenForeachBodyThrows()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Values
            {
                public Enumerator GetEnumerator() => new Enumerator();
            }

            public sealed class Enumerator : IDisposable
            {
                private int _value;
                public int Current => _value;
                public bool MoveNext() => ++_value <= 3;
                public void Dispose() => Sample.Disposals++;
            }

            public static class Sample
            {
                private static readonly Values _values = new Values();
                public static int Disposals;

                private static int Iterate()
                {
                    int trigger = 2;
                    foreach (int value in _values)
                        if (value == trigger)
                            throw new InvalidOperationException("body");
                    return -1;
                }

                public static int Run()
                {
                    Disposals = 0;
                    int kind = 0;
                    try
                    {
                        Iterate();
                    }
                    catch (InvalidOperationException exception)
                    {
                        kind = exception.Message == "body" ? 1 : 9;
                    }
                    return kind * 1_000 + Disposals;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(1_001, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        AssertVirtualized(iterate);
        Assert.Empty(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_DisposeExceptionReplacesBodyExceptionOnce()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Values
            {
                public Enumerator GetEnumerator() => new Enumerator();
            }

            public sealed class Enumerator : IDisposable
            {
                private int _value;
                public int Current => _value;
                public bool MoveNext() => ++_value <= 3;
                public void Dispose()
                {
                    Sample.Disposals++;
                    throw new ApplicationException("dispose");
                }
            }

            public static class Sample
            {
                private static readonly Values _values = new Values();
                public static int Disposals;

                private static int Iterate()
                {
                    int trigger = 2;
                    foreach (int value in _values)
                        if (value == trigger)
                            throw new InvalidOperationException("body");
                    return -1;
                }

                public static int Run()
                {
                    Disposals = 0;
                    int kind = 0;
                    try
                    {
                        Iterate();
                    }
                    catch (ApplicationException exception)
                    {
                        kind = exception.Message == "dispose" ? 1 : 9;
                    }
                    catch (InvalidOperationException)
                    {
                        kind = 8;
                    }
                    return kind * 1_000 + Disposals;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(1_001, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        AssertVirtualized(iterate);
        Assert.Empty(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_ContinueDefersDisposeUntilForeachExhaustion()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Values
            {
                public Enumerator GetEnumerator() => new Enumerator();
            }

            public sealed class Enumerator : IDisposable
            {
                private int _value;
                public int Current => _value;
                public bool MoveNext() => ++_value <= 3;
                public void Dispose() => Sample.Disposals++;
            }

            public static class Sample
            {
                private static readonly Values _values = new Values();
                public static int Disposals;

                private static int Iterate()
                {
                    int total = 0;
                    int observedEarlyDispose = 0;
                    foreach (int value in _values)
                    {
                        if (Disposals != 0)
                            observedEarlyDispose = 9;
                        if ((value & 1) != 0)
                            continue;
                        total += value;
                    }
                    return observedEarlyDispose * 100 + total * 10 + Disposals;
                }

                public static int Run()
                {
                    Disposals = 0;
                    int result = Iterate();
                    return result;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(21, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        AssertVirtualized(iterate);
        Assert.Empty(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesDirectPatternStructEnumeratorMappings()
    {
        const string source = """
            using System;
            using System.Collections;
            using System.Collections.Generic;

            namespace Demo;

            public sealed class Values
            {
                public Enumerator GetEnumerator() => new Enumerator();
            }

            public struct Enumerator : IEnumerator<int>
            {
                private int _index;
                public int Current => 20 + _index;
                object IEnumerator.Current => Current;
                public bool MoveNext() => ++_index <= 3;
                public void Reset() => _index = 0;
                public void Dispose() => Sample.Disposals++;
            }

            public static class Sample
            {
                private static readonly Values _values = new Values();
                public static int Disposals;

                private static int Iterate()
                {
                    int sum = 0;
                    foreach (int value in _values)
                    {
                        if (value == 22)
                            continue;
                        sum += value;
                    }
                    return sum;
                }

                public static int Run()
                {
                    Disposals = 0;
                    int result = Iterate();
                    return result * 10 + Disposals;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(441, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        AssertVirtualized(iterate);
        Assert.Empty(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_PreservesReducedExtensionGetEnumerator()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Values
            {
            }

            public static class ValuesExtensions
            {
                public static Enumerator GetEnumerator(this Values values) => new Enumerator();
            }

            public sealed class Enumerator : IDisposable
            {
                private int _index;
                public int Current => 30 + _index;
                public bool MoveNext() => ++_index <= 3;
                public void Dispose() => Sample.Disposals++;
            }

            public static class Sample
            {
                private static readonly Values _values = new Values();
                public static int Disposals;

                private static int Iterate()
                {
                    int sum = 0;
                    foreach (int value in _values)
                    {
                        if (value == 32)
                            continue;
                        sum += value;
                    }
                    return sum;
                }

                public static int Run()
                {
                    Disposals = 0;
                    int result = Iterate();
                    return result * 10 + Disposals;
                }
            }
            """;

        var (original, virtualized) = await VirtualizeRunAsync(source);

        Assert.Equal(641, original);
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        AssertVirtualized(iterate);
        Assert.Empty(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_LeavesInaccessibleForeachElementTypeUnchanged()
    {
        const string source = """
            using System.Collections.Generic;

            namespace Demo;

            public static class Sample
            {
                private sealed class Item
                {
                    public Item(int value) => Value = value;
                    public int Value { get; }
                }

                private static readonly List<Item> _values =
                    new List<Item> { new Item(1), new Item(2), new Item(3) };

                private static int Iterate()
                {
                    int total = 0;
                    foreach (Item item in _values)
                        total += item.Value;
                    return total;
                }

                public static int Run() => Iterate();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await InvokeRunAsync(project.Solution);
        var virtualized = await VirtualizeAsync(project);

        Assert.Equal(6, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        Assert.Single(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_LeavesRefLikeForeachElementUnchanged()
    {
        const string source = """
            using System;

            namespace Demo;

            public sealed class Values
            {
                public Enumerator GetEnumerator() => new Enumerator();
            }

            public sealed class Enumerator
            {
                private int _index;
                public Span<int> Current => new Span<int>(new[] { _index });

                public bool MoveNext()
                {
                    _index++;
                    return _index <= 2;
                }
            }

            public static class Sample
            {
                private static readonly Values _values = new Values();

                private static int Iterate()
                {
                    int total = 0;
                    foreach (Span<int> item in _values)
                        total += item[0];
                    return total;
                }

                public static int Run() => Iterate();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await InvokeRunAsync(project.Solution);
        var virtualized = await VirtualizeAsync(project);

        Assert.Equal(3, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        var iterate = await GetMethodAsync(virtualized, "Iterate");
        Assert.Single(iterate.DescendantNodes().OfType<ForEachStatementSyntax>());
    }

    [Fact]
    public async Task VirtualizeAsync_LeavesIteratorMethodUnchanged()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;

            namespace Demo;

            public sealed class Node
            {
                public Node(int value, Node next)
                {
                    Value = value;
                    Next = next;
                }

                public int Value { get; }
                public Node Next { get; }
            }

            public static class Sample
            {
                private static readonly Node _node =
                    new Node(1, new Node(2, null));

                public static IEnumerable<int> Values()
                {
                    int offset = _node?.Next?.Value ?? 0;
                    yield return offset + 1;
                    yield return offset + 2;
                }

                public static int Run() => Values().Sum();
            }
            """;

        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await InvokeRunAsync(project.Solution);
        var virtualized = await VirtualizeAsync(project);

        Assert.Equal(7, original);
        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(original, await InvokeRunAsync(virtualized));
        Assert.Single(virtualized.Projects.Single().Documents);

        var values = await GetMethodAsync(virtualized, "Values");
        Assert.Equal(2, values.DescendantNodes().OfType<YieldStatementSyntax>().Count());
    }

    private static async Task<(object? Original, Solution Virtualized)> VirtualizeRunAsync(
        string source)
    {
        var project = TestWorkspaceBuilder.CreateProject(source);
        var original = await InvokeRunAsync(project.Solution);
        var virtualized = await VirtualizeAsync(project);

        Assert.Empty(await TestWorkspaceBuilder.GetErrorDiagnosticsAsync(virtualized));
        Assert.Equal(3, virtualized.Projects.Single().Documents.Count());
        return (original, virtualized);
    }

    private static async Task<Solution> VirtualizeAsync(Project project) =>
        await new VMObfuscator
        {
            Probability = 100,
            MinStatements = 3,
        }.VirtualizeAsync(project.Solution);

    private static Task<object?> InvokeRunAsync(Solution solution) =>
        TestWorkspaceBuilder.CompileAndInvokeAsync(solution, "Demo.Sample", "Run");

    private static void AssertVirtualized(MethodDeclarationSyntax method)
    {
        Assert.NotNull(method.Body);
        Assert.Single(method.Body!.Statements);
    }

    private static async Task<MethodDeclarationSyntax> GetMethodAsync(
        Solution solution,
        string methodName)
    {
        var root = await solution.Projects.Single().Documents
            .Single(document => document.Name == "Test1.cs")
            .GetSyntaxRootAsync();

        return root!.DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == methodName);
    }
}
