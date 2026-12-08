# Constant Encoding

<span class="md-tag tag-on">On by default</span>

`const-encode` replaces numeric literals with calls that rebuild the value at run time.

## Example

Output of `--enable const-encode --const-encode-probability 100 --seed 1337 --format-output`.

Before:

```csharp
public static int Fee(int amount)
{
    int fee = amount / 20;
    if (fee < 2)
        fee = 2;
    else
        fee = fee + 1;
    return fee;
}
```

After:

```csharp
public static int Fee(int amount)
{
    uint __rox_ca4 = 0x85ACCDEDu;
    uint __rox_cb4 = 0xF55CBDF6u;
    uint __rox_cn4 = 0xBADC2715u;
    int fee = amount / global::RoXKGQwrxxKUPPOnC._n._i(2, ref __rox_ca4, ref __rox_cb4, ref __rox_cn4);
    if (fee < global::RoXKGQwrxxKUPPOnC._s(3))
        fee = global::RoXKGQwrxxKUPPOnC._sd(4);
    else
        fee = fee + 1;
    return fee;
}
```

`20` and both `2`s are gone. The `1` in `fee + 1` stays, because values below `--const-encode-min-abs` are not worth a helper call. As with strings, some calls carry state in locals and some stand alone.

## Options

| Option | Default | Description |
|---|---|---|
| `--const-encode-profile` | `stateful` | Encoding: `stateful`, `masked` or `mba` (mixed boolean-arithmetic) |
| `--const-encode-probability` | 50 | Chance that an eligible constant is encoded |
| `--const-encode-min-abs` | 2 | Constants below this absolute value are skipped |
| `--const-encode-state-probability` | 100 | Chance that a constant's decoding depends on state held in the calling method |
| `--const-encode-min-bases` | 4 | Minimum number of base terms in an `mba` expression |
| `--const-encode-max-bases` | 8 | Maximum number of base terms in an `mba` expression |

## Things to Know

- Constants that the compiler needs at compile time are left as written: `const` declarations, `case` labels, attribute arguments, enum member values and default parameter values.
