# Assembly Info

<span class="md-tag tag-on">On by default</span>

`asm-info` replaces the descriptive assembly attributes with random text, gives the file version random numbers and sets a random `InternalName` in the project file.

`AssemblyVersion` is left alone, because it is part of the assembly's identity.

## Example

Output of `--enable asm-info --seed 1337 --format-output`.

Before:

```csharp
[assembly: AssemblyTitle("Examples")]
[assembly: AssemblyCompany("Example Company")]
[assembly: AssemblyProduct("RoX pass examples")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("1.2.0.0")]
```

After:

```csharp
[assembly: AssemblyTitle("GQwrxxKUPPOnC")]
[assembly: AssemblyCompany("AtwtAYsxFmYWFrsogwaZkbcPFvIE")]
[assembly: AssemblyProduct("qKLUnwmPPtuRIKKTbsSca")]
[assembly: AssemblyVersion("1.2.0.0")]
[assembly: AssemblyFileVersion("6.3.2.5")]
```

## Options

This pass has no options.

**NOTE:** `asm-info` rewrites the whole solution, so it is skipped when `--target` is used. Add `--target "asm-info=*"` to run it in a targeted run.
