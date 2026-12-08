# Encoded Locals

<span class="md-tag tag-off">Off by default</span>

`encoded-locals` keeps selected `uint` local variables encoded between operations. The value is encoded when it is assigned, updated in its encoded form and decoded where it leaves the method.

## Example

Output of `--enable encoded-locals --encoded-locals-probability 100 --seed 1337 --format-output`.

Before:

```csharp
uint total = seed;
for (uint i = 0; i < 4; i++)
{
    total += i;
}
return total;
```

After:

```csharp
uint total = (global::RoXLocalKGQwrxxKUPPOnC.E(seed, 0x54896A27u));
for (uint i = 0; i < 4; i++)
{
    total = (global::RoXLocalKGQwrxxKUPPOnC.A(total, i));
}
return (global::RoXLocalKGQwrxxKUPPOnC.D(total, 0x54896A27u));
```

## Options

| Option | Default | Description |
|---|---|---|
| `--encoded-locals-probability` | 50 | Chance that an eligible `uint` local is encoded |
| `--encoded-locals-max-per-method` | 4 | Maximum encoded locals per method (1-16) |
