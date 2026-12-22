using System;
using System.Collections.Generic;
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
        // HOST-ASSISTED: CP0 Cause.IP2 when UART THRI is enabled (THR is always empty).
        public Action<bool>? IrqLine;
        readonly Action<string> _log;
        int _logged;
        readonly uint[] _thrOffs;
        readonly uint[] _l1Mask = { 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu };
        readonly uint[] _l1PackedMask = { 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu };
        readonly Dictionary<uint, Queue<byte>> _rx = new();

        public Bcm7xxxMmio(Action<string> log, uint start = 0x10000000, uint size = 0x10000000)
        {
            _log = log;
            StartAddress = start;
            Size = size;
            // PX022 DTB: /rdb/serial@406700 ns16550 reg-shift=2. PX013: UPG UART A/B/C @ 406B00+.
            _thrOffs = new uint[] { 0x406700, 0x406B00, 0x406B40, 0x406B80 };
        }

        static bool TryUartBase(uint off, out uint thr)
        {
            uint[] bases = { 0x406700, 0x406B00, 0x406B40, 0x406B80 };
            foreach (uint b in bases)
            {
                if (off >= b && off < b + 0x40)
                {
                    thr = b;
                    return true;
                }
            }
            thr = 0;
            return false;
        }

        static bool IsThr(uint off) => TryUartBase(off, out uint b) && off == b;

        static uint UartReg(uint thr, uint idx) => thr + idx * 4u;

        public uint Read32(uint off)
        {
            off &= ~3u;
            uint v;
            if (IsThr(off)) v = UartRbr(off);
            else if (IsThr(off - 0x14)) v = UartLsr(off - 0x14);
            else if (IsThr(off - 0x08)) v = UartIir(off - 0x08);
            else if (off >= 0x415000 && off < 0x415200) v = L1Read(off);
            else if (off >= 0x41B500 && off < 0x41B900) v = L1PackedRead(off);
            else if (off >= 0x480000 && off < 0x482000) v = AhciRead(off);
            else if (Ticks27 != null && (off == 0x409584 || off == 0x409590))
            {
                ulong t = Ticks27();
                v = off == 0x409584 ? (uint)(t / 27000000UL) : (uint)(27000000UL - 1 - t % 27000000UL);
            }
            else if (off >= 0x403000 && off < 0x403040)
            {
                // HOST-ASSISTED BMIPS CPU local timer (0x10403008): Linux acks by writing 1.
                Regs.TryGetValue(off, out v);
                if (off == 0x403008)
                    v |= 1u;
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
            // Q: what happens if i remove this line?
            // A: OH GOD WERE ALL GONNA SUFFER. Linux sits in ahci_reset spinning on GHC.HR.
            if ((off & 0xFFF) == 0x04) v &= ~1u;
            if ((off & 0xFFF) == 0x118)
            {
                if ((v & 1) != 0) v |= 1u << 15;
                else v &= ~(1u << 15);
            }
            if (off >= 0x403000 && off < 0x403040)
            {
                if (off == 0x403008)
                    v &= ~1u;
            }
            if (IsThr(off - 4)) { Regs[off] = v; RaiseUartIrq(); }
            else if (off >= 0x415000 && off < 0x415200) L1Write(off, v);
            else if (off >= 0x41B500 && off < 0x41B900) L1PackedWrite(off, v);
            else Regs[off] = v;
            Note(true, off, v);
            if (IsThr(off) || IsThr(off - 4))
                RaiseUartIrq();
        }

        public void UartRxPush(uint thr, byte b)
        {
            if (!_rx.TryGetValue(thr, out var q))
            {
                q = new Queue<byte>();
                _rx[thr] = q;
            }
            q.Enqueue(b);
            RaiseUartIrq();
        }

        Queue<byte> RxQ(uint thr) =>
            _rx.TryGetValue(thr, out var q) ? q : (_rx[thr] = new Queue<byte>());

        uint UartRbr(uint thr)
        {
            var q = RxQ(thr);
            if (q.Count == 0) return 0;
            byte b = q.Dequeue();
            RaiseUartIrq();
            return b;
        }

        uint UartLsr(uint thr)
        {
            uint lsr = 0x60; // THRE|TEMT
            if (RxQ(thr).Count > 0) lsr |= 1; // DR
            return lsr;
        }

        // 16550 IIR: 0x04 RDA, 0x02 THRE, 0x01 none. RX wins over TX.
        uint UartIir(uint thr)
        {
            Regs.TryGetValue(UartReg(thr, 1), out uint ier);
            Regs.TryGetValue(UartReg(thr, 2), out uint fcr);
            uint fifo = (fcr & 1u) != 0 ? 0xC0u : 0u;
            if ((ier & 1u) != 0 && RxQ(thr).Count > 0) return 0x04u | fifo;
            if ((ier & 2u) != 0) return 0x02u | fifo;
            return 0x01u | fifo;
        }

        bool UartThrNeedsIrq(uint thr)
        {
            Regs.TryGetValue(UartReg(thr, 1), out uint ier);
            if ((ier & 1u) != 0 && RxQ(thr).Count > 0) return true;
            if ((ier & 2u) != 0) return true; // THR always empty
            return false;
        }

        bool UartIrqPending()
        {
            foreach (uint thr in _thrOffs)
                if (UartThrNeedsIrq(thr)) return true;
            return false;
        }

        uint UartL1Bits(int word)
        {
            if (!UartIrqPending()) return 0;
            // ttyS0 is linux irq 67 (hwirq 66 in later DTS). Also cover
            // irq_base=8 (59) and UPG L2 parent (60).
            uint bits = 0;
            int[] irqs = { 66, 67, 68, 58, 59, 60 };
            foreach (int irq in irqs)
                if (irq / 32 == word) bits |= 1u << (irq % 32);
            return bits;
        }

        // HIF_CPU_INTR1 at 0x10415000: 5 words, STATUS/MASK_STATUS/SET/CLEAR
        // at 0x00/0x20/0x40/0x60. NR_IRQS:160.
        uint L1Read(uint off)
        {
            uint rel = off - 0x415000;
            uint cpu = rel / 0x80u * 0x80u;
            uint o = rel - cpu;
            if (o <= 0x10 && (o & 3) == 0)
                return UartL1Bits((int)(o / 4));
            if (o >= 0x20 && o <= 0x30 && (o & 3) == 0)
                return _l1Mask[(o - 0x20) / 4];
            Regs.TryGetValue(off, out uint v);
            return v;
        }

        void L1Write(uint off, uint v)
        {
            uint rel = off - 0x415000;
            uint cpu = rel / 0x80u * 0x80u;
            uint o = rel - cpu;
            if (o >= 0x40 && o <= 0x50 && (o & 3) == 0)
                _l1Mask[(o - 0x40) / 4] |= v;
            else if (o >= 0x60 && o <= 0x70 && (o & 3) == 0)
                _l1Mask[(o - 0x60) / 4] &= ~v;
        }

        // bcm7038-l1 packed 4 words at 0x1041b500 (0x40 bytes / CPU).
        uint L1PackedRead(uint off)
        {
            uint rel = off - 0x41B500;
            uint cpu = rel / 0x40u * 0x40u;
            uint o = rel - cpu;
            int word;
            if (o < 0x10 && (o & 3) == 0)
                return UartL1Bits((int)(o / 4));
            if (o >= 0x10 && o < 0x20 && (o & 3) == 0)
            {
                word = (int)((o - 0x10) / 4);
                return _l1PackedMask[word];
            }
            Regs.TryGetValue(off, out uint v);
            return v;
        }

        void L1PackedWrite(uint off, uint v)
        {
            uint rel = off - 0x41B500;
            uint cpu = rel / 0x40u * 0x40u;
            uint o = rel - cpu;
            if (o >= 0x20 && o < 0x30 && (o & 3) == 0)
                _l1PackedMask[(o - 0x20) / 4] |= v;
            else if (o >= 0x30 && o < 0x40 && (o & 3) == 0)
                _l1PackedMask[(o - 0x30) / 4] &= ~v;
        }

        public void RaiseUartIrq()
        {
            IrqLine?.Invoke(UartIrqPending());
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
            if (IsThr(a) && sh == 0) { UartOut.Append((char)b); Regs[a] = b; Note(true, a, b); RaiseUartIrq(); return; }
            Regs.TryGetValue(a, out uint w);
            Write32(a, (w & ~(0xFFu << sh)) | ((uint)b << sh));
        }

        public string DumpTopWrites(int max = 8)
        {
            if (Writes.Count == 0) return "mmio-top-writes=0";
            var list = new System.Collections.Generic.List<KeyValuePair<uint, long>>(Writes);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var sb = new StringBuilder("mmio-top-writes");
            int n = 0;
            foreach (var kv in list)
            {
                if (n++ >= max) break;
                sb.Append(" 0x").Append((StartAddress + kv.Key).ToString("X8")).Append('x').Append(kv.Value);
            }
            return sb.ToString();
        }

        public string DumpUartWriteSummary()
        {
            long n = 0;
            var sb = new StringBuilder();
            foreach (var kv in Writes)
            {
                if (kv.Key < 0x406600 || kv.Key >= 0x406C00) continue;
                n += kv.Value;
                if (sb.Length < 200)
                    sb.Append(" W0x").Append(kv.Key.ToString("X5")).Append('x').Append(kv.Value);
            }
            return n == 0 ? "uart-writes=0" : "uart-writes=" + n + sb;
        }

        public string DumpIrqMmio()
        {
            var sb = new StringBuilder();
            void add(Dictionary<uint, long> d, char tag)
            {
                var keys = new List<uint>(d.Keys);
                keys.Sort();
                foreach (uint off in keys)
                {
                    if (!Irqish(off)) continue;
                    d.TryGetValue(off, out long n);
                    Regs.TryGetValue(off, out uint v);
                    sb.Append(' ').Append(tag).Append("0x").Append(off.ToString("X5")).Append('=').Append(n)
                        .Append('@').Append(v.ToString("X8"));
                }
            }
            add(Reads, 'R');
            add(Writes, 'W');
            return sb.ToString();
        }

        static bool Irqish(uint off) =>
            (off >= 0x406700 && off < 0x406740) ||
            (off >= 0x406B00 && off < 0x406BC0) ||
            (off >= 0x406780 && off < 0x4067A0) ||
            (off >= 0x415000 && off < 0x415200) ||
            (off >= 0x41B000 && off < 0x41C000) ||
            (off >= 0x403000 && off < 0x403040);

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

    // kseg1 0xB0406700 -> phys 0x00406700 (DTB reg), same offset as MMIO @ 0x10406700.
    public sealed class RdbLowPhysAlias : IBusDevice
    {
        public const uint LowBase = 0x00400000;
        public const uint LowSize = 0x00400000;
        readonly Bcm7xxxMmio _inner;

        public RdbLowPhysAlias(Bcm7xxxMmio inner) => _inner = inner;

        public uint StartAddress => LowBase;
        public uint Size => LowSize;

        // DTB reg 0x00406700 == MMIO offset 0x406700 (RDB base +0x400000).
        uint MapOff(uint rel) => 0x400000u + rel;

        public uint Read32(uint off) => _inner.Read32(MapOff(off));
        public void Write32(uint off, uint v) => _inner.Write32(MapOff(off), v);
        public byte Read8(uint off) => _inner.Read8(MapOff(off));
        public void Write8(uint off, byte b) => _inner.Write8(MapOff(off), b);
    }
}
