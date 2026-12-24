using System;
using System.IO;
using ProcessorEmulator.Emulation;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Secondary map at HIF+0x41C800 (phys 0x1041C800) for guests that ioremap the DT "reg" address.
    /// </summary>
    public sealed class RdkBrcmStbNandAlias : IBusDevice
    {
        readonly RdkBrcmStbNand _core;

        public RdkBrcmStbNandAlias(RdkBrcmStbNand core, uint start)
        {
            _core = core;
            StartAddress = start;
        }

        public uint StartAddress { get; }
        public uint Size => _core.Size;
        public byte Read8(uint off) => _core.Read8(off);
        public void Write8(uint off, byte v) => _core.Write8(off, v);
        public uint Read32(uint off) => _core.Read32(off);
        public void Write32(uint off, uint v) => _core.Write32(off, v);
    }

    /// <summary>
    /// Broadcom STB NAND controller (BCHP block at phys 0x0041C800, v6.2 class).
    /// Backs page reads from a host byte[] placed at the Pace rootfs partition offset.
    /// </summary>
    public sealed class RdkBrcmStbNand : IBusDevice
    {
        public const uint DefaultStart = RdkPx013Rootfs.NandPhysBase;
        public const uint HifAliasStart = 0x1041C800;
        public const uint FlashDmaPhys = 0x0041D000;
        public const uint MapSize = 0x1000;

        // Micron MT29F4G08 class (512 MiB) — DEVICE_ID for mtd_scan size / cmdlinepart span.
        const uint FlashId = 0x2CDC9095u;
        const uint FlashIdExt = 0u;

        const int PageBytes = 2048;
        const int FcWords = PageBytes / 4;

        // BCHP_NAND_INTFC_STATUS — bit 31 ctlr ready, 30 flash ready, 29 cache valid.
        const uint StatCtrlReady = 1u << 31;
        const uint StatFlashReady = 1u << 30;
        const uint StatCacheValid = 1u << 29;

        // BCHP_NAND_CMD_START_OPCODE_* (low 5 bits on 7435).
        const int OpPageRead = 1;
        const int OpSpareRead = 2;
        const int OpStatusRead = 3;
        const int OpDeviceIdRead = 7;
        const int OpFlashReset = 9;
        const int OpLowLevel = 16;

        // BCHP_NAND_CONFIG_CS0 @ 0x50; ACC_CONTROL_CS0 @ 0x54 (spacing 0x40 per chip-select).
        const uint ConfigCs0 = 0x50;
        const uint AccControlCs0 = 0x54;
        // DEVICE_SIZE field index 6 → (4MiB << 6) = 256MiB geometry baseline for scan.
        const uint DefaultConfigCs0 = 0x00000006u;
        const uint DefaultAccCs0 = 0x0000040Cu; // SPARE_AREA + ECC level stub for v6.2

        // BCHP_NAND_CS_NAND_SELECT_EBI_CS_0_USES_NAND — tells EBI scan this CS is NAND.
        const uint Cs0UsesNand = 1u << 8;

        readonly byte[] _flash;
        readonly RdkBcm7435HifIntr2? _hifIntr;
        readonly uint[] _fc = new uint[FcWords];
        readonly uint[] _perCs = new uint[0x100 / 4]; // CONFIG/ACC/TIMING windows 0x50..0x14F

        uint _cmdAddr;
        uint _cmdExt;
        uint _intfcStat;
        int _linuxIrq = 25;
        uint _csNandSelect;
        int _llByteIdx;
        byte _llPhase;

        public uint StartAddress { get; }
        public uint Size => MapSize;

        /// <summary>Diagnostic: incremented on each CMD_START write (gated self-test only).</summary>
        public int CmdStartCount { get; private set; }

        public RdkBrcmStbNand(byte[] flashImage, uint start = DefaultStart, RdkBcm7435HifIntr2? hifIntr = null)
        {
            StartAddress = start;
            _flash = flashImage ?? throw new ArgumentNullException(nameof(flashImage));
            _hifIntr = hifIntr;
            _csNandSelect = Cs0UsesNand;
            _intfcStat = StatCtrlReady | StatFlashReady | 0xE0u; // FLASH_STATUS byte: device ready + WP clear
            _perCs[(ConfigCs0 - 0x50) / 4] = DefaultConfigCs0;
            _perCs[(AccControlCs0 - 0x50) / 4] = DefaultAccCs0;
        }

        public void SetIrqLine(int linuxIrq) => _linuxIrq = linuxIrq;

        public static byte[] LoadFlashImage(string squashfsPath,
            int totalBytes = RdkPx013Rootfs.DefaultFlashBytes,
            long squashfsOffset = RdkPx013Rootfs.RootfsPartitionOffset)
        {
            byte[] img = new byte[totalBytes];
            for (int i = 0; i < img.Length; i++)
                img[i] = 0xFF;
            byte[] blob = File.ReadAllBytes(squashfsPath);
            if (squashfsOffset < 0 || squashfsOffset + blob.LongLength > img.Length)
                throw new InvalidOperationException("rootfs does not fit NAND backing at offset " + squashfsOffset);
            Buffer.BlockCopy(blob, 0, img, (int)squashfsOffset, blob.Length);
            return img;
        }

        public byte Read8(uint off) => (byte)(Read32(off & ~3u) >> (int)((off & 3) * 8));

        public void Write8(uint off, byte value)
        {
            uint al = off & ~3u;
            int sh = (int)((off & 3) * 8);
            uint cur = Read32(al);
            Write32(al, (cur & ~(0xFFu << sh)) | ((uint)value << sh));
        }

        public uint Read32(uint off)
        {
            off &= ~3u;

            // BCHP_NAND_FLASH_CACHEi — page buffer for CPU/DMA (offset 0x400..0xBFF).
            if (off >= 0x400 && off < 0x400 + PageBytes)
                return _fc[(off - 0x400) / 4];

            switch (off)
            {
                case 0x00: // REVISION — 0x602 encodes v6.2 for brcmnand OF match.
                    return 0x00000602u;
                case 0x14: // INTFC_STATUS
                    return _intfcStat;
                case 0x18: // CS_NAND_SELECT
                    return _csNandSelect;
                case 0x194: // FLASH_DEVICE_ID
                    return FlashId;
                case 0x198: // FLASH_DEVICE_ID_EXT
                    return FlashIdExt;
                case 0x19c: // LL_RDDATA — legacy low-level READ ID data phase.
                    return ReadLlRdataByte();
                case 0x150: // SEMAPHORE — grant immediately.
                    return 1u;
                default:
                    // ECC status windows: report no corrected/uncorrectable errors on host-backed reads.
                    if (off >= 0x580 && off < 0x700)
                        return 0u;
                    // Spare-area read windows: return erased OOB to avoid artificial ECC fault paths.
                    if (off >= 0x200 && off < 0x400)
                        return 0xFFFFFFFFu;
                    if (off >= 0x50 && off < 0x150)
                    {
                        int idx = (int)(off - 0x50) / 4;
                        return idx >= 0 && idx < _perCs.Length ? _perCs[idx] : 0;
                    }
                    if (off < 0x400)
                        return 0;
                    return 0;
            }
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            switch (off)
            {
                case 0x04: // CMD_START — opcode in bits [4:0] on BCM7435 v6.2+.
                    HandleCmdStart(value);
                    break;
                case 0x08: // CMD_EXT_ADDRESS — high bits + CS_SEL for multi-die.
                    _cmdExt = value;
                    break;
                case 0x0c: // CMD_ADDRESS — byte offset within NAND array for page-oriented ops.
                    _cmdAddr = value;
                    break;
                case 0x18: // CS_NAND_SELECT — EBI_CS_x_USES_NAND bits + auto-ID config.
                    _csNandSelect = value;
                    break;
                case 0x20: // LL_OP — bit-banged CLE/ALE/RE; RETURN_IDLE issues CMD_START opcode 16.
                    HandleLlOp(value);
                    if ((value & (1u << 31)) != 0)
                        HandleCmdStart(OpLowLevel);
                    break;
                default:
                    if (off >= 0x50 && off < 0x150)
                    {
                        int idx = (int)(off - 0x50) / 4;
                        if (idx >= 0 && idx < _perCs.Length)
                            _perCs[idx] = value;
                    }
                    break;
            }
        }

        uint ReadLlRdataByte()
        {
            if (_llPhase != 1 || _llByteIdx >= 8)
                return 0;
            uint id = _llByteIdx < 4 ? FlashId : FlashIdExt;
            int shift = 24 - ((_llByteIdx & 3) * 8);
            _llByteIdx++;
            return (id >> shift) & 0xFFu;
        }

        void HandleLlOp(uint value)
        {
            const uint LlopCle = 1u << 19;
            const uint LlopAle = 1u << 18;
            const uint LlopRe = 1u << 16;
            if ((value & LlopCle) != 0 && (byte)(value & 0xFF) == 0x90)
            {
                _llPhase = 1;
                _llByteIdx = 0;
            }
            if ((value & LlopAle) != 0)
                _llByteIdx = 0;
            if ((value & LlopRe) != 0)
                _ = ReadLlRdataByte();
        }

        void HandleCmdStart(uint value)
        {
            CmdStartCount++;
            if (CmdStartCount == 1) RdkPx013MmioTrace.ArmOnFirstNandCmd();
            int op = (int)(value & 0x1F);
            long byteOff = ((long)(_cmdExt & 0xFFFF) << 32) | _cmdAddr;
            if (byteOff < 0)
                byteOff = 0;

            // Drop prior INTFC "ready" bits; HIF CTLRDY stays until the guest W1C-clears it (Linux ack path).
            _intfcStat &= ~(StatCtrlReady | StatCacheValid);

            bool cacheValid = false;
            switch (op)
            {
                case OpPageRead:
                case OpSpareRead:
                    LoadFcPage(byteOff);
                    cacheValid = true;
                    break;
                case OpStatusRead:
                case OpDeviceIdRead:
                case OpFlashReset:
                case OpLowLevel:
                case 0: // CMD_NULL — probe/teardown no-ops
                    break;
                default:
                    break;
            }

            SignalCmdDone(cacheValid);
        }

        void SignalCmdDone(bool cacheValid)
        {
            _intfcStat = StatCtrlReady | StatFlashReady | (cacheValid ? StatCacheValid : 0) | 0xE0u;
            _hifIntr?.PulseNandCtlReady();
        }

        void LoadFcPage(long byteOff)
        {
            for (int w = 0; w < FcWords; w++)
            {
                int bo = (int)byteOff + w * 4;
                uint word = 0xFFFFFFFFu;
                if (bo >= 0 && bo + 3 < _flash.Length)
                {
                    word = (uint)(_flash[bo] | (_flash[bo + 1] << 8) | (_flash[bo + 2] << 16)
                        | (_flash[bo + 3] << 24));
                }
                _fc[w] = word;
            }
        }

        /// <summary>Single byte from the host-backed NAND linear image (erase value 0xFF past end).</summary>
        public byte ReadFlashByte(int byteOff) =>
            byteOff >= 0 && byteOff < _flash.Length ? _flash[byteOff] : (byte)0xFF;
    }

    /// <summary>
    /// Minimal flash-DMA register file at BCHP 0x0041D000 (second "reg" in bcm7435.dtsi nand node).
    /// </summary>
    public sealed class RdkBrcmStbNandFlashDma : IBusDevice
    {
        readonly RdkBrcmStbNand _nand;
        readonly MipsBus _bus;
        readonly RdkBcm7435HifIntr2? _hif;

        ulong _descPa;
        uint _status = 1;

        public RdkBrcmStbNandFlashDma(RdkBrcmStbNand nand, MipsBus bus, RdkBcm7435HifIntr2? hif)
        {
            _nand = nand;
            _bus = bus;
            _hif = hif;
        }

        public uint StartAddress => RdkBrcmStbNand.FlashDmaPhys;
        public uint Size => 0x100;

        public byte Read8(uint off) => (byte)Read32(off);
        public void Write8(uint off, byte v) => Write32(off, v);

        public uint Read32(uint off)
        {
            off &= ~3u;
            if (off == 0x14)
                return _status;
            return 0;
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            switch (off)
            {
                case 0x04:
                    _descPa = (_descPa & 0xFFFFFFFF00000000UL) | value;
                    break;
                case 0x08:
                    _descPa = (_descPa & 0xFFFFFFFFUL) | ((ulong)value << 32);
                    break;
                case 0x0c when (value & 3u) != 0:
                    RunDescriptor();
                    _status = 1;
                    _hif?.PulseFlashDmaDone();
                    break;
            }
        }

        // Linux posts brcm_nand_dma_desc chain at FIRST_DESC; one transfer per FLASH_DMA_CTRL run.
        void RunDescriptor()
        {
            uint descLo = ReadPhys32((uint)_descPa);
            uint descHi = ReadPhys32((uint)_descPa + 4);
            uint dramLo = ReadPhys32((uint)_descPa + 12);
            uint dramHi = ReadPhys32((uint)_descPa + 16);
            uint tfrLen = ReadPhys32((uint)_descPa + 20);
            uint flashLo = ReadPhys32((uint)_descPa + 28);
            uint flashHi = ReadPhys32((uint)_descPa + 32);
            ulong flashAddr = ((ulong)flashHi << 32) | flashLo;
            uint dramPa = dramLo;
            int len = (int)Math.Min(tfrLen, PageBytes);
            if (len <= 0) len = PageBytes;
            CopyFlashToGuestPa((long)flashAddr, dramPa, len);
            WritePhys32((uint)_descPa + 60, 1); // brcm_nand_dma_desc::status_valid
        }

        const int PageBytes = 2048;

        void CopyFlashToGuestPa(long flashByteOff, uint dramPa, int length)
        {
            for (int i = 0; i < length; i++)
            {
                int bo = (int)flashByteOff + i;
                byte b = _nand.ReadFlashByte(bo);
                uint va = PhysToKseg0(dramPa + (uint)i);
                _bus.Write8(va, b);
            }
        }

        public static uint PhysToKseg0(uint phys)
        {
            if (phys >= 0x80000000u) return phys;
            return 0x80000000u | (phys & 0x1FFFFFFFu);
        }

        uint ReadPhys32(uint phys)
        {
            return _bus.Read32(PhysToKseg0(phys));
        }

        void WritePhys32(uint phys, uint value)
        {
            _bus.Write32(PhysToKseg0(phys), value);
        }
    }
}