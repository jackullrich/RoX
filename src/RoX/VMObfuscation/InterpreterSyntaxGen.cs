using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.Collections.Generic;
using System.Text;

namespace RoX.VMObfuscation
{
    public static class InterpreterSyntaxGen
    {
        public static (CompilationUnitSyntax unit, string className) Generate(VMOpcodeMapping mapping)
        {
            var className = "_" + RNG.NextString(12);
            var execName = "_" + RNG.NextString(8);

            var sb = new StringBuilder();
            sb.AppendLine("using System;");
            sb.AppendLine();
            sb.AppendLine($"internal static class {className}");
            sb.AppendLine("{");
            sb.AppendLine($"    internal static object {execName}(");
            sb.AppendLine("        byte[] bc,");
            sb.AppendLine("        byte[] key,");
            sb.AppendLine("        object[] args,");
            sb.AppendLine("        string[] strs,");
            sb.AppendLine("        Func<object[], object>[] ct,");
            sb.AppendLine("        Type[] types,");
            sb.AppendLine("        int[] ex,");
            sb.AppendLine("        int nLocals,");
            sb.AppendLine("        int maxStack)");
            sb.AppendLine("    {");
            sb.AppendLine("        var _bc = new byte[bc.Length];");
            sb.AppendLine("        for (int _i = 0; _i < bc.Length; _i++) _bc[_i] = (byte)(bc[_i] ^ key[_i]);");
            sb.AppendLine("        var _s = new object[maxStack];");
            sb.AppendLine("        var _l = new object[nLocals];");
            sb.AppendLine("        int _sp = 0;");
            sb.AppendLine("        int _ip = 0;");
            sb.AppendLine();
            sb.AppendLine("        while (_ip < _bc.Length)");
            sb.AppendLine("        {");
            sb.AppendLine("            try");
            sb.AppendLine("            {");
            sb.AppendLine("                while (_ip < _bc.Length)");
            sb.AppendLine("                {");
            sb.AppendLine("                    byte _op = _bc[_ip++];");
            sb.AppendLine("                    switch (_op)");
            sb.AppendLine("                    {");

            var dict = mapping.ToDictionary();
            EmitDiverseInstructions(sb, mapping);

            // LDC_I4 - 4 byte big-endian int
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_I4]}:");
            sb.AppendLine("                            _s[_sp++] = (_bc[_ip] << 24) | (_bc[_ip+1] << 16) | (_bc[_ip+2] << 8) | _bc[_ip+3];");
            sb.AppendLine("                            _ip += 4;");
            sb.AppendLine("                            break;");

            // LDC_I8 - 8 byte big-endian long
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_I8]}:");
            sb.AppendLine("                            { long _v = 0; for (int _j = 0; _j < 8; _j++) _v = (_v << 8) | _bc[_ip + _j]; _s[_sp++] = _v; _ip += 8; }");
            sb.AppendLine("                            break;");

            // LDC_R8 - 8 byte big-endian double
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_R8]}:");
            sb.AppendLine("                            { var _b = new byte[8]; for (int _j = 0; _j < 8; _j++) _b[7 - _j] = _bc[_ip + _j]; _s[_sp++] = BitConverter.ToDouble(_b, 0); _ip += 8; }");
            sb.AppendLine("                            break;");

            // LDC_R4 - 4 byte big-endian float
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_R4]}:");
            sb.AppendLine("                            { var _b = new byte[4]; for (int _j = 0; _j < 4; _j++) _b[3 - _j] = _bc[_ip + _j]; _s[_sp++] = BitConverter.ToSingle(_b, 0); _ip += 4; }");
            sb.AppendLine("                            break;");

            // LDC_STR - 2 byte index
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_STR]}:");
            sb.AppendLine("                            _s[_sp++] = strs[(_bc[_ip] << 8) | _bc[_ip+1]];");
            sb.AppendLine("                            _ip += 2;");
            sb.AppendLine("                            break;");

            // LDC_TRUE, LDC_FALSE, LDC_NULL
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_TRUE]}: _s[_sp++] = true; break;");
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_FALSE]}: _s[_sp++] = false; break;");
            sb.AppendLine($"                        case {dict[VMOpcode.LDC_NULL]}: _s[_sp++] = null; break;");

            // LDLOC, STLOC
            sb.AppendLine($"                        case {dict[VMOpcode.LDLOC]}: _s[_sp++] = _l[_bc[_ip++]]; break;");
            sb.AppendLine($"                        case {dict[VMOpcode.STLOC]}: _l[_bc[_ip++]] = _s[--_sp]; break;");

            // LDARG, STARG
            sb.AppendLine($"                        case {dict[VMOpcode.LDARG]}: _s[_sp++] = args[_bc[_ip++]]; break;");
            sb.AppendLine($"                        case {dict[VMOpcode.STARG]}: args[_bc[_ip++]] = _s[--_sp]; break;");

            // Arithmetic - runtime type dispatch using if-else (C# 7.3 compatible)
            EmitArithmeticOp(sb, dict[VMOpcode.ADD], "+");
            EmitArithmeticOp(sb, dict[VMOpcode.SUB], "-");
            EmitArithmeticOp(sb, dict[VMOpcode.MUL], "*");
            EmitArithmeticOp(sb, dict[VMOpcode.DIV], "/");
            EmitArithmeticOp(sb, dict[VMOpcode.MOD], "%");

            // NEG
            sb.AppendLine($"                        case {dict[VMOpcode.NEG]}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                var _v = _s[_sp - 1];");
            sb.AppendLine("                                if (_v is int _vi) _s[_sp - 1] = -_vi;");
            sb.AppendLine("                                else if (_v is long _vl) _s[_sp - 1] = -_vl;");
            sb.AppendLine("                                else if (_v is double _vd) _s[_sp - 1] = -_vd;");
            sb.AppendLine("                                else if (_v is float _vf) _s[_sp - 1] = -_vf;");
            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");

            // Bitwise
            EmitBitwiseOp(sb, dict[VMOpcode.AND], "&");
            EmitBitwiseOp(sb, dict[VMOpcode.OR], "|");
            EmitBitwiseOp(sb, dict[VMOpcode.XOR], "^");

            // NOT
            sb.AppendLine($"                        case {dict[VMOpcode.NOT]}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                var _v = _s[_sp - 1];");
            sb.AppendLine("                                if (_v is int _vi) _s[_sp - 1] = ~_vi;");
            sb.AppendLine("                                else if (_v is long _vl) _s[_sp - 1] = ~_vl;");
            sb.AppendLine("                                else if (_v is bool _vb) _s[_sp - 1] = !_vb;");
            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");

            // SHL, SHR
            sb.AppendLine($"                        case {dict[VMOpcode.SHL]}:");
            sb.AppendLine("                            { var _r = _s[--_sp]; var _lv = _s[_sp - 1]; if (_lv is int _vi) _s[_sp - 1] = _vi << (int)_r; else if (_lv is long _vl) _s[_sp - 1] = _vl << (int)_r; }");
            sb.AppendLine("                            break;");

            sb.AppendLine($"                        case {dict[VMOpcode.SHR]}:");
            sb.AppendLine("                            { var _r = _s[--_sp]; var _lv = _s[_sp - 1]; if (_lv is int _vi) _s[_sp - 1] = _vi >> (int)_r; else if (_lv is long _vl) _s[_sp - 1] = _vl >> (int)_r; }");
            sb.AppendLine("                            break;");

            // Comparison
            EmitComparisonOp(sb, dict[VMOpcode.CEQ], "==");
            EmitComparisonOp(sb, dict[VMOpcode.CNE], "!=");
            EmitReferenceComparisonOp(sb, dict[VMOpcode.CEQ_REF], negate: false);
            EmitReferenceComparisonOp(sb, dict[VMOpcode.CNE_REF], negate: true);
            EmitComparisonOp(sb, dict[VMOpcode.CGT], ">");
            EmitComparisonOp(sb, dict[VMOpcode.CGE], ">=");
            EmitComparisonOp(sb, dict[VMOpcode.CLT], "<");
            EmitComparisonOp(sb, dict[VMOpcode.CLE], "<=");

            // BR - unconditional branch (2-byte absolute)
            sb.AppendLine($"                        case {dict[VMOpcode.BR]}:");
            sb.AppendLine("                            _ip = (_bc[_ip] << 8) | _bc[_ip + 1];");
            sb.AppendLine("                            break;");

            // BRTRUE
            sb.AppendLine($"                        case {dict[VMOpcode.BRTRUE]}:");
            sb.AppendLine("                            { int _t = (_bc[_ip] << 8) | _bc[_ip + 1]; _ip += 2; var _v = _s[--_sp]; if (_v is bool _bv ? _bv : _v != null) _ip = _t; }");
            sb.AppendLine("                            break;");

            // BRFALSE
            sb.AppendLine($"                        case {dict[VMOpcode.BRFALSE]}:");
            sb.AppendLine("                            { int _t = (_bc[_ip] << 8) | _bc[_ip + 1]; _ip += 2; var _v = _s[--_sp]; if (_v is bool _bv ? !_bv : _v == null) _ip = _t; }");
            sb.AppendLine("                            break;");

            // CONV_I4
            sb.AppendLine($"                        case {dict[VMOpcode.CONV_I4]}:");
            sb.AppendLine("                            _s[_sp - 1] = Convert.ToInt32(_s[_sp - 1]);");
            sb.AppendLine("                            break;");

            // CONV_I8
            sb.AppendLine($"                        case {dict[VMOpcode.CONV_I8]}:");
            sb.AppendLine("                            _s[_sp - 1] = Convert.ToInt64(_s[_sp - 1]);");
            sb.AppendLine("                            break;");

            // CONV_R8
            sb.AppendLine($"                        case {dict[VMOpcode.CONV_R8]}:");
            sb.AppendLine("                            _s[_sp - 1] = Convert.ToDouble(_s[_sp - 1]);");
            sb.AppendLine("                            break;");

            // CONV_R4
            sb.AppendLine($"                        case {dict[VMOpcode.CONV_R4]}:");
            sb.AppendLine("                            _s[_sp - 1] = Convert.ToSingle(_s[_sp - 1]);");
            sb.AppendLine("                            break;");

            // CONV_BOOL
            sb.AppendLine($"                        case {dict[VMOpcode.CONV_BOOL]}:");
            sb.AppendLine("                            _s[_sp - 1] = Convert.ToBoolean(_s[_sp - 1]);");
            sb.AppendLine("                            break;");

            // CALL - 2-byte table index + 1-byte argCount, pushes result
            sb.AppendLine($"                        case {dict[VMOpcode.CALL]}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                int _ci = (_bc[_ip] << 8) | _bc[_ip + 1]; _ip += 2;");
            sb.AppendLine("                                int _ac = _bc[_ip++];");
            sb.AppendLine("                                var _ca = new object[_ac];");
            sb.AppendLine("                                for (int _j = _ac - 1; _j >= 0; _j--) _ca[_j] = _s[--_sp];");
            sb.AppendLine("                                _s[_sp++] = ct[_ci](_ca);");
            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");

            // CALLVOID - same but doesn't push result
            sb.AppendLine($"                        case {dict[VMOpcode.CALLVOID]}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                int _ci = (_bc[_ip] << 8) | _bc[_ip + 1]; _ip += 2;");
            sb.AppendLine("                                int _ac = _bc[_ip++];");
            sb.AppendLine("                                var _ca = new object[_ac];");
            sb.AppendLine("                                for (int _j = _ac - 1; _j >= 0; _j--) _ca[_j] = _s[--_sp];");
            sb.AppendLine("                                ct[_ci](_ca);");
            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");

            // NEWARR
            sb.AppendLine($"                        case {dict[VMOpcode.NEWARR]}:");
            sb.AppendLine("                            { int _ti = (_bc[_ip] << 8) | _bc[_ip + 1]; _ip += 2; int _len = (int)_s[--_sp]; _s[_sp++] = Array.CreateInstance(types[_ti], _len); }");
            sb.AppendLine("                            break;");

            // LDELEM
            sb.AppendLine($"                        case {dict[VMOpcode.LDELEM]}:");
            sb.AppendLine("                            { var _idx = (int)_s[--_sp]; var _arr = (Array)_s[--_sp]; _s[_sp++] = _arr.GetValue(_idx); }");
            sb.AppendLine("                            break;");

            // STELEM
            sb.AppendLine($"                        case {dict[VMOpcode.STELEM]}:");
            sb.AppendLine("                            { var _val = _s[--_sp]; var _idx = (int)_s[--_sp]; var _arr = (Array)_s[--_sp]; _arr.SetValue(_val, _idx); }");
            sb.AppendLine("                            break;");

            // LDLEN
            sb.AppendLine($"                        case {dict[VMOpcode.LDLEN]}:");
            sb.AppendLine("                            _s[_sp - 1] = ((Array)_s[_sp - 1]).Length;");
            sb.AppendLine("                            break;");

            // DUP, POP
            sb.AppendLine($"                        case {dict[VMOpcode.DUP]}: _s[_sp] = _s[_sp - 1]; _sp++; break;");
            sb.AppendLine($"                        case {dict[VMOpcode.POP]}: _sp--; break;");

            // RET, RET_VOID
            sb.AppendLine($"                        case {dict[VMOpcode.RET]}: return _s[--_sp];");
            sb.AppendLine($"                        case {dict[VMOpcode.RET_VOID]}: return null;");

            // THROW
            sb.AppendLine($"                        case {dict[VMOpcode.THROW]}: throw (Exception)_s[--_sp];");

            // NOP
            sb.AppendLine($"                        case {dict[VMOpcode.NOP]}: break;");

            sb.AppendLine("                        default: break;");
            sb.AppendLine("                    }");
            sb.AppendLine("                }");
            sb.AppendLine("            }");

            // Exception handler
            sb.AppendLine("            catch (Exception _ex)");
            sb.AppendLine("            {");
            sb.AppendLine("                int _fip = _ip - 1;");
            sb.AppendLine("                int _hi = -1;");
            sb.AppendLine("                for (int _k = 0; _k < ex.Length; _k += 5)");
            sb.AppendLine("                {");
            sb.AppendLine("                    if (_fip >= ex[_k] && _fip < ex[_k + 1])");
            sb.AppendLine("                    {");
            sb.AppendLine("                        if (ex[_k + 4] < 0 || types[ex[_k + 4]].IsInstanceOfType(_ex))");
            sb.AppendLine("                        {");
            // Nested handlers are emitted before their enclosing handlers. Selecting
            // the first match also keeps split finally ranges from outranking a nested
            // typed catch merely because one split range happens to be shorter.
            sb.AppendLine("                            _hi = _k; break;");
            sb.AppendLine("                        }");
            sb.AppendLine("                    }");
            sb.AppendLine("                }");
            sb.AppendLine("                if (_hi < 0) throw;");
            sb.AppendLine("                _sp = 0;");
            sb.AppendLine("                _s[_sp++] = _ex;");
            sb.AppendLine("                _ip = ex[_hi + 2];");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("        return null;");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            var source = sb.ToString();
            var unit = SyntaxFactory.ParseCompilationUnit(source).NormalizeWhitespace();

            return (unit, className);
        }

        private static void EmitDiverseInstructions(StringBuilder sb, VMOpcodeMapping mapping)
        {
            if (mapping.ZigZagI4 is not byte zigzag || mapping.MaskedI4 is not byte masked) return;
            sb.AppendLine($"                        case {zigzag}:");
            sb.AppendLine("                            { uint _u = (uint)_bc[_ip] | ((uint)_bc[_ip+1] << 8) | ((uint)_bc[_ip+2] << 16) | ((uint)_bc[_ip+3] << 24); _s[_sp++] = ((int)(_u >> 1)) ^ -((int)(_u & 1u)); _ip += 4; }");
            sb.AppendLine("                            break;");
            sb.AppendLine($"                        case {masked}:");
            string mask = mapping.ImmediateMask.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u";
            int rotation = mapping.ImmediateRotation;
            sb.AppendLine($"                            {{ uint _u = ((uint)_bc[_ip] << 24) | ((uint)_bc[_ip+1] << 16) | ((uint)_bc[_ip+2] << 8) | _bc[_ip+3]; _u = (_u >> {rotation}) | (_u << {32 - rotation}); _s[_sp++] = unchecked((int)(_u ^ {mask} ^ (uint)(_ip-1))); _ip += 4; }}");
            sb.AppendLine("                            break;");
            foreach (var alias in mapping.RelativeBranches)
            {
                sb.AppendLine($"                        case {alias.Value}:");
                const string target = "int _t = (_ip + 2 + ((_bc[_ip] << 8) | _bc[_ip+1])) & 65535;";
                if (alias.Key == VMOpcode.BR)
                    sb.AppendLine("                            { " + target + " _ip = _t; }");
                else
                {
                    string condition = alias.Key == VMOpcode.BRTRUE ? "_v is bool _bv ? _bv : _v != null" : "_v is bool _bv ? !_bv : _v == null";
                    sb.AppendLine("                            { " + target + " _ip += 2; var _v = _s[--_sp]; if (" + condition + ") _ip = _t; }");
                }
                sb.AppendLine("                            break;");
            }
        }

        private static void EmitArithmeticOp(StringBuilder sb, byte opByte, string op)
        {
            sb.AppendLine($"                        case {opByte}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                var _r = _s[--_sp]; var _lv = _s[_sp - 1];");
            sb.AppendLine($"                                if (_lv is int _li && _r is int _ri) _s[_sp - 1] = (object)(_li {op} _ri);");
            sb.AppendLine($"                                else if (_lv is long _ll && _r is long _rl) _s[_sp - 1] = (object)(_ll {op} _rl);");
            sb.AppendLine($"                                else if (_lv is double _ld && _r is double _rd) _s[_sp - 1] = (object)(_ld {op} _rd);");
            sb.AppendLine($"                                else if (_lv is float _lf && _r is float _rf) _s[_sp - 1] = (object)(_lf {op} _rf);");
            sb.AppendLine($"                                else if (_lv is int _li2 && _r is long _rl2) _s[_sp - 1] = (object)((long)_li2 {op} _rl2);");
            sb.AppendLine($"                                else if (_lv is long _ll2 && _r is int _ri2) _s[_sp - 1] = (object)(_ll2 {op} (long)_ri2);");
            sb.AppendLine($"                                else if (_lv is int _li3 && _r is double _rd2) _s[_sp - 1] = (object)((double)_li3 {op} _rd2);");
            sb.AppendLine($"                                else if (_lv is double _ld2 && _r is int _ri3) _s[_sp - 1] = (object)(_ld2 {op} (double)_ri3);");
            sb.AppendLine($"                                else _s[_sp - 1] = (object)(Convert.ToDouble(_lv) {op} Convert.ToDouble(_r));");
            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");
        }

        private static void EmitBitwiseOp(StringBuilder sb, byte opByte, string op)
        {
            sb.AppendLine($"                        case {opByte}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                var _r = _s[--_sp]; var _lv = _s[_sp - 1];");
            sb.AppendLine($"                                if (_lv is int _li && _r is int _ri) _s[_sp - 1] = (object)(_li {op} _ri);");
            sb.AppendLine($"                                else if (_lv is long _ll && _r is long _rl) _s[_sp - 1] = (object)(_ll {op} _rl);");
            sb.AppendLine($"                                else if (_lv is bool _lb && _r is bool _rb) _s[_sp - 1] = (object)(_lb {op} _rb);");
            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");
        }

        private static void EmitComparisonOp(StringBuilder sb, byte opByte, string op)
        {
            sb.AppendLine($"                        case {opByte}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                var _r = _s[--_sp]; var _lv = _s[_sp - 1];");

            if (op == "==" || op == "!=")
            {
                sb.AppendLine($"                                _s[_sp - 1] = (object)(object.Equals(_lv, _r){(op == "!=" ? " == false" : "")});");
            }
            else
            {
                sb.AppendLine($"                                if (_lv is int _li && _r is int _ri) _s[_sp - 1] = (object)(_li {op} _ri);");
                sb.AppendLine($"                                else if (_lv is long _ll && _r is long _rl) _s[_sp - 1] = (object)(_ll {op} _rl);");
                sb.AppendLine($"                                else if (_lv is double _ld && _r is double _rd) _s[_sp - 1] = (object)(_ld {op} _rd);");
                sb.AppendLine($"                                else if (_lv is float _lf && _r is float _rf) _s[_sp - 1] = (object)(_lf {op} _rf);");
                sb.AppendLine($"                                else if (_lv is int _li2 && _r is long _rl2) _s[_sp - 1] = (object)((long)_li2 {op} _rl2);");
                sb.AppendLine($"                                else if (_lv is long _ll2 && _r is int _ri2) _s[_sp - 1] = (object)(_ll2 {op} (long)_ri2);");
                sb.AppendLine($"                                else _s[_sp - 1] = (object)(System.Collections.Comparer.Default.Compare(_lv, _r) {op} 0);");
            }

            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");
        }

        private static void EmitReferenceComparisonOp(StringBuilder sb, byte opByte, bool negate)
        {
            sb.AppendLine($"                        case {opByte}:");
            sb.AppendLine("                            {");
            sb.AppendLine("                                var _r = _s[--_sp]; var _lv = _s[_sp - 1];");
            sb.AppendLine($"                                _s[_sp - 1] = (object){(negate ? "!" : "")}object.ReferenceEquals(_lv, _r);");
            sb.AppendLine("                            }");
            sb.AppendLine("                            break;");
        }
    }
}
