using System;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    // Broadcom UPG 16550 (4-byte stride) plus sticky catch-all for 0x10000000..0x1FFFFFFF.
    // Same class of HOST-ASSISTED UART/LSR/chip-id as PaceHogSession.HogMmio.
    public sealed class Bcm7xxxMmio : IBusDevice
    {
        public uint StartAddress { get; }
        public uint Size { get; }
        public readonly Dictionary<uint, uint> Regs = new();
        public readonly Dictionary<uint, long> Reads = new();
        public readonly Dictionary<uint, long> Writes = new();
        public readonly StringBuilder UartOut = new();
        public int LogCap = 400;
        public Func<ulong>? Ticks27;
        readonly Action<string> _log;
        int _logged;
        readonly uint[] _thrOffs;

        public Bcm7xxxMmio(Action<string> log, uint start = 0x10000000, uint size = 0x10000000)
        {
            _log = log;
            StartAddress = start;
            Size = size;
            // BCM7435 UPG UART A/B/C THR offsets from 0x10000000
            _thrOffs = new uint[] { 0x406B00, 0x406B40, 0x406B80 };
        }

        static bool IsThr(uint off) =>
            off == 0x406B00 || off == 0x406B40 || off == 0x406B80;

        public uint Read32(uint off)
        {
            off &= ~3u;
            uint v;
            if (IsThr(off - 0x14)) v = 0x60; // LSR THRE|TEMT (HOST-ASSISTED)
            else if (Ticks27 != null && (off == 0x409584 || off == 0x409590))
            {
                ulong t = Ticks27();
                v = off == 0x409584 ? (uint)(t / 27000000UL) : (uint)(27000000UL - 1 - t % 27000000UL);
            }
            else Regs.TryGetValue(off, out v);
            if ((off >> 16) >= 0x3A && (off >> 16) <= 0x3C && ((off & 0xFFFF) == 0x0100 || (off & 0xFFFF) == 0x03BC))
                v |= 1;
            Note(false, off, v);
            return v;
        }

        public void Write32(uint off, uint v)
        {
            off &= ~3u;
            if (IsThr(off)) UartOut.Append((char)(v & 0xFF));
            Regs[off] = v;
            Note(true, off, v);
        }

        public byte Read8(uint off) => (byte)(Read32(off) >> (int)((off & 3) * 8));

        public void Write8(uint off, byte b)
        {
            uint a = off & ~3u; int sh = (int)((off & 3) * 8);
            Regs.TryGetValue(a, out uint w);
            w = (w & ~(0xFFu << sh)) | ((uint)b << sh);
            if (IsThr(a) && sh == 0) { UartOut.Append((char)b); Regs[a] = w; Note(true, a, w); return; }
            Write32(a, w);
        }

        void Note(bool w, uint off, uint v)
        {
            var d = w ? Writes : Reads;
            d.TryGetValue(off, out long n); d[off] = n + 1;
            if (n == 0 && _logged < LogCap)
            {
                _logged++;
                _log($"mmio {(w ? "W" : "R")} 0x{StartAddress + off:X8} = 0x{v:X8}");
            }
        }
    }
}
