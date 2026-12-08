# P/Invoke

<span class="md-tag tag-on">On by default</span>

`pinvoke` removes `[DllImport]` declarations, which name the library and the function in metadata, and calls the function through a delegate instead. A generated resolver loads the library and looks the function up the first time the import is called.

## Example

Output of `--enable pinvoke --seed 1337 --format-output`.

Before:

```csharp
internal static class Native
{
    [DllImport("kernel32.dll")]
    internal static extern uint GetCurrentProcessId();
}

// ...
Console.WriteLine("process id is set: " + (Platform.Native.GetCurrentProcessId() != 0));
```

After, the declaration is gone and the call goes to a generated class:

```csharp
internal static class Native
{
}

// ...
Console.WriteLine("process id is set: " + (_ogwaZkbcPFvI._wYsxFmYWFrs() != 0));
```

RoX adds that class to the project in a file of its own. The import is now a delegate type, a field that caches the delegate, and a wrapper with the signature of the original method:

```csharp
[UnmanagedFunctionPointer(CallingConvention.Winapi)]
private delegate global::System.UInt32 _dKGQwrxxKUP();

private static _dKGQwrxxKUP _cPOnCrAtwtA;

internal static global::System.UInt32 _wYsxFmYWFrs()
{
    if (_cPOnCrAtwtA == null)
    {
        IntPtr _p = _hVfIzkIB("kernel32.dll", "GetCurrentProcessIdA", "GetCurrentProcessId");
        _cPOnCrAtwtA = (_dKGQwrxxKUP)Marshal.GetDelegateForFunctionPointer(_p, typeof(_dKGQwrxxKUP));
    }
    return _cPOnCrAtwtA();
}
```

`_hVfIzkIB` is the resolver. It calls `LoadLibraryW` and `GetProcAddress`, and it has no `[DllImport]` for those either: it finds `kernel32.dll` among the modules already loaded in the process and reads the two addresses from its export table.

Run alone, the pass leaves the library and function names as plain strings in the generated resolver. [`string-encrypt`](string-encrypt.md) runs after it and encrypts them.

## Options

This pass has no options.

## Things to Know

- **The output only runs on Windows.** The generated resolver depends on `kernel32.dll`, whatever library the import names. On Linux the first call to a rewritten import throws `InvalidOperationException: kernel32.dll not found`. RoX itself runs the pass on either system; disable it with `--disable pinvoke` when the code you obfuscate also has to run on Linux.
- The resolver makes its own Windows API calls the first time an import is used, which can replace the last error left by an earlier import.
- Interop signatures and marshalling are fragile. Test code that uses P/Invoke carefully after this pass, on the Windows versions you support.
