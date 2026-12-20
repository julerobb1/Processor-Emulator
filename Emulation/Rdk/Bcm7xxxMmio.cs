using System;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    // Broadcom UPG 16550 (4-byte stride) plus sticky catch-all for 0x10000000..0x1FFFFFFF.
    // Same class of HOST-ASSISTED UART/LSR/chip-id as PaceHogSession.HogMmio.
    //
    // Carl put googly eyes on GHC.HR and named the SATA PHY "Brian."
    // Carl: Brian is going through something. Give him a thousand milliseconds.
    // Me: ahci_reset_controller will give him a thousand milliseconds. Then
    // another thousand. Then it will still be waiting, because Brian is a
    // bit. A bit that we clear. Brian does not have a character arc.
    // Carl: I wrote Brian a theme song on a recorder.
    // Me: *clears bit 0* Brian, you're done. Go home.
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
            else if (IsThr(off - 0x08)) v = 0x01; // IIR: no pending (HOST-ASSISTED)
            else if (off >= 0x415000 && off < 0x415200) v = 0; // HIF_CPU_INTR1 status: none pending
            else if (off >= 0x480000 && off < 0x482000) v = AhciRead(off);
            else if (Ticks27 != null && (off == 0x409584 || off == 0x409590))
            {
                ulong t = Ticks27();
                v = off == 0x409584 ? (uint)(t / 27000000UL) : (uint)(27000000UL - 1 - t % 27000000UL);
            }
            else Regs.TryGetValue(off, out v);
            if ((off & 0xFFF) == 0x04) v &= ~1u; // AHCI GHC.HR complete
            if ((off >> 16) >= 0x3A && (off >> 16) <= 0x3C && ((off & 0xFFFF) == 0x0100 || (off & 0xFFFF) == 0x03BC))
                v |= 1;
            Note(false, off, v);
            return v;
        }

        public void Write32(uint off, uint v)
        {
            off &= ~3u;
            if (IsThr(off)) UartOut.Append((char)(v & 0xFF));
            if (off >= 0x480000 && off < 0x482000) v = AhciWrite(off, v);
            // HOST-ASSISTED: AHCI GHC.HR is BAR+0x04. Complete reset so
            // ahci_reset_controller does not msleep(1)×1000.
            if ((off & 0xFFF) == 0x04) v &= ~1u;
            if ((off & 0xFFF) == 0x118)
            {
                if ((v & 1) != 0) v |= 1u << 15;
                else v &= ~(1u << 15);
            }
            Regs[off] = v;
            Note(true, off, v);
        }

        // HOST-ASSISTED BCM7435 AHCI at 0x10480000: complete GHC.HR and
        // PxCMD.CR/ST so ahci_platform_probe does not spin. No disk is attached.
        uint AhciRead(uint off)
        {
            uint a = off - 0x480000;
            if (!Regs.TryGetValue(off, out uint v))
            {
                if (a == 0x00) v = 0x00000000; // CAP
                else if (a == 0x0C) v = 1;     // PORTS_IMPL
                else if (a == 0x10) v = 0x00010300; // VS AHCI 1.3
                else if (a == 0x120) v = 0x00; // PxTFD: not busy
                else if (a == 0x128) v = 0x00; // PxSSTS: no PHY / link down
                else v = 0;
            }
            return v;
        }

        uint AhciWrite(uint off, uint v)
        {
            uint a = off - 0x480000;
            if (a == 0x04) v &= ~1u; // GHC.HR completes immediately
            if (a == 0x118)
            {
                // PxCMD: CR (bit 15) follows ST (bit 0); FRE (bit 4) accepted
                if ((v & 1) != 0) v |= 1u << 15;
                else v &= ~(1u << 15);
            }
            return v;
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
