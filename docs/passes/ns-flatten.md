# Namespace Flattening

<span class="md-tag tag-off">Off by default</span>

`ns-flatten` moves every type into one namespace with a random name and rewrites the references.

## Example

Output of `--enable ns-flatten --seed 1337 --format-output`.

Before:

```csharp
namespace Examples.Accounts { public sealed class Ledger { /* ... */ } }
namespace Examples.Platform { internal static class Native { /* ... */ } }
namespace Examples
{
    public static class Program
    {
        public static int Main()
        {
            var ledger = new Accounts.Ledger();
```

After:

```csharp
namespace _KGQwrxxKUPPO { public sealed class Ledger { /* ... */ } }
namespace _KGQwrxxKUPPO { internal static class Native { /* ... */ } }
namespace _KGQwrxxKUPPO
{
    public static class Program
    {
        public static int Main()
        {
            var ledger = new global::_KGQwrxxKUPPO.Ledger();
```

## Options

This pass has no options.

## Things to Know

- This changes the full name of every type, public ones included, which is why the pass is opt-in. Do not use it on a library that other code references by type name.
- The pass is skipped when [`rename`](rename.md) runs in `balanced` or `strict` mode and has found names it must keep.
