# Coordinated State

<span class="md-tag tag-off">Off by default</span>

`coordinated-state` flattens a method and makes its string and integer literals depend on the dispatcher's state variables. A literal can then only be decoded by someone who also follows the control flow.

## Example

Output of `--enable coordinated-state --seed 1337 --format-output`.

Before:

```csharp
public void Run()
{
    Deposit(40, "salary");
    Withdraw(15, "rent");
}
```

After (one of the two calls):

```csharp
Deposit(global::_cs_xFmYWFrsogwa.I((_xKUPPOnC ^ _rAtwtAYs), 2000079087), global::_cs_xFmYWFrsogwa.S((_xKUPPOnC ^ _rAtwtAYs), global::_cs_xFmYWFrsogwa._p1));
```

`40` and `"salary"` are both derived from `_xKUPPOnC ^ _rAtwtAYs`, the state of the dispatch loop the call now sits in.

## Options

| Option | Default | Description |
|---|---|---|
| `--coordinated-max-statements` | 16 | Maximum top-level statements per coordinated region (2-64) |
| `--coordinated-max-sites` | 32 | Maximum literals tied to the state per method (2-128) |
