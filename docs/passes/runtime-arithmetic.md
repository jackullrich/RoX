# Runtime Arithmetic

<span class="md-tag tag-off">Off by default</span>

`runtime-arithmetic` replaces built-in 32-bit integer additions, subtractions and XORs with calls to generated helpers that compute the same result through mixed boolean-arithmetic expressions.

## Example

Output of `--enable runtime-arithmetic --runtime-arithmetic-probability 100 --seed 1337 --format-output`.

Before:

```csharp
_balance = _balance + amount;
```

After:

```csharp
_balance = (global::RoXArithKGQwrxxKUPPOnC._a0(_balance, amount));
```

## Options

| Option | Default | Description |
|---|---|---|
| `--runtime-arithmetic-probability` | 50 | Chance that an eligible expression is rewritten |
| `--runtime-arithmetic-max-sites` | 128 | Maximum rewritten expressions per file (1-1024) |

**NOTE:** This pass adds significant run-time overhead to the arithmetic it rewrites. Keep it away from hot loops with `--target` or a lower probability.
