using System;
using System.Text;
using ProcessorEmulator.Arm;

namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class ArmRam : IArmBus
    {
        public readonly byte[] Mem;
        public readonly Dictionary<uint, uint> Mmio = new();
        public readonly StringBuilder UartOut = new();
        public readonly Dictionary<uint, long> FirstMmio = new();
        public uint UartBase = 0xF0406B00; // HOST-ASSISTED Broadcom UPG UART. Carl nominated this UART for city council. It lost to ttyS0.
        public uint GicDist = 0xF8001000;
        public uint GicCpu = 0xF8002000;
        public ulong Cntpct;
        public uint Cntfrq = 27000000;
        readonly Action<string> _log;
        int _mmioLogged;

        public ArmRam(uint size, Action<string> log)
        {
            Mem = new byte[size];
            _log = log;
        }

        public uint Read32(uint pa)
        {
            if (InRam(pa, 4)) return Le32(pa);
            if (IsUart(pa)) return ReadUart(pa);
            if (IsGic(pa)) return ReadGic(pa);
            if (IsTimer(pa)) return ReadTimer(pa);
            Mmio.TryGetValue(pa & ~3u, out uint v);
            Note(false, pa, v);
            return v;
        }

        public void Write32(uint pa, uint v)
        {
            if (InRam(pa, 4)) { SetLe32(pa, v); return; }
            if (IsUart(pa)) { WriteUart(pa, v); return; }
            if (IsGic(pa)) { Mmio[pa & ~3u] = v; Note(true, pa, v); return; }
            Mmio[pa & ~3u] = v;
            Note(true, pa, v);
        }

        public byte Read8(uint pa)
        {
            if (InRam(pa, 1)) return Mem[pa];
            return (byte)(Read32(pa) >> (int)((pa & 3) * 8));
        }

        public void Write8(uint pa, byte v)
        {
            if (InRam(pa, 1)) { Mem[pa] = v; return; }
            uint a = pa & ~3u;
            uint w = Read32(a);
            int sh = (int)((pa & 3) * 8);
            Write32(a, (w & ~(0xFFu << sh)) | ((uint)v << sh));
        }

        public ushort Read16(uint pa)
        {
            if (InRam(pa, 2)) return (ushort)(Mem[pa] | (Mem[pa + 1] << 8));
            return (ushort)Read32(pa);
        }

        public void Write16(uint pa, ushort v)
        {
            if (InRam(pa, 2)) { Mem[pa] = (byte)v; Mem[pa + 1] = (byte)(v >> 8); return; }
            Write32(pa, v);
        }

        public void Load(uint phys, byte[] data)
        {
            Buffer.BlockCopy(data, 0, Mem, (int)phys, data.Length);
        }

        bool InRam(uint pa, int n) => pa + (uint)n <= (uint)Mem.Length;
        bool IsUart(uint pa) => (pa & ~0xFFu) == (UartBase & ~0xFFu);
        bool IsGic(uint pa) => (pa & ~0xFFFu) == (GicDist & ~0xFFFu) || (pa & ~0xFFFu) == (GicCpu & ~0xFFFu);
        bool IsTimer(uint pa) => pa >= 0xF04A0000 && pa < 0xF04A0100; // HOST-ASSISTED

        uint ReadUart(uint pa)
        {
            uint off = pa - UartBase;
            if (off == 0x14 || off == 5) return 0x60; // LSR
            Mmio.TryGetValue(pa, out uint v);
            return v;
        }

        void WriteUart(uint pa, uint v)
        {
            uint off = pa - UartBase;
            if (off == 0)
            {
                char c = (char)(v & 0xFF);
                UartOut.Append(c);
                _log("UART| " + (c == '\n' ? "\\n" : c.ToString()));
            }
            Mmio[pa] = v;
        }

        uint ReadGic(uint pa)
        {
            uint off = pa & 0xFFF;
            if ((pa & ~0xFFFu) == (GicDist & ~0xFFFu))
            {
                if (off == 0x004) return 0x00000402; // TYPER: 2 CPUs, 32 IRQs (HOST-ASSISTED)
                if (off == 0x008) return 0x0200143B; // IIDR
            }
            if ((pa & ~0xFFFu) == (GicCpu & ~0xFFFu) && off == 0x000) return 0;
            Mmio.TryGetValue(pa, out uint v);
            return v;
        }

        uint ReadTimer(uint pa)
        {
            if ((pa & 0xFF) == 0) return Cntfrq;
            ulong t = Cntpct;
            if ((pa & 0xFF) == 8) return (uint)t;
            if ((pa & 0xFF) == 0xC) return (uint)(t >> 32);
            Mmio.TryGetValue(pa, out uint v);
            return v;
        }

        uint Le32(uint pa) => (uint)(Mem[pa] | (Mem[pa + 1] << 8) | (Mem[pa + 2] << 16) | (Mem[pa + 3] << 24));
        void SetLe32(uint pa, uint v)
        {
            Mem[pa] = (byte)v; Mem[pa + 1] = (byte)(v >> 8); Mem[pa + 2] = (byte)(v >> 16); Mem[pa + 3] = (byte)(v >> 24);
        }

        void Note(bool w, uint pa, uint v)
        {
            uint a = pa & ~3u;
            if (FirstMmio.ContainsKey(a)) { FirstMmio[a]++; return; }
            FirstMmio[a] = 1;
            if (_mmioLogged++ < 80)
                _log($"mmio {(w ? "W" : "R")} 0x{pa:X8} = 0x{v:X8}");
        }
    }
}
