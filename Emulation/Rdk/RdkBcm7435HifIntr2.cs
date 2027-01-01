using System;
using ProcessorEmulator.Emulation;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// HIF level-2 interrupt block (BCHP_HIF_INTR2_CPU_* at phys 0x0041B000).
    /// brcmstb_nand expects NAND_CTLRDY_INTR (bit 24) here, not only INTFC_STATUS polling.
    /// </summary>
    public sealed class RdkBcm7435HifIntr2 : IBusDevice
    {
        public const uint PhysBase = 0x0041B000;
        public const uint MapSize = 0x40;

        // BCHP_HIF_INTR2_CPU_STATUS_NAND_CTLRDY_INTR — raised when a NAND command completes.
        public const uint NandCtlRdyBit = 1u << 24;
        // bcm7435.dtsi hif_l2_intc child IRQ index 4 → STATUS bit 4 (flash_dma_done), not bit 23.
        public const uint FlashDmaDoneBit = 1u << 4;

        readonly Action<int>? _pulseLinuxIrq;
        readonly Action? _irqLevelChanged;
        readonly Action<int>? _clearLinuxHwIrq;
        readonly int _linuxIrq;
        uint _cpuStatus;
        // After reset every L2 source is masked; brcmstb_l2_intc_probe writes all-ones to MASK_SET.
        uint _maskStatus = 0xFFFFFFFFu;

        public RdkBcm7435HifIntr2(
            Action<int>? pulseLinuxIrq,
            int linuxIrq = 25,
            Action? irqLevelChanged = null,
            Action<int>? clearLinuxHwIrq = null)
        {
            _pulseLinuxIrq = pulseLinuxIrq;
            _linuxIrq = linuxIrq;
            _irqLevelChanged = irqLevelChanged;
            _clearLinuxHwIrq = clearLinuxHwIrq;
        }

        /// <summary>HIF_TEST_IRQ: STATUS pending bits not masked by MASK_STATUS.</summary>
        public bool HasUnmaskedPending() => (_cpuStatus & ~_maskStatus) != 0;

        public uint StartAddress => PhysBase;
        public uint Size => MapSize;

        /// <summary>Clears NAND_CTLRDY in CPU_STATUS when a new CMD_START supersedes an unacked completion.</summary>
        public void ClearNandCtlReady()
        {
            if ((_cpuStatus & NandCtlRdyBit) == 0) return;
            _cpuStatus &= ~NandCtlRdyBit;
            _irqLevelChanged?.Invoke();
        }

        public void PulseNandCtlReady()
        {
            // brcm,l2-intc uses handle_edge_irq: re-arm low before high so each CMD_START can latch.
            _cpuStatus &= ~NandCtlRdyBit;
            _irqLevelChanged?.Invoke();
            _cpuStatus |= NandCtlRdyBit;
            _pulseLinuxIrq?.Invoke(_linuxIrq);
        }

        public void PulseFlashDmaDone()
        {
            _cpuStatus &= ~FlashDmaDoneBit;
            _irqLevelChanged?.Invoke();
            _cpuStatus |= FlashDmaDoneBit;
            _pulseLinuxIrq?.Invoke(_linuxIrq);
        }

        public byte Read8(uint off) => (byte)(Read32(off & ~3u) >> (int)((off & 3) * 8));

        public void Write8(uint off, byte value)
        {
            uint al = off & ~3u;
            int sh = (int)((off & 3) * 8);
            uint w = Read32(al);
            Write32(al, (w & ~(0xFFu << sh)) | ((uint)value << sh));
        }

        public uint Read32(uint off)
        {
            off &= ~3u;
            uint v = off switch
            {
                0x00 => _cpuStatus,
                0x04 => _cpuStatus, // CPU_SET: write-only on chip; reads reflect STATUS for driver polls.
                0x0c => _maskStatus,
                0x10 => _maskStatus, // MASK_SET write-only; some kernels read back MASK_STATUS layout.
                _ => 0u
            };
            RdkPx013MmioTrace.Log(false, PhysBase + off, v);
            return v;
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            RdkPx013MmioTrace.Log(true, PhysBase + off, value);
            switch (off)
            {
                case 0x04: // CPU_SET — OR pending bits (unused by brcmnand ack path).
                    _cpuStatus |= value;
                    break;
                case 0x08: // CPU_CLEAR — W1C pending bits the guest handled.
                    _cpuStatus &= ~value;
                    _irqLevelChanged?.Invoke();
                    if ((_cpuStatus & ~_maskStatus) == 0)
                        _clearLinuxHwIrq?.Invoke(_linuxIrq);
                    break;
                case 0x10: // MASK_SET — mask bits block delivery to CPU.
                    _maskStatus |= value;
                    _irqLevelChanged?.Invoke();
                    break;
                case 0x14: // MASK_CLEAR — unmask (driver enables NAND_CTLRDY this way).
                    _maskStatus &= ~value;
                    _irqLevelChanged?.Invoke();
                    break;
            }
        }
    }
}