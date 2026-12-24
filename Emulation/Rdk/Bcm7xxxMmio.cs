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
        public bool TraceEbiRegs;
        /// <summary>HIF-offset delegates for BCHP blocks the guest reaches via 0x104xxxxx.</summary>
        public RdkBcm7435Ebi? EbiWindow;
        public RdkBcm7435HifIntr2? HifIntr2;
        public RdkBrcmStbNand? StbNand;
        public RdkBrcmStbNandFlashDma? StbNandDma;
        public Func<ulong>? Ticks27;
        /// <summary>RAM framebuffer phys for optional GFD/panel probe reads (no pixel synthesis).</summary>
        public uint FramebufferPhys;
        // HOST-ASSISTED: CP0 Cause.IP2 when UART THRI is enabled (THR is always empty).
        public Action<bool>? IrqLine;
        readonly Action<string> _log;
        int _logged;
        readonly uint[] _thrOffs;
        readonly uint[] _l1Mask = { 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu };
        readonly uint[] _l1PackedMask = { 0xffffffffu, 0xffffffffu, 0xffffffffu, 0xffffffffu };
        readonly Dictionary<uint, Queue<byte>> _rx = new();
        readonly uint[] _hwIrqPending = new uint[8];

        // HIF_CPU_INTR1 status maps Linux IRQ #N to bit (N - 1). BRCM_IRQ_HIF is 25 → bit 24,
        // not bit 25; indexing at irq inflated IP2 wait_for_completion stalls after CMD_START.
        const int L1LinuxIrqBitOrigin = 1;

        // Convert Linux irq number from the DT to the L1 status word bit index.
        static int L1StatusBit(int linuxIrq) => linuxIrq - L1LinuxIrqBitOrigin;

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
            else if (off >= 0x5A0000 && off < 0x5A0100)
                v = GfdProbeRead(off);
            else if (TryDelegatedMmioRead(off, out v)) { }
            else Regs.TryGetValue(off, out v);
            if ((off & 0xFFF) == 0x04) v &= ~1u; // AHCI GHC.HR complete
            if ((off >> 16) >= 0x3A && (off >> 16) <= 0x3C && ((off & 0xFFFF) == 0x0100 || (off & 0xFFFF) == 0x03BC))
                v |= 1;
            Note(false, off, v);
            RdkPx013MmioTrace.Log(false, StartAddress + off, v);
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
            if (IsThr(off - 4)) { Regs[off] = v; RaiseUartIrq(); }
            else if (off >= 0x415000 && off < 0x415200) L1Write(off, v);
            else if (off >= 0x41B500 && off < 0x41B900) L1PackedWrite(off, v);
            else if (!TryDelegatedMmioWrite(off, v))
                Regs[off] = v;
            Note(true, off, v);
            RdkPx013MmioTrace.Log(true, StartAddress + off, v);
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

        public void PulseLinuxIrq(int irq)
        {
            int bit = L1StatusBit(irq);
            if (bit < 0 || bit >= _hwIrqPending.Length * 32) return;
            _hwIrqPending[bit / 32] |= 1u << (bit % 32);
            ReconcileLinuxIrq();
        }

        /// <summary>
        /// Drive CP0 Cause.IP2 from OR of L1 hw pending, HIF L2 unmasked status, and UART THRE.
        /// </summary>
        public void ReconcileLinuxIrq()
        {
            bool pending = UartIrqPending() || HwIrqPendingAny()
                || (HifIntr2 != null && HifIntr2.HasUnmaskedPending());
            IrqLine?.Invoke(pending);
        }

        /// <summary>Drop one Linux IRQ from the L1 pending word (after HIF L2 W1C ack).</summary>
        public void ClearLinuxHwIrq(int irq)
        {
            int bit = L1StatusBit(irq);
            if (bit < 0 || bit >= _hwIrqPending.Length * 32) return;
            _hwIrqPending[bit / 32] &= ~(1u << (bit % 32));
            ReconcileLinuxIrq();
        }

        bool HwIrqPendingAny()
        {
            for (int w = 0; w < _hwIrqPending.Length; w++)
                if (_hwIrqPending[w] != 0) return true;
            return false;
        }

        uint HwIrqBits(int word)
        {
            uint bits = word < _hwIrqPending.Length ? _hwIrqPending[word] : 0;
            if (!UartIrqPending()) return bits;
            // ttyS0 is linux irq 67 (hwirq 66 in later DTS). Do not set bit 25
            // (BRCM_IRQ_HIF / NAND_CTLRDY); that routes spurious shared IRQs to brcmstb_nand.
            int[] irqs = { 66, 67, 68, 58, 59, 60 };
            foreach (int irq in irqs)
            {
                int bit = L1StatusBit(irq);
                if (bit >= 0 && bit / 32 == word) bits |= 1u << (bit % 32);
            }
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
            {
                int w = (int)(o / 4);
                uint bits = HwIrqBits(w);
                if (w < _hwIrqPending.Length)
                    _hwIrqPending[w] = 0;
                ReconcileLinuxIrq();
                return bits;
            }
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
            {
                int w = (int)(o / 4);
                uint bits = HwIrqBits(w);
                if (w < _hwIrqPending.Length)
                    _hwIrqPending[w] = 0;
                ReconcileLinuxIrq();
                return bits;
            }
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
            ReconcileLinuxIrq();
        }

        // HOST-ASSISTED: minimal GFD/panel stub window (0x105A0000). Linux 3.3.8
        // PX013AN image has no drivers/video/*.c; guests use /dev/mem. These
        // registers only report the linear FB base for optional driver probes.
        uint GfdProbeRead(uint off)
        {
            if (off == 0x5A0000) return FramebufferPhys;
            if (off == 0x5A0004) return (uint)RdkFramebuffer.DefaultWidth;
            if (off == 0x5A0008) return (uint)RdkFramebuffer.DefaultHeight;
            if (off == 0x5A000C) return (uint)(RdkFramebuffer.DefaultWidth * RdkFramebuffer.BytesPerPixel);
            Regs.TryGetValue(off, out uint v);
            return v;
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
            (off >= 0x406B00 && off < 0x406BC0) ||
            (off >= 0x406780 && off < 0x4067A0) ||
            (off >= 0x415000 && off < 0x415200) ||
            (off >= 0x41B000 && off < 0x41C000) ||
            (off >= 0x403000 && off < 0x403040);

        static bool IsEbiTraceOff(uint off) =>
            (off >= 0x800 && off < 0x940) || (off >= 0x404000 && off < 0x404600)
            || (off >= 0x41A800 && off < 0x41A900) || (off >= 0x41B000 && off < 0x41B040)
            || (off >= 0x41C800 && off < 0x41D200);

        bool TryDelegatedMmioRead(uint off, out uint value)
        {
            value = 0;
            const uint ebiOff = 0x41A800;
            if (off >= ebiOff && off < ebiOff + RdkBcm7435Ebi.MapSize && EbiWindow != null)
            {
                value = EbiWindow.Read32(off - ebiOff);
                return true;
            }
            const uint hifOff = 0x41B000;
            if (off >= hifOff && off < hifOff + RdkBcm7435HifIntr2.MapSize && HifIntr2 != null)
            {
                value = HifIntr2.Read32(off - hifOff);
                return true;
            }
            const uint nandOff = 0x41C800;
            if (off >= nandOff && off < nandOff + RdkBrcmStbNand.MapSize && StbNand != null)
            {
                value = StbNand.Read32(off - nandOff);
                return true;
            }
            const uint dmaOff = 0x41D000;
            if (off >= dmaOff && off < dmaOff + 0x100 && StbNandDma != null)
            {
                value = StbNandDma.Read32(off - dmaOff);
                return true;
            }
            return false;
        }

        bool TryDelegatedMmioWrite(uint off, uint value)
        {
            const uint ebiOff = 0x41A800;
            if (off >= ebiOff && off < ebiOff + RdkBcm7435Ebi.MapSize && EbiWindow != null)
            {
                EbiWindow.Write32(off - ebiOff, value);
                return true;
            }
            const uint hifOff = 0x41B000;
            if (off >= hifOff && off < hifOff + RdkBcm7435HifIntr2.MapSize && HifIntr2 != null)
            {
                HifIntr2.Write32(off - hifOff, value);
                return true;
            }
            const uint nandOff = 0x41C800;
            if (off >= nandOff && off < nandOff + RdkBrcmStbNand.MapSize && StbNand != null)
            {
                StbNand.Write32(off - nandOff, value);
                return true;
            }
            const uint dmaOff = 0x41D000;
            if (off >= dmaOff && off < dmaOff + 0x100 && StbNandDma != null)
            {
                StbNandDma.Write32(off - dmaOff, value);
                return true;
            }
            return false;
        }

        void Note(bool w, uint off, uint v)
        {
            if (TraceEbiRegs && IsEbiTraceOff(off))
                _log($"ebi-trace {(w ? "W" : "R")} off=0x{off:X} val=0x{v:X8}");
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
