using System;
using System.Collections.Generic;

namespace ProcessorEmulator.Arm
{
    public interface IArmBus
    {
        uint Read32(uint pa);
        void Write32(uint pa, uint v);
        byte Read8(uint pa);
        void Write8(uint pa, byte v);
        ushort Read16(uint pa);
        void Write16(uint pa, ushort v);
        uint Cntfrq { get; }
        ulong Cntpct { get; }
    }

    public enum ArmMode : uint { Usr = 0x10, Fiq = 0x11, Irq = 0x12, Svc = 0x13, Mon = 0x16, Abt = 0x17, Hyp = 0x1A, Und = 0x1B, Sys = 0x1F }

    public sealed class ArmV7Core
    {
        public readonly uint[] R = new uint[16];
        public uint Cpsr = (uint)ArmMode.Svc | 0xC0;
        readonly Dictionary<ArmMode, (uint sp, uint lr, uint spsr)> _bank = new();
        readonly uint[] _usrHi = new uint[5], _fiqHi = new uint[5];
        readonly IArmBus _bus;
        public IArmBus Bus => _bus;
        public long Steps { get; private set; }
        public event Action<string>? Log;
        public string LastUnimpl = "";
        public uint LastUnimplPc;
        public uint LastUnimplInsn;
        public bool Stopped;
        public string StopReason = "";
        readonly ArmCp15 _cp15;
        bool _carry;

        public ArmV7Core(IArmBus bus)
        {
            _bus = bus;
            _cp15 = new ArmCp15(bus);
        }

        public ArmMode Mode => (ArmMode)(Cpsr & 0x1F);
        public bool Thumb => (Cpsr & 0x20) != 0;
        bool N { get => (Cpsr & 0x80000000) != 0; set => Cpsr = value ? Cpsr | 0x80000000u : Cpsr & ~0x80000000u; }
        bool Z { get => (Cpsr & 0x40000000) != 0; set => Cpsr = value ? Cpsr | 0x40000000u : Cpsr & ~0x40000000u; }
        bool C { get => (Cpsr & 0x20000000) != 0; set => Cpsr = value ? Cpsr | 0x20000000u : Cpsr & ~0x20000000u; }
        bool V { get => (Cpsr & 0x10000000) != 0; set => Cpsr = value ? Cpsr | 0x10000000u : Cpsr & ~0x10000000u; }
        public ArmCp15 Cp15 => _cp15;

        public void BootLinux(uint entry, uint dtbPhys)
        {
            Array.Clear(R, 0, 16);
            R[1] = 0xFFFFFFFF; R[2] = dtbPhys; R[15] = entry;
            Cpsr = (uint)ArmMode.Svc | 0xC0;
            Stopped = false; StopReason = ""; LastUnimpl = "";
            _cp15.Reset();
        }

        public void SwitchMode(ArmMode to)
        {
            ArmMode from = Mode;
            if (from == to) return;
            _bank[Norm(from)] = (R[13], R[14], _bank.TryGetValue(Norm(from), out var b) ? b.spsr : 0);
            if (from == ArmMode.Fiq) { Array.Copy(R, 8, _fiqHi, 0, 5); Array.Copy(_usrHi, 0, R, 8, 5); }
            if (to == ArmMode.Fiq) { Array.Copy(R, 8, _usrHi, 0, 5); Array.Copy(_fiqHi, 0, R, 8, 5); }
            if (_bank.TryGetValue(Norm(to), out var nb)) { R[13] = nb.sp; R[14] = nb.lr; }
            Cpsr = (Cpsr & ~0x1Fu) | (uint)to;
        }
        static ArmMode Norm(ArmMode m) => m == ArmMode.Sys ? ArmMode.Usr : m;

        public bool CondPassed(uint cond) => cond switch
        {
            0x0 => Z, 0x1 => !Z, 0x2 => C, 0x3 => !C, 0x4 => N, 0x5 => !N, 0x6 => V, 0x7 => !V,
            0x8 => C && !Z, 0x9 => !C || Z, 0xA => N == V, 0xB => N != V,
            0xC => !Z && N == V, 0xD => Z || N != V, _ => true,
        };

        uint PcRead => R[15] + 4; // ARM: PC as Rn is instruction+8; R[15] already advanced by 4

        public void Step(int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (Stopped) return;
                Steps++;
                if (Thumb) { Unimpl(R[15], 0, "T32 (Thumb2 not implemented)"); return; }
                uint pc = R[15];
                uint insn;
                try { insn = _bus.Read32(Translate(pc, false)); }
                catch (Exception ex) { Stop("fetch " + ex.Message + $" pc=0x{pc:X8}"); return; }
                R[15] = pc + 4;
                uint cond = insn >> 28;
                if (cond != 0xF && !CondPassed(cond)) continue;
                if (!Exec(pc, insn, cond)) return;
            }
        }

        bool Exec(uint pc, uint insn, uint cond)
        {
            try
            {
                if (cond == 0xF) return ExecUncond(pc, insn);
                uint op1 = (insn >> 25) & 7;
                if ((insn & 0x0E000000) == 0x0A000000) { Branch(pc, insn); return true; }
                if ((insn & 0x0F000000) == 0x0F000000) { /* SVC */ R[14] = pc + 4; SwitchMode(ArmMode.Svc); _bank[ArmMode.Svc] = (R[13], R[14], Cpsr); R[15] = _cp15.Vbar + 8; return true; }
                if ((insn & 0x0FFFFFF0) == 0x012FFF10) { Bx(insn); return true; }
                if ((insn & 0x0FF000F0) == 0x01600010) { Clz(insn); return true; }
                if ((insn & 0x0FBF0FFF) == 0x010F0000) { Mrs(insn); return true; }
                if ((insn & 0x0FFFFFF0) == 0x0320F000) return true; // YIELD/WFE/WFI/SEV
                if ((insn & 0x0DB0F000) == 0x0120F000) { Msr(insn); return true; }
                if ((insn & 0x0FF00090) == 0x01000090 && ((insn >> 5) & 7) == 0) { Swp(insn); return true; }
                if ((insn & 0x0E000090) == 0x00000090 && ((insn >> 5) & 3) != 0) { ExtraLdSt(insn); return true; }
                if ((insn & 0x0FC000F0) == 0x00000090) { Mul(insn); return true; }
                if ((insn & 0x0F8000F0) == 0x00800090) { MulLong(insn); return true; }
                if ((insn & 0x0FE00000) == 0x0C400000 || (insn & 0x0FE00000) == 0x0C500000)
                    return ExecMrrc(pc, insn);
                if ((insn & 0x0F000010) == 0x0E000000) { return ExecCp15(pc, insn); }
                if ((insn & 0x0F000010) == 0x0E000010) { return ExecCp15(pc, insn); }
                if ((insn & 0x0FF000F0) == 0x01800090) { Strex(insn); return true; }
                if ((insn & 0x0FF000F0) == 0x01900090) { Ldrex(insn); return true; }
                if (op1 == 1 || ((insn & 0x0E000010) == 0 && op1 == 0))
                {
                    if ((insn & 0x0F900000) == 0x03000000) { MovwT(insn); return true; }
                    DataProc(insn); return true;
                }
                if (op1 == 2 || op1 == 3) { LdSt(insn); return true; }
                if (op1 == 4) { LdmStm(insn); return true; }
                if ((insn & 0x0FF000F0) == 0x06FF0000) { /* UDF */ Unimpl(pc, insn, "UDF"); return false; }
                Unimpl(pc, insn, "A32");
                return false;
            }
            catch (Exception ex)
            {
                Stop("exec " + ex.Message + $" pc=0x{pc:X8} insn=0x{insn:X8}");
                return false;
            }
        }

        bool ExecUncond(uint pc, uint insn)
        {
            // CPS / PLD / BLX imm / memory barriers / CLREX
            if ((insn & 0xFE000000) == 0xFA000000) { // BLX imm
                int off = (int)(insn << 8) >> 6;
                off |= (int)((insn >> 24) & 1) << 1;
                R[14] = pc + 4;
                R[15] = (uint)(pc + 8 + off);
                Cpsr |= 0x20; // Thumb — will stop next fetch
                return true;
            }
            if ((insn & 0xFFFFFDFF) == 0xF57FF01F || (insn & 0xFFF00000) == 0xF5700000)
                return true; // CLREX / DMB / DSB / ISB
            if ((insn & 0xFFF10020) == 0xF1000000) { // CPS
                uint imod = (insn >> 18) & 3;
                if ((insn & (1 << 17)) != 0) SwitchMode((ArmMode)(insn & 0x1F));
                if (imod == 2) Cpsr &= ~(((insn >> 6) & 7) << 6);
                if (imod == 3) Cpsr |= ((insn >> 6) & 7) << 6;
                return true;
            }
            Unimpl(pc, insn, "uncond");
            return false;
        }

        void Branch(uint pc, uint insn)
        {
            int off = (int)(insn << 8) >> 6;
            if ((insn & 0x01000000) != 0) R[14] = pc + 4;
            R[15] = (uint)(pc + 8 + off);
        }

        void Bx(uint insn)
        {
            uint rm = Reg(insn & 15);
            if ((insn & 0x20) != 0) R[14] = R[15];
            if ((rm & 1) != 0) { Cpsr |= 0x20; Unimpl(R[15] - 4, insn, "BX to Thumb"); return; }
            R[15] = rm & ~3u;
        }

        void Clz(uint insn)
        {
            uint rd = (insn >> 12) & 15, rm = insn & 15;
            uint v = Reg(rm);
            SetRd(rd, v == 0 ? 32 : (uint)System.Numerics.BitOperations.LeadingZeroCount(v));
        }

        void Mrs(uint insn)
        {
            uint rd = (insn >> 12) & 15;
            uint v = (insn & (1 << 22)) != 0 && _bank.TryGetValue(Norm(Mode), out var b) ? b.spsr : Cpsr;
            SetRd(rd, v);
        }

        void Msr(uint insn)
        {
            uint mask = (insn >> 16) & 15;
            uint v = (insn & (1 << 25)) != 0 ? Imm12(insn, out _) : Reg(insn & 15);
            uint m = 0;
            if ((mask & 8) != 0) m |= 0xFF000000;
            if ((mask & 1) != 0) m |= 0x000000FF;
            if ((insn & (1 << 22)) != 0)
            {
                var n = Norm(Mode);
                var b = _bank.TryGetValue(n, out var x) ? x : default;
                _bank[n] = (b.sp, b.lr, (b.spsr & ~m) | (v & m));
            }
            else
            {
                uint next = (Cpsr & ~m) | (v & m);
                var to = (ArmMode)(next & 0x1F);
                if (to != Mode && (mask & 1) != 0) SwitchMode(to);
                Cpsr = next;
            }
        }

        void MovwT(uint insn)
        {
            uint rd = (insn >> 12) & 15;
            uint imm = ((insn >> 16) & 0xF) << 12 | (insn & 0xFFF);
            if ((insn & (1 << 22)) != 0)
                SetRd(rd, (Reg(rd) & 0xFFFFu) | (imm << 16)); // MOVT
            else
                SetRd(rd, imm); // MOVW
        }

        void DataProc(uint insn)
        {
            uint opcode = (insn >> 21) & 0xF;
            uint rn = (insn >> 16) & 15, rd = (insn >> 12) & 15;
            bool s = (insn & (1 << 20)) != 0;
            uint op2 = (insn & (1 << 25)) != 0 ? Imm12(insn, out _carry) : ShiftReg(insn, out _carry);
            uint a = rn == 15 ? PcRead : R[rn];
            uint result = 0;
            bool write = true, setC = _carry, ov = V;
            switch (opcode)
            {
                case 0x0: result = a & op2; break;
                case 0x1: result = a ^ op2; break;
                case 0x2: result = Sub(a, op2, true, out setC, out ov); break;
                case 0x3: result = Sub(op2, a, true, out setC, out ov); break;
                case 0x4: result = Add(a, op2, false, out setC, out ov); break;
                case 0x5: result = Add(a, op2, C, out setC, out ov); break;
                case 0x6: result = Sub(a, op2, C, out setC, out ov); break;
                case 0x7: result = Sub(op2, a, C, out setC, out ov); break;
                case 0x8: result = a & op2; write = false; break; // TST
                case 0x9: result = a ^ op2; write = false; break; // TEQ
                case 0xA: result = Sub(a, op2, true, out setC, out ov); write = false; break; // CMP
                case 0xB: result = Add(a, op2, false, out setC, out ov); write = false; break; // CMN
                case 0xC: result = a | op2; break;
                case 0xD: result = op2; break; // MOV
                case 0xE: result = a & ~op2; break;
                case 0xF: result = ~op2; break;
            }
            if (write) SetRd(rd, result);
            if (s)
            {
                if (rd == 15 && write) { /* restore SPSR if in exception — skip */ }
                else
                {
                    N = (result & 0x80000000) != 0;
                    Z = result == 0;
                    if (opcode >= 2 && opcode <= 7 || opcode == 0xA || opcode == 0xB)
                    { C = setC; V = ov; }
                    else if (opcode == 0x0 || opcode == 0x1 || opcode == 0x8 || opcode == 0x9 || opcode == 0xC || opcode == 0xD || opcode == 0xE || opcode == 0xF)
                        C = setC;
                }
            }
        }

        static uint Add(uint a, uint b, bool cin, out bool cout, out bool ov)
        {
            ulong r = (ulong)a + b + (cin ? 1u : 0);
            uint res = (uint)r;
            cout = r > 0xFFFFFFFFUL;
            ov = ((~(a ^ b) & (a ^ res)) & 0x80000000) != 0;
            return res;
        }
        static uint Sub(uint a, uint b, bool cin, out bool cout, out bool ov)
        {
            // cin true means "not borrow" for ARM SBC/SUB (SUB uses cin=1)
            ulong r = (ulong)a + (uint)~b + (cin ? 1u : 0);
            uint res = (uint)r;
            cout = r > 0xFFFFFFFFUL;
            ov = (((a ^ b) & (a ^ res)) & 0x80000000) != 0;
            return res;
        }

        uint Imm12(uint insn, out bool carry)
        {
            uint imm = insn & 0xFF;
            int rot = (int)((insn >> 8) & 0xF) * 2;
            uint r = rot == 0 ? imm : (imm >> rot) | (imm << (32 - rot));
            carry = rot == 0 ? C : (r & 0x80000000) != 0;
            return r;
        }

        uint ShiftReg(uint insn, out bool carry)
        {
            uint rm = Reg(insn & 15);
            uint stype = (insn >> 5) & 3;
            int amount;
            if ((insn & (1 << 4)) != 0)
            {
                amount = (int)(Reg((insn >> 8) & 15) & 0xFF);
                if (amount == 0) { carry = C; return rm; }
            }
            else amount = (int)((insn >> 7) & 31);
            return Shift(rm, stype, amount, (insn & (1 << 4)) != 0, out carry);
        }

        uint Shift(uint v, uint stype, int amount, bool reg, out bool carry)
        {
            carry = C;
            if (!reg && amount == 0)
            {
                if (stype == 0) { carry = C; return v; } // LSL #0
                if (stype == 1) { carry = (v & 1) != 0; return 0; } // LSR #32
                if (stype == 2) { carry = (v & 0x80000000) != 0; return (v & 0x80000000) != 0 ? 0xFFFFFFFF : 0; }
                carry = (v & 1) != 0; return (C ? 0x80000000u : 0) | (v >> 1); // RRX
            }
            if (amount == 0) { carry = C; return v; }
            amount &= 255;
            if (stype == 0)
            {
                if (amount >= 32) { carry = amount == 32 && (v & 1) != 0; return 0; }
                carry = ((v >> (32 - amount)) & 1) != 0; return v << amount;
            }
            if (stype == 1)
            {
                if (amount >= 32) { carry = amount == 32 && (v & 0x80000000) != 0; return 0; }
                carry = ((v >> (amount - 1)) & 1) != 0; return v >> amount;
            }
            if (stype == 2)
            {
                int s = (int)v;
                if (amount >= 32) { carry = s < 0; return s < 0 ? 0xFFFFFFFF : 0; }
                carry = ((v >> (amount - 1)) & 1) != 0; return (uint)(s >> amount);
            }
            amount &= 31;
            if (amount == 0) { carry = (v & 0x80000000) != 0; return v; }
            carry = ((v >> (amount - 1)) & 1) != 0;
            return (v >> amount) | (v << (32 - amount));
        }

        void Mul(uint insn)
        {
            uint rd = (insn >> 16) & 15, rn = (insn >> 12) & 15, rs = (insn >> 8) & 15, rm = insn & 15;
            uint r = (uint)((int)Reg(rm) * (int)Reg(rs));
            if ((insn & (1 << 21)) != 0) r += Reg(rn); // MLA
            SetRd(rd, r);
            if ((insn & (1 << 20)) != 0) { N = (r & 0x80000000) != 0; Z = r == 0; }
        }

        void MulLong(uint insn)
        {
            uint rdhi = (insn >> 16) & 15, rdlo = (insn >> 12) & 15, rs = (insn >> 8) & 15, rm = insn & 15;
            bool u = (insn & (1 << 22)) != 0;
            bool a = (insn & (1 << 21)) != 0;
            ulong r = u ? (ulong)Reg(rm) * Reg(rs) : (ulong)((long)(int)Reg(rm) * (int)Reg(rs));
            if (a) r += ((ulong)Reg(rdhi) << 32) | Reg(rdlo);
            SetRd(rdlo, (uint)r); SetRd(rdhi, (uint)(r >> 32));
            if ((insn & (1 << 20)) != 0) { N = (r & 0x8000000000000000UL) != 0; Z = r == 0; }
        }

        void LdSt(uint insn)
        {
            bool imm = (insn & (1 << 25)) == 0;
            bool p = (insn & (1 << 24)) != 0, u = (insn & (1 << 23)) != 0, b = (insn & (1 << 22)) != 0;
            bool w = (insn & (1 << 21)) != 0, l = (insn & (1 << 20)) != 0;
            uint rn = (insn >> 16) & 15, rd = (insn >> 12) & 15;
            uint baseA = rn == 15 ? PcRead : R[rn];
            uint off = imm ? insn & 0xFFF : ShiftReg(insn, out _);
            uint addr = p ? (u ? baseA + off : baseA - off) : baseA;
            uint pa = Translate(addr, !l);
            if (l)
            {
                uint v = b ? _bus.Read8(pa) : _bus.Read32(pa);
                SetRd(rd, v);
            }
            else
            {
                uint v = rd == 15 ? PcRead : R[rd];
                if (b) _bus.Write8(pa, (byte)v); else _bus.Write32(pa, v);
            }
            if (!p) addr = u ? baseA + off : baseA - off;
            if ((!p || w) && rn != 15) R[rn] = addr;
        }

        void ExtraLdSt(uint insn)
        {
            bool p = (insn & (1 << 24)) != 0, u = (insn & (1 << 23)) != 0, w = (insn & (1 << 21)) != 0, l = (insn & (1 << 20)) != 0;
            uint rn = (insn >> 16) & 15, rd = (insn >> 12) & 15;
            uint off = (insn & (1 << 22)) != 0 ? ((insn >> 4) & 0xF0) | (insn & 0xF) : Reg(insn & 15);
            uint baseA = rn == 15 ? PcRead : R[rn];
            uint addr = p ? (u ? baseA + off : baseA - off) : baseA;
            uint pa = Translate(addr, !l);
            uint op = (insn >> 5) & 3;
            if (op == 1) // STRH / LDRH
            {
                if (l) SetRd(rd, _bus.Read16(pa));
                else _bus.Write16(pa, (ushort)Reg(rd));
            }
            else if (op == 2) // LDRSB (L=1) / LDRD (L=0)
            {
                if (l) SetRd(rd, (uint)(sbyte)_bus.Read8(pa));
                else
                {
                    SetRd(rd, _bus.Read32(pa));
                    SetRd(rd + 1, _bus.Read32(Translate(addr + 4, false)));
                }
            }
            else // LDRSH (L=1) / STRD (L=0)
            {
                if (l) SetRd(rd, (uint)(short)_bus.Read16(pa));
                else
                {
                    _bus.Write32(pa, Reg(rd));
                    _bus.Write32(Translate(addr + 4, true), Reg(rd + 1));
                }
            }
            if (!p) addr = u ? baseA + off : baseA - off;
            if ((!p || w) && rn != 15) R[rn] = addr;
        }

        void LdmStm(uint insn)
        {
            bool p = (insn & (1 << 24)) != 0, u = (insn & (1 << 23)) != 0, s = (insn & (1 << 22)) != 0;
            bool w = (insn & (1 << 21)) != 0, l = (insn & (1 << 20)) != 0;
            uint rn = (insn >> 16) & 15;
            uint list = insn & 0xFFFF;
            int n = 0; for (int i = 0; i < 16; i++) if ((list & (1u << i)) != 0) n++;
            uint addr = R[rn];
            if (p && u) addr += 4;
            if (p && !u) addr -= (uint)(n * 4);
            if (!p && !u) addr -= (uint)(n * 4);
            uint start = addr;
            for (int i = 0; i < 16; i++)
            {
                if ((list & (1u << i)) == 0) continue;
                uint pa = Translate(addr, !l);
                if (l) { if (i == 15) R[15] = _bus.Read32(pa) & ~1u; else R[i] = _bus.Read32(pa); }
                else _bus.Write32(pa, i == 15 ? PcRead : R[i]);
                addr += 4;
            }
            if (w) R[rn] = u ? R[rn] + (uint)(n * 4) : R[rn] - (uint)(n * 4);
            _ = start; _ = s;
        }

        void Swp(uint insn)
        {
            uint rn = (insn >> 16) & 15, rd = (insn >> 12) & 15, rm = insn & 15;
            uint pa = Translate(R[rn], true);
            bool b = (insn & (1 << 22)) != 0;
            uint old = b ? _bus.Read8(pa) : _bus.Read32(pa);
            if (b) _bus.Write8(pa, (byte)Reg(rm)); else _bus.Write32(pa, Reg(rm));
            SetRd(rd, old);
        }

        void Ldrex(uint insn)
        {
            uint rn = (insn >> 16) & 15, rd = (insn >> 12) & 15;
            SetRd(rd, _bus.Read32(Translate(R[rn], false)));
        }
        void Strex(uint insn)
        {
            uint rn = (insn >> 16) & 15, rd = (insn >> 12) & 15, rm = insn & 15;
            _bus.Write32(Translate(R[rn], true), Reg(rm));
            SetRd(rd, 0);
        }

        bool ExecCp15(uint pc, uint insn)
        {
            uint coproc = (insn >> 8) & 15;
            if (coproc != 15) { Unimpl(pc, insn, "coproc " + coproc); return false; }
            bool load = (insn & (1 << 20)) != 0; // MRC
            uint crn = (insn >> 16) & 15, rd = (insn >> 12) & 15, opc1 = (insn >> 21) & 7;
            uint crm = insn & 15, opc2 = (insn >> 5) & 7;
            if (load) SetRd(rd, _cp15.Mrc(opc1, crn, crm, opc2));
            else _cp15.Mcr(opc1, crn, crm, opc2, Reg(rd));
            return true;
        }

        bool ExecMrrc(uint pc, uint insn)
        {
            uint coproc = (insn >> 8) & 15;
            if (coproc != 15) { Unimpl(pc, insn, "mcrr/mrrc coproc " + coproc); return false; }
            uint crm = insn & 15;
            uint opc1 = (insn >> 4) & 15;
            uint rt = (insn >> 12) & 15, rt2 = (insn >> 16) & 15;
            bool load = (insn & (1 << 20)) != 0; // MRRC
            if (crm == 14 && opc1 == 0 && load)
            {
                ulong t = _cp15.Cntpct;
                SetRd(rt, (uint)t);
                SetRd(rt2, (uint)(t >> 32));
                return true;
            }
            if (!load) return true; // MCRR CNTP_CVAL/CTL accepted
            Unimpl(pc, insn, "mrrc");
            return false;
        }

        uint Translate(uint va, bool store) => _cp15.Translate(va, store);

        uint Reg(uint n) => n == 15 ? PcRead : R[n];
        void SetRd(uint rd, uint v)
        {
            if (rd == 15) R[15] = v & ~1u;
            else R[rd] = v;
        }

        void Unimpl(uint pc, uint insn, string set)
        {
            LastUnimpl = $"unimplemented {set} 0x{insn:X8} at 0x{pc:X8}";
            LastUnimplPc = pc; LastUnimplInsn = insn;
            R[15] = pc;
            Log?.Invoke("ARMV7 " + LastUnimpl);
            Stop(LastUnimpl);
        }

        public void Stop(string why) { Stopped = true; StopReason = why; }
    }

    public sealed class ArmCp15
    {
        readonly IArmBus _bus;
        public uint Sctlr = 0x00C50078;
        public uint Ttbr0, Ttbr1, Ttbcr, Dacr = 0xFFFFFFFF;
        public uint Vbar;
        public uint Csselr, Contextidr;
        public uint Midr = 0x413FC0F3; // Cortex-A15 r3p3 (HOST-ASSISTED)
        public uint Mpidr = 0x80000000;
        public uint Cntfrq => _bus.Cntfrq;
        public ulong Cntpct => _bus.Cntpct;
        public ArmCp15(IArmBus bus) { _bus = bus; }
        public void Reset()
        {
            Sctlr = 0x00C50078; Ttbr0 = Ttbr1 = Ttbcr = 0; Dacr = 0xFFFFFFFF; Vbar = 0; Csselr = 0;
        }

        public uint Mrc(uint opc1, uint crn, uint crm, uint opc2)
        {
            if (crn == 0 && crm == 0 && opc1 == 0)
            {
                return opc2 switch
                {
                    0 => Midr,
                    5 => Mpidr,
                    1 => 0x0, // CTR
                    _ => 0
                };
            }
            if (crn == 0 && crm == 1 && opc1 == 0) // ID_PFR0 etc
                return opc2 switch { 0 => 0x00000031, 1 => 0x00000011, 4 => 0x00101111, _ => 0 };
            if (crn == 0 && crm == 2 && opc1 == 0) // ID_MMFR
                return 0x10101121;
            if (crn == 1 && crm == 0 && opc2 == 0) return Sctlr;
            if (crn == 2 && crm == 0) return opc2 == 0 ? Ttbr0 : opc2 == 1 ? Ttbr1 : Ttbcr;
            if (crn == 3 && crm == 0) return Dacr;
            if (crn == 12 && crm == 0 && opc2 == 0) return Vbar;
            if (crn == 13 && crm == 0) return opc2 == 1 ? Contextidr : 0;
            if (crn == 14 && crm == 0 && opc1 == 0 && opc2 == 0) return Cntfrq;
            if (crn == 0 && crm == 0 && opc1 == 1) // CCSIDR/CLIDR via CSSELR
            {
                if (opc2 == 0) return Csselr == 0 ? 0x701FE00Au : 0x201FE01Au; // HOST-ASSISTED cache geometry
                if (opc2 == 1) return 0x0A200023; // CLIDR
            }
            if (crn == 7) return 0; // cache/TLB ops as reads
            return 0;
        }

        public void Mcr(uint opc1, uint crn, uint crm, uint opc2, uint v)
        {
            if (crn == 1 && crm == 0 && opc2 == 0) Sctlr = v;
            else if (crn == 2 && crm == 0 && opc2 == 0) Ttbr0 = v;
            else if (crn == 2 && crm == 0 && opc2 == 1) Ttbr1 = v;
            else if (crn == 2 && crm == 0 && opc2 == 2) Ttbcr = v;
            else if (crn == 3 && crm == 0) Dacr = v;
            else if (crn == 12 && crm == 0 && opc2 == 0) Vbar = v;
            else if (crn == 13 && crm == 0 && opc2 == 1) Contextidr = v;
            else if (crn == 0 && crm == 0 && opc1 == 2) Csselr = v;
            // crn 7/8 cache/TLB: accept, no-op
        }

        public uint Translate(uint va, bool store)
        {
            if ((Sctlr & 1) == 0) return va;
            uint ttbr = ((va >> 31) != 0 && (Ttbcr & 7) != 0) ? Ttbr1 : Ttbr0;
            uint l1 = (ttbr & 0xFFFFC000) | ((va >> 18) & 0x3FFC);
            uint d = _bus.Read32(l1);
            uint type = d & 3;
            if (type == 2)
            {
                if ((d & (1 << 18)) != 0) return (d & 0xFF000000) | (va & 0x00FFFFFF); // supersection
                return (d & 0xFFF00000) | (va & 0x000FFFFF); // 1MB section
            }
            if (type == 1)
            {
                uint l2 = (d & 0xFFFFFC00) | ((va >> 10) & 0x3FC);
                uint p = _bus.Read32(l2);
                if ((p & 3) == 1) return (p & 0xFFFF0000) | (va & 0xFFFF); // 64K
                if ((p & 2) != 0) return (p & 0xFFFFF000) | (va & 0xFFF); // 4K
            }
            throw new InvalidOperationException($"MMU miss va=0x{va:X8} l1=0x{d:X8} store={store}");
        }
    }
}
