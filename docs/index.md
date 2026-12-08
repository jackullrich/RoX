# RoX

## Overview

RoX (Roslyn-based Obfuscation eXperiment) is an open-source, source-to-source obfuscator for C# and .NET. It loads a solution with [Roslyn](https://github.com/dotnet/roslyn), rewrites the C# through a configurable sequence of [passes](passes/index.md), and writes the result to a separate folder that you build the same way you build the original.

Because RoX works on source code instead of compiled assemblies, its output is ordinary C#: you can read it, diff it, and build it with your existing toolchain.

RoX ships 15 passes, eight of them enabled by default:

- **Renaming**: symbols, namespaces and, optionally, source and project files
- **Literal protection**: string encryption and constant encoding
- **Control flow**: control flow flattening and opaque predicates
- **Call indirection**: delegate proxies, runtime-resolved P/Invoke and method multiplexing
- **Virtualization**: method bodies compiled to bytecode for a generated interpreter
- **Custom passes**: your own transformations, loaded from C# source files at startup

**NOTE:** RoX is an experimental research project for authorized software protection, reverse engineering and detection research. It makes code harder to read and analyze. It does not make it unbreakable or undetectable.

## Setup / Installation

Follow the [quickstart guide](quickstart.md) to build RoX and obfuscate your first solution.

## Usage

See the [RoX Usage Guide](usage_guide.md). Each pass has its own page under [Passes](passes/index.md), with what it does to real code and the options that tune it.

## Additional Information

- To write your own pass, see [Writing Custom Passes](custom_passes.md).
- For the layout of the code base and how the pipeline works, see the [Project Overview](overview.md).
- Contributions are welcome. Read [CONTRIBUTING.md](https://github.com/jackullrich/RoX/blob/master/CONTRIBUTING.md) first; it includes the AI usage policy.
- RoX is released under the [MIT license](https://github.com/jackullrich/RoX/blob/master/LICENSE).
