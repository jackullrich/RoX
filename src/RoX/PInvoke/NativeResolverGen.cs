using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace RoX.PInvoke
{
    internal static class NativeResolverGen
    {
        /// <summary>
        /// Generates a complete resolver class as a CompilationUnitSyntax.
        /// Contains: PE export table bootstrap (with forwarder support),
        /// per-function delegates, cached fields, and wrapper methods.
        /// Supports both name-based and ordinal-based (#NNN) entry points.
        /// </summary>
        public static (CompilationUnitSyntax Unit, string ClassName) Generate(
            List<CollectedPInvoke> pinvokes)
        {
            var className = "_" + RNG.NextString(12);

            // Random names for all internal members
            var n = new Names();

            var sb = new StringBuilder();

            sb.AppendLine("using System;");
            sb.AppendLine("using System.Diagnostics;");
            sb.AppendLine("using System.Runtime.InteropServices;");
            sb.AppendLine();

            sb.AppendLine($"internal static class {className}");
            sb.AppendLine("{");

            EmitDelegateTypes(sb, n);
            EmitFields(sb, n);
            EmitFindModule(sb, n);
            EmitFindExport(sb, n);
            EmitBootstrap(sb, n);
            EmitResolveByName(sb, n);
            EmitResolveByOrdinal(sb, n);

            foreach (var pi in pinvokes)
                EmitPerFunction(sb, pi, n);

            sb.AppendLine("}");

            var tree = CSharpSyntaxTree.ParseText(sb.ToString());
            var root = tree.GetCompilationUnitRoot();

            var diags = root.GetDiagnostics()
                .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (diags.Count > 0)
            {
                System.Console.WriteLine($"[!] NativeResolverGen: {diags.Count} parse error(s) in generated code:");
                foreach (var d in diags.Take(5))
                    System.Console.WriteLine($"    {d}");
            }

            return (root, className);
        }

        /// <summary>Holds randomized names for all internal members.</summary>
        private sealed class Names
        {
            public string DelGPA = "_" + RNG.NextString(8);
            public string DelGPAOrd = "_" + RNG.NextString(8);
            public string DelLL = "_" + RNG.NextString(8);
            public string FldGPA = "_" + RNG.NextString(8);
            public string FldGPAOrd = "_" + RNG.NextString(8);
            public string FldLL = "_" + RNG.NextString(8);
            public string FldDone = "_" + RNG.NextString(8);
            public string FindModule = "_" + RNG.NextString(8);
            public string FindExport = "_" + RNG.NextString(8);
            public string Bootstrap = "_" + RNG.NextString(8);
            public string Resolve = "_" + RNG.NextString(8);
            public string ResolveOrd = "_" + RNG.NextString(8);
        }

        // ────────────────────────────────────────────────────────────
        //  Delegate types
        // ────────────────────────────────────────────────────────────

        private static void EmitDelegateTypes(StringBuilder sb, Names n)
        {
            // GetProcAddress — name-based
            sb.AppendLine("    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi, SetLastError = true)]");
            sb.AppendLine($"    private delegate IntPtr {n.DelGPA}(IntPtr hModule, string procName);");
            sb.AppendLine();

            // GetProcAddress — ordinal-based (second param is IntPtr = MAKEINTRESOURCE(ordinal))
            sb.AppendLine("    [UnmanagedFunctionPointer(CallingConvention.StdCall, SetLastError = true)]");
            sb.AppendLine($"    private delegate IntPtr {n.DelGPAOrd}(IntPtr hModule, IntPtr procOrdinal);");
            sb.AppendLine();

            // LoadLibraryW
            sb.AppendLine("    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode, SetLastError = true)]");
            sb.AppendLine($"    private delegate IntPtr {n.DelLL}([MarshalAs(UnmanagedType.LPWStr)] string lpLibFileName);");
            sb.AppendLine();
        }

        // ────────────────────────────────────────────────────────────
        //  Static fields
        // ────────────────────────────────────────────────────────────

        private static void EmitFields(StringBuilder sb, Names n)
        {
            sb.AppendLine($"    private static {n.DelGPA} {n.FldGPA};");
            sb.AppendLine($"    private static {n.DelGPAOrd} {n.FldGPAOrd};");
            sb.AppendLine($"    private static {n.DelLL} {n.FldLL};");
            sb.AppendLine($"    private static bool {n.FldDone};");
            sb.AppendLine();
        }

        // ────────────────────────────────────────────────────────────
        //  _FindModule — locate a loaded module by name
        // ────────────────────────────────────────────────────────────

        private static void EmitFindModule(StringBuilder sb, Names n)
        {
            sb.AppendLine($"    private static IntPtr {n.FindModule}(string name)");
            sb.AppendLine("    {");
            sb.AppendLine("        foreach (global::System.Diagnostics.ProcessModule mod in global::System.Diagnostics.Process.GetCurrentProcess().Modules)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (mod.ModuleName != null && mod.ModuleName.Equals(name, StringComparison.OrdinalIgnoreCase))");
            sb.AppendLine("                return mod.BaseAddress;");
            sb.AppendLine("        }");
            // Retry with .dll suffix for forwarder strings like "NTDLL" → "NTDLL.dll"
            sb.AppendLine("        if (name.IndexOf('.') < 0)");
            sb.AppendLine("        {");
            sb.AppendLine("            string withDll = name + \".dll\";");
            sb.AppendLine("            foreach (global::System.Diagnostics.ProcessModule mod in global::System.Diagnostics.Process.GetCurrentProcess().Modules)");
            sb.AppendLine("            {");
            sb.AppendLine("                if (mod.ModuleName != null && mod.ModuleName.Equals(withDll, StringComparison.OrdinalIgnoreCase))");
            sb.AppendLine("                    return mod.BaseAddress;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("        return IntPtr.Zero;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // ────────────────────────────────────────────────────────────
        //  _FindExport — resolve by name from PE export table,
        //                following forwarded exports recursively
        // ────────────────────────────────────────────────────────────

        private static void EmitFindExport(StringBuilder sb, Names n)
        {
            sb.AppendLine($"    private static IntPtr {n.FindExport}(IntPtr mBase, string funcName)");
            sb.AppendLine("    {");
            sb.AppendLine("        long b = mBase.ToInt64();");
            sb.AppendLine("        int e_lfanew = Marshal.ReadInt32(mBase, 0x3C);");
            sb.AppendLine("        IntPtr optHeader = new IntPtr(b + e_lfanew + 24);");
            sb.AppendLine("        short magic = Marshal.ReadInt16(optHeader, 0);");
            sb.AppendLine();

            // Read export directory RVA and size
            sb.AppendLine("        int exportDirRva, exportDirSize;");
            sb.AppendLine("        if (magic == 0x20B)");
            sb.AppendLine("        { exportDirRva = Marshal.ReadInt32(optHeader, 112); exportDirSize = Marshal.ReadInt32(optHeader, 116); }");
            sb.AppendLine("        else");
            sb.AppendLine("        { exportDirRva = Marshal.ReadInt32(optHeader, 96); exportDirSize = Marshal.ReadInt32(optHeader, 100); }");
            sb.AppendLine();

            sb.AppendLine("        if (exportDirRva == 0) return IntPtr.Zero;");
            sb.AppendLine();

            sb.AppendLine("        IntPtr exportDir = new IntPtr(b + exportDirRva);");
            sb.AppendLine("        int numberOfNames = Marshal.ReadInt32(exportDir, 24);");
            sb.AppendLine("        int addrOfFunctions = Marshal.ReadInt32(exportDir, 28);");
            sb.AppendLine("        int addrOfNames = Marshal.ReadInt32(exportDir, 32);");
            sb.AppendLine("        int addrOfNameOrdinals = Marshal.ReadInt32(exportDir, 36);");
            sb.AppendLine();

            sb.AppendLine("        IntPtr namesPtr = new IntPtr(b + addrOfNames);");
            sb.AppendLine("        IntPtr ordinalsPtr = new IntPtr(b + addrOfNameOrdinals);");
            sb.AppendLine("        IntPtr functionsPtr = new IntPtr(b + addrOfFunctions);");
            sb.AppendLine();

            sb.AppendLine("        for (int i = 0; i < numberOfNames; i++)");
            sb.AppendLine("        {");
            sb.AppendLine("            int nameRva = Marshal.ReadInt32(namesPtr, i * 4);");
            sb.AppendLine("            string name = Marshal.PtrToStringAnsi(new IntPtr(b + nameRva));");
            sb.AppendLine("            if (name != funcName) continue;");
            sb.AppendLine();
            sb.AppendLine("            short ordIndex = Marshal.ReadInt16(ordinalsPtr, i * 2);");
            sb.AppendLine("            int funcRva = Marshal.ReadInt32(functionsPtr, ordIndex * 4);");
            sb.AppendLine();

            // Forwarded export: RVA falls within the export directory
            sb.AppendLine("            if (funcRva >= exportDirRva && funcRva < exportDirRva + exportDirSize)");
            sb.AppendLine("            {");
            sb.AppendLine("                string fwd = Marshal.PtrToStringAnsi(new IntPtr(b + funcRva));");
            sb.AppendLine("                if (fwd == null) return IntPtr.Zero;");
            sb.AppendLine("                int dot = fwd.IndexOf('.');");
            sb.AppendLine("                if (dot < 0) return IntPtr.Zero;");
            sb.AppendLine("                string fwdDll = fwd.Substring(0, dot);");
            sb.AppendLine("                string fwdFunc = fwd.Substring(dot + 1);");
            sb.AppendLine($"                IntPtr fwdBase = {n.FindModule}(fwdDll);");
            sb.AppendLine("                if (fwdBase == IntPtr.Zero) return IntPtr.Zero;");
            sb.AppendLine($"                return {n.FindExport}(fwdBase, fwdFunc);");
            sb.AppendLine("            }");
            sb.AppendLine();

            sb.AppendLine("            return new IntPtr(b + funcRva);");
            sb.AppendLine("        }");
            sb.AppendLine("        return IntPtr.Zero;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // ────────────────────────────────────────────────────────────
        //  _Bootstrap — resolve GetProcAddress + LoadLibraryW from kernel32
        // ────────────────────────────────────────────────────────────

        private static void EmitBootstrap(StringBuilder sb, Names n)
        {
            sb.AppendLine($"    private static void {n.Bootstrap}()");
            sb.AppendLine("    {");
            sb.AppendLine($"        if ({n.FldDone}) return;");
            sb.AppendLine();

            sb.AppendLine($"        IntPtr k32 = {n.FindModule}(\"kernel32.dll\");");
            sb.AppendLine("        if (k32 == IntPtr.Zero)");
            sb.AppendLine("            throw new InvalidOperationException(\"kernel32.dll not found\");");
            sb.AppendLine();

            sb.AppendLine($"        IntPtr gpaAddr = {n.FindExport}(k32, \"GetProcAddress\");");
            sb.AppendLine($"        IntPtr llAddr = {n.FindExport}(k32, \"LoadLibraryW\");");
            sb.AppendLine();

            sb.AppendLine("        if (gpaAddr == IntPtr.Zero || llAddr == IntPtr.Zero)");
            sb.AppendLine("            throw new InvalidOperationException(\"Bootstrap exports not found\");");
            sb.AppendLine();

            sb.AppendLine($"        {n.FldGPA} = ({n.DelGPA})Marshal.GetDelegateForFunctionPointer(gpaAddr, typeof({n.DelGPA}));");
            sb.AppendLine($"        {n.FldGPAOrd} = ({n.DelGPAOrd})Marshal.GetDelegateForFunctionPointer(gpaAddr, typeof({n.DelGPAOrd}));");
            sb.AppendLine($"        {n.FldLL} = ({n.DelLL})Marshal.GetDelegateForFunctionPointer(llAddr, typeof({n.DelLL}));");
            sb.AppendLine($"        {n.FldDone} = true;");

            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // ────────────────────────────────────────────────────────────
        //  _Resolve — name-based resolution via GetProcAddress(hMod, "name")
        // ────────────────────────────────────────────────────────────

        private static void EmitResolveByName(StringBuilder sb, Names n)
        {
            sb.AppendLine($"    private static IntPtr {n.Resolve}(string dll, params string[] procs)");
            sb.AppendLine("    {");
            sb.AppendLine($"        {n.Bootstrap}();");
            sb.AppendLine($"        IntPtr hMod = {n.FldLL}(dll);");
            sb.AppendLine("        if (hMod == IntPtr.Zero)");
            sb.AppendLine("            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());");
            sb.AppendLine("        foreach (string proc in procs)");
            sb.AppendLine("        {");
            sb.AppendLine($"            IntPtr addr = {n.FldGPA}(hMod, proc);");
            sb.AppendLine("            if (addr != IntPtr.Zero) return addr;");
            sb.AppendLine("        }");
            sb.AppendLine("        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // ────────────────────────────────────────────────────────────
        //  _ResolveOrd — ordinal-based resolution via GetProcAddress(hMod, (IntPtr)ord)
        // ────────────────────────────────────────────────────────────

        private static void EmitResolveByOrdinal(StringBuilder sb, Names n)
        {
            sb.AppendLine($"    private static IntPtr {n.ResolveOrd}(string dll, int ordinal)");
            sb.AppendLine("    {");
            sb.AppendLine($"        {n.Bootstrap}();");
            sb.AppendLine($"        IntPtr hMod = {n.FldLL}(dll);");
            sb.AppendLine("        if (hMod == IntPtr.Zero)");
            sb.AppendLine("            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());");
            sb.AppendLine($"        IntPtr addr = {n.FldGPAOrd}(hMod, new IntPtr(ordinal));");
            sb.AppendLine("        if (addr == IntPtr.Zero)");
            sb.AppendLine("            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());");
            sb.AppendLine("        return addr;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        // ────────────────────────────────────────────────────────────
        //  Per-function: delegate type, cached field, wrapper method
        // ────────────────────────────────────────────────────────────

        private static void EmitPerFunction(StringBuilder sb, CollectedPInvoke pi, Names n)
        {
            // [UnmanagedFunctionPointer] attribute
            var ufpParts = new List<string>();

            var ccStr = pi.CallingConvention switch
            {
                System.Runtime.InteropServices.CallingConvention.Cdecl => "CallingConvention.Cdecl",
                System.Runtime.InteropServices.CallingConvention.StdCall => "CallingConvention.StdCall",
                System.Runtime.InteropServices.CallingConvention.ThisCall => "CallingConvention.ThisCall",
                System.Runtime.InteropServices.CallingConvention.FastCall => "CallingConvention.FastCall",
                _ => "CallingConvention.Winapi"
            };
            ufpParts.Add(ccStr);

            if (pi.CharSet != System.Runtime.InteropServices.CharSet.None)
            {
                var csStr = pi.CharSet switch
                {
                    System.Runtime.InteropServices.CharSet.Ansi => "CharSet.Ansi",
                    System.Runtime.InteropServices.CharSet.Unicode => "CharSet.Unicode",
                    System.Runtime.InteropServices.CharSet.Auto => "CharSet.Auto",
                    _ => "CharSet.Ansi"
                };
                ufpParts.Add($"CharSet = {csStr}");
            }

            if (pi.SetLastError)
                ufpParts.Add("SetLastError = true");

            sb.AppendLine($"    [UnmanagedFunctionPointer({string.Join(", ", ufpParts)})]");

            if (pi.ReturnMarshalAsAttribute != null)
                sb.AppendLine($"    {pi.ReturnMarshalAsAttribute}");

            // Delegate type
            var delegateParams = BuildDelegateParams(pi);
            // A pointer in the signature needs an unsafe context here too: the original
            // declaration had one, but this class is not it.
            var unsafeModifier = pi.UsesPointers ? "unsafe " : "";
            sb.AppendLine($"    private {unsafeModifier}delegate {pi.ReturnTypeDisplay} {pi.DelegateTypeName}({delegateParams});");
            sb.AppendLine();

            // Cached field
            sb.AppendLine($"    private static {pi.DelegateTypeName} {pi.CachedFieldName};");
            sb.AppendLine();

            // Wrapper method
            var wrapperParams = BuildWrapperParams(pi);
            var fwdArgs = BuildForwardArgs(pi);
            var entryPoints = ResolveEntryPoints(pi);
            bool isOrdinal = pi.EntryPoint.StartsWith("#");

            sb.AppendLine($"    internal static {unsafeModifier}{pi.ReturnTypeDisplay} {pi.WrapperMethodName}({wrapperParams})");
            sb.AppendLine("    {");
            sb.AppendLine($"        if ({pi.CachedFieldName} == null)");
            sb.AppendLine("        {");

            if (isOrdinal)
            {
                // Parse ordinal number from "#NNN"
                var ordStr = pi.EntryPoint.Substring(1);
                sb.AppendLine($"            IntPtr _p = {n.ResolveOrd}(\"{EscapeString(pi.DllName)}\", {ordStr});");
            }
            else
            {
                var candidates = string.Join(", ", entryPoints.Select(entryPoint =>
                    $"\"{EscapeString(entryPoint)}\""));
                sb.AppendLine($"            IntPtr _p = {n.Resolve}(\"{EscapeString(pi.DllName)}\", {candidates});");
            }

            sb.AppendLine($"            {pi.CachedFieldName} = ({pi.DelegateTypeName})Marshal.GetDelegateForFunctionPointer(_p, typeof({pi.DelegateTypeName}));");
            sb.AppendLine("        }");

            if (pi.ReturnsVoid)
                sb.AppendLine($"        {pi.CachedFieldName}({fwdArgs});");
            else
                sb.AppendLine($"        return {pi.CachedFieldName}({fwdArgs});");

            sb.AppendLine("    }");
            sb.AppendLine();
        }

        private static string BuildDelegateParams(CollectedPInvoke pi)
        {
            var parts = new List<string>();
            for (int i = 0; i < pi.Parameters.Count; i++)
            {
                var p = pi.Parameters[i];
                var psb = new StringBuilder();

                if (p.MarshalAsAttribute != null)
                    psb.Append(p.MarshalAsAttribute).Append(' ');

                if (p.RefKind == RefKind.Ref) psb.Append("ref ");
                else if (p.RefKind == RefKind.Out) psb.Append("out ");
                else if (p.RefKind == RefKind.In) psb.Append("in ");

                psb.Append(p.TypeDisplay);
                psb.Append($" _a{i}");
                parts.Add(psb.ToString());
            }
            return string.Join(", ", parts);
        }

        private static string BuildWrapperParams(CollectedPInvoke pi)
        {
            var parts = new List<string>();
            for (int i = 0; i < pi.Parameters.Count; i++)
            {
                var p = pi.Parameters[i];
                var psb = new StringBuilder();

                if (p.RefKind == RefKind.Ref) psb.Append("ref ");
                else if (p.RefKind == RefKind.Out) psb.Append("out ");
                else if (p.RefKind == RefKind.In) psb.Append("in ");

                psb.Append(p.TypeDisplay);
                psb.Append($" _a{i}");
                parts.Add(psb.ToString());
            }
            return string.Join(", ", parts);
        }

        private static string BuildForwardArgs(CollectedPInvoke pi)
        {
            var parts = new List<string>();
            for (int i = 0; i < pi.Parameters.Count; i++)
            {
                var p = pi.Parameters[i];
                if (p.RefKind == RefKind.Ref) parts.Add($"ref _a{i}");
                else if (p.RefKind == RefKind.Out) parts.Add($"out _a{i}");
                else if (p.RefKind == RefKind.In) parts.Add($"in _a{i}");
                else parts.Add($"_a{i}");
            }
            return string.Join(", ", parts);
        }

        private static IReadOnlyList<string> ResolveEntryPoints(CollectedPInvoke pi)
        {
            var ep = pi.EntryPoint;

            // Ordinal and exact entry points do not use suffix probing.
            if (ep.StartsWith("#") || pi.ExactSpelling)
                return new[] { ep };

            // Match CLR name probing: try the charset suffix, then the exact name.
            if (ep.EndsWith("W", System.StringComparison.Ordinal)
                || ep.EndsWith("A", System.StringComparison.Ordinal))
                return new[] { ep };

            var suffix = pi.CharSet switch
            {
                System.Runtime.InteropServices.CharSet.Unicode => "W",
                System.Runtime.InteropServices.CharSet.Auto => "W",
                _ => "A",
            };

            return new[] { ep + suffix, ep };
        }

        private static string EscapeString(string s)
        {
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }
    }
}
