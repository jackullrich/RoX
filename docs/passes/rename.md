# Renaming

<span class="md-tag tag-on">On by default</span>

`rename` gives symbols meaningless names, and keeps the ones that code outside the solution can depend on.

## Example

Output of `--enable rename --seed 1337 --format-output`.

Before:

```csharp
public sealed class Ledger
{
    private int _balance;

    private void Deposit(int amount, string reason)
    {
        _balance = _balance + amount;
        Console.WriteLine("deposit: " + reason);
    }

    public void Run()
    {
        Deposit(40, "salary");
        Withdraw(15, "rent");
    }
}
```

After:

```csharp
public sealed class Ledger
{
    private int w70mbZqhwl;

    private void ow5pIdfbaC(int n0VhgpVPiI, string gCV4GdUElJ)
    {
        w70mbZqhwl = w70mbZqhwl + n0VhgpVPiI;
        Console.WriteLine("deposit: " + gCV4GdUElJ);
    }

    public void Run()
    {
        ow5pIdfbaC(40, "salary");
        iRnZlJ9rKC(15, "rent");
    }
}
```

The private field, the private methods and their parameters are renamed. The public class `Ledger` and its public method `Run` are kept, because this is the default `balanced` mode. A library with a large public surface therefore keeps more names than an application.

## Options

| Option | Default | Description |
|---|---|---|
| `--rename-mode` | `random` | How new names are generated: `random`, `sequential`, `unicode` or `reversible` |
| `--rename-safety` | `balanced` | How many names are kept for reflection and public API (see below) |
| `--rename-safety-report <file>` | | Writes the names RoX kept, and why, as JSON |
| `--rename-map-out <file>` | | Writes the old-to-new name map as JSON |
| `--rename-map-in <file>` | | Reuses the names from an earlier map |
| `--rename-seed <seed>` | | Seed for the `random` and `reversible` modes. Required for `reversible` |

The safety modes:

- `balanced` - Keeps externally visible API, enum member names, and the reflection and serializer uses RoX can resolve.
- `strict` - Also keeps names where RoX found a reflection or serialization use it could not fully resolve.
- `aggressive` - Disables automatic preservation.

Entry points, P/Invoke names and compiler-generated declarations are kept in every mode.

## Things to Know

- **Renaming is the pass most likely to change behavior at run time.** Code that finds members by name (reflection, serializers, data binding) breaks when those names change. See [Renaming and Reflection](../usage_guide.md#renaming-and-reflection).
- **Members looked up by a name that only exists at run time cannot be detected.** `balanced` renames them, `strict` keeps them. Exclude such code with `--exclude-type`, or with an `[Obfuscation]` attribute and `--attribute-mode honor`.
- **Read the `ROXREN` warnings.** RoX prints one for each reflection or serializer use it could not fully resolve. They do not stop the run. See [Diagnostic Codes](../diagnostics.md#renaming).
- **Keep the rename map.** The file from `--rename-map-out` lets you read stack traces from obfuscated builds, and `--rename-map-in` gives a later build the same names.
