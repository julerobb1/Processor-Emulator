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

        // Micron MT29F1G08 (128 MiB) — bytes returned by DEVICE_ID_READ.
        const uint FlashId = 0x2CF10095u;
        const uint FlashIdExt = 0u;

        const int PageBytes = 2048;
        const int FcWords = PageBytes / 4;

        // BCHP_NAND_INTFC_STATUS — bit 31 ctlr ready, 30 flash ready, 29 cache valid.
        const uint StatCtrlReady = 1u << 31;
        const uint StatFlashReady = 1u << 30;
        const uint StatCacheValid = 1u << 29;

        // BCHP_NAND_CMD_START_OPCODE_* (low 5 bits on 7435).
        const int OpPageRead = 1;
        const int OpDeviceIdRead = 7;

        // BCHP_NAND_CS_NAND_SELECT_EBI_CS_0_USES_NAND — tells EBI scan this CS is NAND.
        const uint Cs0UsesNand = 1u << 8;

        readonly byte[] _flash;
        readonly RdkBcm7435HifIntr2? _hifIntr;
        readonly uint[] _fc = new uint[FcWords];

        uint _cmdAddr;
        uint _cmdExt;
        uint _intfcStat;
        int _linuxIrq = 25;
        uint _csNandSelect;
        int _llByteIdx;
        byte _llPhase;

        public uint StartAddress { get; }
        public uint Size => MapSize;

        public RdkBrcmStbNand(byte[] flashImage, uint start = DefaultStart, RdkBcm7435HifIntr2? hifIntr = null)
        {
            StartAddress = start;
            _flash = flashImage ?? throw new ArgumentNullException(nameof(flashImage));
            _hifIntr = hifIntr;
            _csNandSelect = Cs0UsesNand;
            _intfcStat = StatCtrlReady | StatFlashReady;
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
                    // Spare-area read windows: return erased OOB to avoid artificial ECC fault paths.
                    if (off >= 0x200 && off < 0x400)
                        return 0xFFFFFFFFu;
                    if (off >= 0x50 && off < 0x400)
                        return 0;
                    return 0;
            }
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            switch (off)
            {
                case 0x04: // CMD_START — opcode in bits [4:0]; completion is immediate in emulation.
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
                        HandleCmdStart(16);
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
            int op = (int)(value & 0x1F);
            long byteOff = ((long)(_cmdExt & 0xFFFF) << 32) | _cmdAddr;
            if (byteOff < 0)
                byteOff = 0;

            if (op == OpPageRead)
                LoadFcPage(byteOff);
            // OpDeviceIdRead — FLASH_DEVICE_ID regs are always primed; no flash fetch.

            SignalCmdDone(op == OpPageRead);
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
    }

    /// <summary>
    /// Minimal flash-DMA register file at BCHP 0x0041D000 (second "reg" in bcm7435.dtsi nand node).
    /// </summary>
    public sealed class RdkBrcmStbNandFlashDma : IBusDevice
    {
        public uint StartAddress => RdkBrcmStbNand.FlashDmaPhys;
        public uint Size => 0x100;

        public byte Read8(uint off) => (byte)Read32(off);
        public void Write8(uint off, byte v) => Write32(off, v);
        public uint Read32(uint off)
        {
            off &= ~3u;
            // DMA master ready / descriptor done — enough for probe not to hang.
            if (off == 0x14)
                return 1u;
            return 0;
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            // FLASH_DMA_CTRL — acknowledge start so polling drivers advance.
            if (off == 0x0c && (value & 3) != 0) { }
        }
    }
}