using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

namespace RoX.CoordinatedState
{
    internal sealed class CoordinatedHelpers
    {
        private readonly Compilation _compilation;
        private readonly List<ushort[]> _payloads = new();
        private readonly Dictionary<(string Text, int State), string> _fields = new();
        private string? _name;
        private int _sites;
        private int _words;
        internal CoordinatedHelpers(Compilation compilation) => _compilation = compilation;
        internal string Name
        {
            get
            {
                if (_name != null) return _name;
                do { _name = "_cs_" + RNG.NextString(12); }
                while (_compilation.GetTypeByMetadataName(_name) != null
                    || _compilation.GlobalNamespace.GetMembers(_name).Any());
                return _name;
            }
        }
        internal bool CanReserve(int sites, int words) => _sites + sites <= 1024 && _words + words <= 16384;
        internal void Reserve(CoordinatedValuePlan plan) { _sites += plan.Strings + plan.Integers; _words += plan.Words; }
        internal string Add(string text, int state)
        {
            if (_fields.TryGetValue((text, state), out var field)) return field;
            var data = new ushort[text.Length];
            uint key = unchecked((uint)state);
            for (int i = 0; i < text.Length; i++)
            {
                data[i] = unchecked((ushort)(text[i] ^ key));
                key = unchecked(key * 1664525u + 1013904223u + text[i]);
            }
            field = "_p" + _payloads.Count.ToString(CultureInfo.InvariantCulture);
            _payloads.Add(data);
            _fields.Add((text, state), field);
            return field;
        }
        internal string Source()
        {
            var text = new StringBuilder("internal static class " + Name + "\n{\n");
            for (int i = 0; i < _payloads.Count; i++)
                text.Append("internal static readonly ushort[] _p").Append(i.ToString(CultureInfo.InvariantCulture))
                    .Append(" = new ushort[] {").Append(string.Join(",", _payloads[i].Select(v => v.ToString(CultureInfo.InvariantCulture))))
                    .AppendLine("};");
            text.AppendLine("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
            text.AppendLine("internal static int I(int state, int data) { return state ^ data; }");
            text.AppendLine("[global::System.Runtime.CompilerServices.MethodImpl(global::System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]");
            text.AppendLine("internal static string S(int state, ushort[] data) { unchecked { uint key=(uint)state; var chars=new char[data.Length]; for(int i=0;i<chars.Length;i++) { chars[i]=(char)(data[i]^key); key=key*1664525u+1013904223u+chars[i]; } return string.Intern(new string(chars)); } }");
            return text.AppendLine("}").ToString();
        }
    }
}
