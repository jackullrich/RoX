# Virtualization

<span class="md-tag tag-off">Off by default</span>

`vm` compiles a method body to bytecode for a small stack machine and leaves a stub that calls the interpreter. The method keeps its name and signature, but its logic is no longer C#.

## Example

Output of `--enable vm --vm-probability 100 --vm-min-statements 1 --seed 1337 --format-output`.

Before:

```csharp
public static int Checksum(int seed)
{
    int total = seed;
    for (int i = 0; i < 4; i++)
    {
        total = total * 31 + i;
    }

    return total;
}
```

After:

```csharp
public static int Checksum(int seed)
{
    return (global::System.Int32)_GIlCOhevRIHw._DfVWFCbQ(_yJestPZpocZC._bc_4, _yJestPZpocZC._key_4, new object[] { seed }, _yJestPZpocZC._str_4, _yJestPZpocZC._ct_4, _yJestPZpocZC._types_4, _yJestPZpocZC._ex_4, 5, 16);
}
```

The loop is now a byte array, stored XORed with a key of the same length. RoX adds two files to the project: the bytecode and the interpreter. Opcode numbers are assigned per run, so the same bytes mean something different under another seed.

## Options

| Option | Default | Description |
|---|---|---|
| `--vm-probability` | 100 | Chance that an eligible method is virtualized |
| `--vm-min-statements` | 3 | Methods with fewer statements are skipped |
| `--vm-report <file>` | | Writes per-method results and rejection reasons as JSON |
| `--vm-instruction-profile` | `plain` | `diverse` gives some instructions alternative encodings in the bytecode |

## Things to Know

- **Virtualized code is slow.** Every value is boxed and every call leaves the interpreter through a delegate. Virtualize the few methods that matter instead of the whole solution:

    ```powershell
    RoX .\MyApp .\MyApp-obf --enable vm --target "vm=M:MyApp.Crypto.Derive(System.Byte[])"
    ```

- **Not every method can be virtualized.** A method that uses something the VM does not support is left as written. See [Limitations](#limitations).
- **Check the report.** `--vm-report <file>` lists, for every method, whether it was virtualized and why not. A successful run does not mean that the methods you care about were virtualized.

See [Targeting](../usage_guide.md#targeting) for the `--target` syntax.

## Limitations

`vm` works on ordinary methods with a block body. It leaves a method as written when the method, or anything in its body, is on the lists below. One unsupported line is enough to skip the whole method.

**NOTE:** The lists cover what RoX is known to refuse, not everything it might. `--vm-report` gives the reason for every method that was skipped.

### Methods

- Constructors, property accessors and operators
- Expression-bodied methods (`int Twice(int x) => x * 2;`)
- `async` methods and iterators (`yield`)
- `unsafe` and `extern` methods
- Generic methods, and every method of a generic type
- Methods with `ref`, `out` or `in` parameters
- Instance methods of a struct
- Methods with a preprocessor directive in the body (`#if`, `#pragma`, `#region`)
- C# 14 extension block members, and methods that call one
- Methods with fewer statements than `--vm-min-statements`

### Types and Values

- `dynamic`
- Spans and other ref structs, pointers and `stackalloc`
- `ref` locals and `ref` returns
- `decimal`
- Arithmetic on nullable value types (`int? b = a + 1`) and `??=` on one. Reading one with `??`, `.HasValue` or `.Value` works
- Enum casts and enum arithmetic (`(int)day`, `a | b`). Comparing enums with `==` and `!=` works
- Tuple literals and deconstruction (`(a, 2)`, `var (x, y) = ...`)
- Anonymous types and `with` expressions
- Writing to a field or property of a struct (`point.X = 1`), and calling a struct member that can change it (`counter.Increment()`)

### Calls

- `ref`, `out` and `in` arguments (`int.TryParse(text, out var n)`)
- Named arguments written out of parameter order
- Calls to `[Conditional]` methods such as `Debug.WriteLine`, and to partial methods without an implementation
- Lambdas, anonymous methods, local functions and method group conversions (`Func<int, int> f = Twice;`)
- LINQ query syntax (`from x in ...`)
- User-defined `true` and `false` operators, and compound assignment through a user-defined operator (`total += price`)

### Statements and Expressions

- `goto` and labels, `lock`, `checked` and `fixed`
- `catch` filters (`catch (Exception e) when (...)`) and a bare `throw;`
- Throw expressions (`x ?? throw ...`)
- `using` on a struct
- Patterns other than `is null`, `is T`, `is T name` and constants: `is not null`, relational and property patterns, and `case` labels with a pattern
- Switch expressions with anything but constant arms and a discard
- `?.` on a nullable value type, and two or more `?.` in a row that end in a value type (`node?.Next?.Value`). A single `?.` and a chain that ends in a reference type work
- Index and nested initializers (`new Dictionary<string, int> { ["k"] = 1 }`, `new Node { Items = { 1 } }`)
- Raw interpolated strings (`$"""..."""`) and interpolated strings converted to `FormattableString`
- `>>>`
