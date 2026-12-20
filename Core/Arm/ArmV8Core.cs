using System;

namespace ProcessorEmulator.Arm
{
    // Minimal AArch64 integer fetch/execute for BCM3390 cleartext Image.
    // Stops honestly on unimplemented opcodes. Not a full Cortex-A53.
    public sealed class ArmV8Core
    {
        public readonly ulong[] X = new ulong[32]; // X31 = XZR on most ops; SP is separate
        public ulong Sp;
        public ulong Pc;
        public uint Pstate = 0x3C5; // EL1h, DAIF masked
        public long Steps { get; private set; }
        public bool Stopped;
        public string StopReason = "";
        public string LastUnimpl = "";
        readonly IArmBus _bus;
        public event Action<string>? Log;

        public ArmV8Core(IArmBus bus) { _bus = bus; }

        public void BootLinux(ulong entry, ulong dtb)
        {
            Array.Clear(X, 0, 32);
            X[0] = dtb;
            Pc = entry;
            Pstate = 0x3C5;
            Stopped = false; StopReason = ""; LastUnimpl = "";
        }

        public void Step(int count)
        {
            for (int i = 0; i < count; i++)
            {
                if (Stopped) return;
                Steps++;
                uint insn;
                try { insn = _bus.Read32((uint)Pc); }
                catch (Exception ex) { Stop("fetch " + ex.Message + $" pc=0x{Pc:X}"); return; }
                ulong thisPc = Pc;
                Pc += 4;
                if (!Exec(thisPc, insn)) return;
            }
        }

        bool Exec(ulong pc, uint insn)
        {
            try
            {
                if (insn == 0xD503201F) return true; // NOP
                if (insn == 0xD503205F) return true; // WFE
                if (insn == 0xD503207F) return true; // SEV
                if ((insn & 0xFFFFFC1F) == 0xD65F0000) { Pc = X[(insn >> 5) & 31]; return true; } // RET
                if ((insn & 0xFC000000) == 0x14000000) { // B
                    int imm = (int)(insn << 6) >> 4;
                    Pc = pc + (ulong)(int)imm;
                    return true;
                }
                if ((insn & 0xFC000000) == 0x94000000) { // BL
                    X[30] = pc + 4;
                    int imm = (int)(insn << 6) >> 4;
                    Pc = pc + (ulong)(int)imm;
                    return true;
                }
                if ((insn & 0xFFFFFC1F) == 0xD61F0000) { Pc = X[(insn >> 5) & 31]; return true; } // BR
                if ((insn & 0x7F800000) == 0x52800000 || (insn & 0x7F800000) == 0x32000000)
                {
                    // MOVZ / ORR (mov immediate-ish)
                    uint rd = insn & 31;
                    uint imm = (insn >> 5) & 0xFFFF;
                    int hw = (int)((insn >> 21) & 3) * 16;
                    ulong v = (ulong)imm << hw;
                    if ((insn & (1u << 30)) != 0 && (insn & 0x7F800000) == 0x52800000)
                    { /* MOVZ */ }
                    SetX(rd, v);
                    return true;
                }
                if ((insn & 0xFFC00000) == 0x91000000) { // ADD imm 64
                    uint rd = insn & 31, rn = (insn >> 5) & 31;
                    uint imm = (insn >> 10) & 0xFFF;
                    if ((insn & (1 << 22)) != 0) imm <<= 12;
                    SetX(rd, GetX(rn) + imm);
                    return true;
                }
                if ((insn & 0xFFC00000) == 0xF9400000) { // LDR unsigned offset 64
                    uint rt = insn & 31, rn = (insn >> 5) & 31;
                    uint imm = ((insn >> 10) & 0xFFF) << 3;
                    ulong addr = GetX(rn) + imm;
                    SetX(rt, _bus.Read32((uint)addr) | ((ulong)_bus.Read32((uint)addr + 4) << 32));
                    return true;
                }
                if ((insn & 0xFFC00000) == 0xB9000000) { // STR unsigned offset 32
                    uint rt = insn & 31, rn = (insn >> 5) & 31;
                    uint imm = ((insn >> 10) & 0xFFF) << 2;
                    ulong addr = GetX(rn) + imm;
                    _bus.Write32((uint)addr, (uint)GetX(rt));
                    return true;
                }
                if ((insn & 0xFFC00000) == 0xB9400000) { // LDR unsigned offset 32
                    uint rt = insn & 31, rn = (insn >> 5) & 31;
                    uint imm = ((insn >> 10) & 0xFFF) << 2;
                    ulong addr = GetX(rn) + imm;
                    SetX(rt, _bus.Read32((uint)addr));
                    return true;
                }
                Unimpl(pc, insn);
                return false;
            }
            catch (Exception ex)
            {
                Stop("exec " + ex.Message + $" pc=0x{pc:X} insn=0x{insn:X8}");
                return false;
            }
        }

        ulong GetX(uint n) => n == 31 ? 0 : X[n];
        void SetX(uint n, ulong v) { if (n != 31) X[n] = v; }

        void Unimpl(ulong pc, uint insn)
        {
            LastUnimpl = $"AArch64 unimplemented 0x{insn:X8} at 0x{pc:X}";
            Log?.Invoke(LastUnimpl);
            Pc = pc;
            Stop(LastUnimpl);
        }
        public void Stop(string why) { Stopped = true; StopReason = why; }
    }
}
