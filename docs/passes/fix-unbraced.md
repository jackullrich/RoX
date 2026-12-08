# Fix Unbraced

<span class="md-tag tag-on">On by default</span>

`fix-unbraced` gives every `if` and `else` body braces.

This pass hides nothing. It is there so that later passes can insert statements into a body without changing what the `if` controls.

## Example

Output of `--enable fix-unbraced --seed 1337 --format-output`.

Before:

```csharp
int fee = amount / 20;
if (fee < 2)
    fee = 2;
else
    fee = fee + 1;
return fee;
```

After:

```csharp
int fee = amount / 20;
if (fee < 2)
{
    fee = 2;
}
else
{
    fee = fee + 1;
}
return fee;
```

## Options

This pass has no options.
