# Method Multiplexing

<span class="md-tag tag-off">Off by default</span>

`method-mux` merges private methods of one type that have the same shape into a single method with an extra `int` selector. A call site no longer says which of them it calls, only a number.

## Example

Output of `--enable method-mux --method-mux-probability 100 --seed 1337 --format-output`.

Before:

```csharp
private void Deposit(int amount, string reason)
{
    _balance = _balance + amount;
    Console.WriteLine("deposit: " + reason);
}

private void Withdraw(int amount, string reason)
{
    _balance = _balance - amount;
    Console.WriteLine("withdraw: " + reason);
}

public void Run()
{
    Deposit(40, "salary");
    Withdraw(15, "rent");
}
```

After:

```csharp
private void _QwrxxKUPPO(int _nCrAtwtAYs, int amount, string reason)
{
    switch (_nCrAtwtAYs)
    {
        case 2043547631:
            {
                _balance = _balance + amount;
                Console.WriteLine("deposit: " + reason);
                return;
            }

        case 232069662:
            {
                _balance = _balance - amount;
                Console.WriteLine("withdraw: " + reason);
                return;
            }

        default:
            throw new global::System.InvalidOperationException();
    }
}

public void Run()
{
    _QwrxxKUPPO(2043547631, 40, "salary");
    _QwrxxKUPPO(232069662, 15, "rent");
}
```

This is the default `plain` dispatch, where reading the `switch` gives the original bodies back. The other dispatch profiles hide them better.

## Options

| Option | Default | Description |
|---|---|---|
| `--method-mux-probability` | 100 | Chance that an eligible group of methods is merged |
| `--method-mux-max-group` | 4 | Maximum methods merged into one (at least 2) |
| `--method-mux-dispatch` | `plain` | How the merged method selects a body (see below) |
| `--method-mux-max-blocks` | 128 | Maximum blocks per group with `interleaved` dispatch (8-1024) |

The dispatch profiles:

- `plain` - A `switch` on the selector.
- `encodedswitch` - Call sites pass an encoded selector, which the method decodes before the `switch`.
- `ifelse` - The same encoding, with a shuffled `if`/`else` chain instead of a `switch`.
- `interleaved` - The same encoding, with the blocks of the merged methods placed in one shared dispatch loop.
