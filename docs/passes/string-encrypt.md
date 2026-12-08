# String Encryption

<span class="md-tag tag-on">On by default</span>

`string-encrypt` removes string literals from the code. Each one becomes a call that decrypts it from a table in a generated helper class.

## Example

Output of `--enable string-encrypt --seed 1337 --format-output`.

Before:

```csharp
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
```

After:

```csharp
private void Deposit(int amount, string reason)
{
    _balance = _balance + amount;
    uint __rox_sa2 = 0x2F36072Du;
    uint __rox_sb2 = 0x4884615Fu;
    Console.WriteLine(global::RoXKGQwrxxKUPPOnC._r01(0, ref __rox_sa2, ref __rox_sb2) + reason);
}

public void Run()
{
    global::RoXKGQwrxxKUPPOnC.Ctx __rox_sc5 = global::RoXKGQwrxxKUPPOnC.C(0x47695158u, 0x5192F7F0u);
    Deposit(40, global::RoXKGQwrxxKUPPOnC._nr22._r22(2, ref __rox_sc5));
    Withdraw(15, global::RoXKGQwrxxKUPPOnC._r00(3));
}
```

Three call shapes appear here. `_r00(3)` is self-contained. The other two also take key state that the calling method holds in locals, so the index alone does not give the string back.

## Options

| Option | Default | Description |
|---|---|---|
| `--string-encrypt-profile` | `mixed` | Where the encrypted strings are kept and how a call asks for one: `mixed`, `legacy` or `pooled` (see [Profiles](#profiles)) |
| `--string-encrypt-state-probability` | 70 | Chance that a string's decryption depends on key state held in the calling method |
| `--string-encrypt-sink-probability` | 35 | Chance that a string passed straight to a call is routed through a generated proxy for that call |
| `--string-encrypt-compare-probability` | 60 | Chance that a string comparison is routed through a generated proxy |

### Profiles

| | `mixed` | `legacy` | `pooled` |
|---|---|---|---|
| Encrypted strings and keys | Two tables in the helper, one entry per string | At the call site, as two Base64 literals | One byte array in the helper |
| A call passes | The index of its string | The encrypted string and its key | A masked token |
| Decryption routines per project | Four, one assigned to each string | One for every string | Four, one assigned to each string |
| Key state held by the caller | Yes | No | Yes |
| Sink and compare proxies | Yes | No | Yes |

The lines below are the same statement of the example under each profile, with seed 1337.

`mixed` is the default. A call names its string by index, here `0`, and reaches the helper through one of several shapes: a plain method, a delegate or a nested class, with or without key state from the caller.

```csharp
Console.WriteLine(global::RoXKGQwrxxKUPPOnC._r01(0, ref __rox_sa2, ref __rox_sb2) + reason);
```

`legacy` is the simplest. Each call carries its own encrypted string and key, and one short generated method decrypts them all. The state, sink and compare options have no effect.

```csharp
Console.WriteLine(RoXaC16gTCBg00WM6.AERHHtg4keJY("lVa95XrVRVYc5evVlFaB5X/V", "2kVau/O6") + reason);
```

`pooled` keeps the call shapes of `mixed` and changes the storage. Every encrypted string and key of a project sits in one byte array, in shuffled order with random padding in between. A call passes a token, here `448584296`, that the helper turns back into an index. Each decrypted byte also changes how the next one is decrypted, so a string can only be decrypted from its first byte.

```csharp
Console.WriteLine(global::RoXGQwrxxKUPPOnCr._r01(448584296, ref __rox_sa2, ref __rox_sb2) + reason);
```

**NOTE:** In every profile the encrypted strings, the keys and the decryption code ship in the same assembly. A profile changes how much work it takes to recover a string, not whether it can be recovered.

## Things to Know

- Strings that must be compile-time constants are left as written: attribute arguments, `case` labels, `const` fields and default parameter values.
- Interpolated strings are rewritten as `string.Format` calls so their text can be encrypted.
