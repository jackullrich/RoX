# Delegate Proxy

<span class="md-tag tag-on">On by default</span>

`delegate-proxy` replaces a direct call with a call through a generated delegate, so the call site names a helper member and not the method.

## Example

Output of `--enable delegate-proxy --delegate-proxy-probability 100 --seed 1337 --format-output`.

Before:

```csharp
var ledger = new Accounts.Ledger();
ledger.Run();
Console.WriteLine("balance: " + ledger.Balance);
Console.WriteLine("fee: " + Accounts.Ledger.Fee(100));
```

After:

```csharp
var ledger = _cHZRgnEPoTOb._YsxFmYWF();
_cHZRgnEPoTOb._rsogwaZk(ledger);
_cHZRgnEPoTOb._nCrAtwtA("balance: " + ledger.Balance);
_cHZRgnEPoTOb._nCrAtwtA("fee: " + _cHZRgnEPoTOb._bcPFvIEd(100));
```

Method and constructor calls are proxied. Property reads such as `ledger.Balance` stay as written.

## Options

| Option | Default | Description |
|---|---|---|
| `--delegate-proxy-probability` | 50 | Chance that an eligible call is proxied |
| `--delegate-proxy-profile` | `direct` | Where the delegates live (see below) |

The profiles:

- `direct` - Each callee gets its own delegate.
- `table` - Delegates live in arrays, and each call site computes an index into them.
- `mixed` - Uses both.
