# Opaque Predicates

<span class="md-tag tag-off">Off by default</span>

`opaque-pred` wraps a statement in an `if` whose condition is always true but is computed from a value only known at run time, and fills the other branch with code that never runs.

## Example

Output of `--enable opaque-pred --opaque-pred-probability 100 --seed 1337 --format-output`.

Before:

```csharp
_balance = _balance + amount;
```

After:

```csharp
{
    int _wrxxKU = global::System.AppDomain.CurrentDomain.GetHashCode();
    int _PPOnCr = _wrxxKU ^ 29709189;
    if (-34 != ((int)(System.Math.Sqrt(0.007519566457494891)) ^ (int)(System.Math.Sin(0.863216408930354))))
    {
        _balance = _balance + amount;
    }
    else
    {
        int _rsogwa = (int)(amount ^ 989034374);
        _rsogwa = (int)global::System.Math.Abs(_rsogwa);
        for (int _PFvIEd = 0; _PFvIEd < 0; _PFvIEd++)
        {
            System.Math.Sqrt(0.2103603650864029);
        }

        int _wmPPtu = (int)(amount ^ 691343864);
        _wmPPtu = (int)global::System.Math.Abs(_wmPPtu);
    }
}
```

The dead branch reads real variables that are in scope (`amount` here), so it looks like part of the method.

## Options

| Option | Default | Description |
|---|---|---|
| `--opaque-pred-probability` | 65 | Chance that an eligible statement is wrapped |
