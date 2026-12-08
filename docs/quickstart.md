# Quickstart Guide

Here's a quickstart guide to building RoX and obfuscating a solution with it.

### Prerequisites

Ensure your machine meets the following requirements:

- **OS**: Windows or Linux
- **.NET SDK**: 10.0. See [Microsoft's download page](https://dotnet.microsoft.com/download/dotnet/10.0) for installation instructions.
- **Git**
- **A C# solution** (`.sln` or `.slnx`) that restores and builds on this machine. This guide uses the small console application in [samples/examples](https://github.com/jackullrich/RoX/tree/master/samples/examples), so you don't need one to get started.

**NOTE:** The commands in this guide are written for PowerShell on Windows. On Linux the executable is `./rox/RoX` and paths use forward slashes. The example program calls a Windows API, so on Linux it builds but stops at its last line: follow the guide with a solution of your own there.

### Step 1: Clone the RoX Repository

```powershell
git clone https://github.com/jackullrich/RoX
cd RoX
```

### Step 2: Build RoX

```powershell
dotnet publish src/RoX/RoX.csproj -c Release -o rox
```

This places `RoX.exe` (`RoX` on Linux) and its dependencies in the `rox` folder. Run `.\rox\RoX.exe --version` to check the build.

### Step 3: Restore the Target Solution

RoX needs the solution's packages and references resolved before it can analyze the code:

```powershell
dotnet restore .\samples\examples\Examples.slnx
```

**NOTE:** Do not skip this step. Code that RoX cannot resolve is left as written, so an unrestored solution comes out almost unchanged.

### Step 4: Run RoX

Pass RoX the folder that contains the solution and a folder for the output:

```powershell
.\rox\RoX.exe .\samples\examples $env:TEMP\examples-obf --seed 1337
```

RoX copies the source folder to the destination, obfuscates the copy, and reports what each pass did (shortened here):

```text
[+] RNG seeded with 1337
[+] Found 1 solution(s)
[+] Running 8 pass(es): fix-unbraced, asm-info, pinvoke, delegate-proxy, string-encrypt, const-encode, control-flow, rename
...
[+] Running pass: Delegate Proxy...
[+] Proxied 35 / 60 eligible invocations
[+] Running pass: String Encryption...
[+] Encrypted 19 strings in Examples (19 mixed helper slot(s))
[+] Running pass: Constant Encoding...
[+] Encoded 83 / 152 eligible constants (Stateful, 84 helper slot(s))
[+] Running pass: Control Flow Flattening...
[+] Running pass: Symbol Renamer...
[+] Collected 634 renameable symbols
[+] Preserved 12 renameable symbol(s) for runtime/API name compatibility
[+] Renaming complete: 634 symbols assigned
[+] Changes applied successfully

[+] Done!
```

**NOTE:** RoX deletes the destination folder before it writes to it. It refuses to replace a non-empty folder that it did not create unless you pass `--force`, so give it a folder of its own.

**NOTE:** `--seed` makes the run reproducible: the same seed, input and options give the same output. Without it, every run produces different names and constants.

### Step 5: Build and Test the Output

The output is a normal solution. Build it and run it the way you build the original:

```powershell
dotnet build $env:TEMP\examples-obf\Examples.slnx -c Release
dotnet run --project $env:TEMP\examples-obf\Examples -c Release --no-build
```

The example prints the same lines before and after obfuscation:

```text
deposit: salary
withdraw: rent
balance: 25
fee: 6
checksum: 6465673
process id is set: True
```

Open `Examples\Program.cs` in the output folder to see the result. The 96-line file is now 622 lines, next to four generated helper files.

**NOTE:** Always run your own tests against the output before you ship it. Code that compiles can still behave differently.

### Step 6: Obfuscate Your Own Solution

Repeat steps 3 to 5 with the folder that holds your solution:

```powershell
dotnet restore .\MyApp\MyApp.sln
.\rox\RoX.exe .\MyApp .\MyApp-obf --seed 1337
dotnet build .\MyApp-obf\MyApp.sln -c Release
```

The source folder and the destination folder must be different, and the source folder is never modified.

See the [RoX Usage Guide](usage_guide.md) for choosing passes, limiting RoX to part of the code, and the other options. If the output does not build or behaves differently, see [Troubleshooting](troubleshooting.md).
