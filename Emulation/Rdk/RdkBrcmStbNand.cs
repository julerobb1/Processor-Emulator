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
        // DEVICE_SIZE index 7 → (4MiB << 7) = 512MiB, matching MT29F4G08 and cmdlinepart through rootfs@420MiB.
        const uint DefaultConfigCs0 = 0x00000007u;
        const uint DefaultAccCs0 = 0x0000040Cu; // SPARE_AREA + ECC level stub for v6.2

        // BCHP_NAND_CS_NAND_SELECT_EBI_CS_0_USES_NAND — tells EBI scan this CS is NAND.
        const uint Cs0UsesNand = 1u << 8;

        readonly byte[] _flash;
        readonly RdkBcm7435HifIntr2? _hifIntr;
        RdkBrcmStbNandFlashDma? _flashDma;
        readonly uint[] _fc = new uint[FcWords];
        readonly uint[] _perCs = new uint[0x100 / 4]; // CONFIG/ACC/TIMING windows 0x50..0x14F

        uint _cmdAddr;
        uint _cmdExt;
        uint _intfcStat;
        int _linuxIrq = 25;
        uint _csNandSelect;
        int _llByteIdx;
        byte _llPhase;
        long _fcLoadedByteOff = -1;

        public uint StartAddress { get; }
        public uint Size => MapSize;

        /// <summary>Diagnostic: incremented on each CMD_START write (gated self-test only).</summary>
        public int CmdStartCount { get; private set; }

        /// <summary>Diagnostic: highest byte offset observed in CMD_START (absolute NAND linear address).</summary>
        public long MaxCmdByteOffset { get; private set; }

        /// <summary>Diagnostic: FC/DMA path touched the cmdlinepart rootfs span.</summary>
        public bool TouchedRootfsRegion { get; private set; }

        /// <summary>Last CMD_ADDRESS/EXT as a linear NAND byte offset (used when a DMA desc leaves flash_addr=0).</summary>
        public long CurrentCmdByteOffset
        {
            get
            {
                long byteOff = ((long)(_cmdExt & 0xFFFF) << 32) | _cmdAddr;
                return byteOff < 0 ? 0 : byteOff;
            }
        }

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

        /// <summary>FLASH_DMA lives at +0x800 in some DT maps; delegate when guest uses one ioremap span.</summary>
        public void AttachFlashDma(RdkBrcmStbNandFlashDma dma) => _flashDma = dma;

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
            // mtdblock3 reads partition-relative offset 0; confirm Pace squashfs superblock magic landed correctly.
            if (img[(int)squashfsOffset] != (byte)'h' || img[(int)squashfsOffset + 1] != (byte)'s'
                || img[(int)squashfsOffset + 2] != (byte)'q' || img[(int)squashfsOffset + 3] != (byte)'s')
            {
                throw new InvalidOperationException(
                    "NAND backing at 0x" + squashfsOffset.ToString("X") + " missing squashfs hsqs magic");
            }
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

            // Second reg window folded into first 0x600-byte "nand" mapping on older BSPs.
            if (_flashDma != null && off >= 0x800 && off < 0x900)
                return _flashDma.Read32(off - 0x800);

            // BCHP_NAND_FLASH_CACHEi — page buffer for CPU/DMA (offset 0x400..0xBFF).
            if (off >= 0x400 && off < 0x400 + PageBytes)
            {
                EnsureFlashCacheLoaded();
                return _fc[(off - 0x400) / 4];
            }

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
            if (_flashDma != null && off >= 0x800 && off < 0x900)
            {
                _flashDma.Write32(off - 0x800, value);
                return;
            }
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
            // v6.2+ uses opcode in bits [4:0]; pre-0x602 used (opcode << 24) in CMD_START.
            int opLo = (int)(value & 0x1F);
            int opHi = (int)((value >> 24) & 0x1F);
            int op = opLo != 0 ? opLo : opHi;
            long byteOff = ((long)(_cmdExt & 0xFFFF) << 32) | _cmdAddr;
            if (byteOff < 0)
                byteOff = 0;
            if (byteOff > MaxCmdByteOffset)
                MaxCmdByteOffset = byteOff;

            // Drop prior INTFC "ready" bits; HIF CTLRDY stays until the guest W1C-clears it (Linux ack path).
            _intfcStat &= ~(StatCtrlReady | StatCacheValid);
            _fcLoadedByteOff = -1;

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

        void EnsureFlashCacheLoaded()
        {
            long byteOff = ((long)(_cmdExt & 0xFFFF) << 32) | _cmdAddr;
            if (byteOff < 0) byteOff = 0;
            if ((_intfcStat & StatCacheValid) != 0 && byteOff == _fcLoadedByteOff) return;
            LoadFcPage(byteOff);
            _intfcStat |= StatCacheValid;
        }

        void LoadFcPage(long byteOff)
        {
            NoteRootfsTouch(byteOff);
            _fcLoadedByteOff = byteOff;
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

        /// <summary>
        /// Copy a contiguous range from the linear NAND image into a host buffer (used by flash-DMA).
        /// </summary>
        internal void NoteRootfsTouch(long byteOff)
        {
            long end = RdkPx013Rootfs.RootfsPartitionOffset + 200L * 1024 * 1024;
            if (byteOff >= RdkPx013Rootfs.RootfsPartitionOffset && byteOff < end)
                TouchedRootfsRegion = true;
        }

        public void CopyFlashRange(long flashByteOff, byte[] dst, int dstOffset, int length)
        {
            NoteRootfsTouch(flashByteOff);
            if (length <= 0)
                return;
            int bo = (int)flashByteOff;
            if (bo >= 0 && (long)bo + length <= _flash.Length)
            {
                Buffer.BlockCopy(_flash, bo, dst, dstOffset, length);
                return;
            }
            for (int i = 0; i < length; i++)
                dst[dstOffset + i] = ReadFlashByte(bo + i);
        }
    }

    /// <summary>
    /// Flash-DMA at BCHP 0x0041D000 for brcm,brcmnand-v6.2 (flash_dma_regs_v0: CTRL +0x08, STATUS +0x10).
    /// </summary>
    public sealed class RdkBrcmStbNandFlashDma : IBusDevice
    {
        readonly RdkBrcmStbNand _nand;
        readonly MipsBus _bus;
        readonly RdkBcm7435HifIntr2? _hif;
        readonly RamDevice? _dram0;
        byte[] _pageScratch = new byte[PageBytes];

        // v6.2 NAND revision uses 32-bit FIRST_DESC only (no EXT register).
        uint _descPa;
        // STATUS register: driver polls after dma_done wait.
        uint _dmaStatus = 1;

        /// <summary>Gated self-test: FLASH_DMA_CTRL run cycles.</summary>
        public int CtrlRunCount { get; private set; }

        /// <summary>Diagnostic: highest flash linear offset copied by flash-DMA.</summary>
        public long MaxFlashDmaByteOffset { get; private set; }

        /// <summary>Diagnostic: flash linear address used by the most recent DMA descriptor.</summary>
        public long LastFlashAddr { get; private set; }

        /// <summary>Diagnostic: descriptors executed in the last FLASH_DMA_CTRL run (linked list).</summary>
        public int LastDescriptorCount { get; private set; }

        public RdkBrcmStbNandFlashDma(RdkBrcmStbNand nand, MipsBus bus, RdkBcm7435HifIntr2? hif, RamDevice? dram0 = null)
        {
            _nand = nand;
            _bus = bus;
            _hif = hif;
            _dram0 = dram0;
        }

        public uint StartAddress => RdkBrcmStbNand.FlashDmaPhys;
        public uint Size => 0x100;

        public byte Read8(uint off) => (byte)Read32(off);
        public void Write8(uint off, byte v) => Write32(off, v);

        public uint Read32(uint off)
        {
            off &= ~3u;
            // flash_dma_regs_v0::FLASH_DMA_STATUS
            if (off == 0x10)
                return _dmaStatus;
            // flash_dma_regs_v0::FLASH_DMA_ERROR_STATUS — no ECC fault injected
            if (off == 0x18)
                return 0;
            return 0;
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            switch (off)
            {
                // FIRST_DESC: physical address of brcm_nand_dma_desc (coherent, 32-bit on v6.2).
                case 0x04:
                    _descPa = FoldLinuxDmaPhys(value);
                    break;
                // FLASH_DMA_CTRL: bit0 run, bit1 wake — brcmnand_dma_run writes 0x03.
                case 0x08 when (value & 3u) != 0:
                    CtrlRunCount++;
                    CompleteDmaTransfer();
                    break;
                // v1 layout fallback if revision probe selected flash_dma_regs_v1.
                case 0x0c when (value & 3u) != 0:
                    CtrlRunCount++;
                    CompleteDmaTransfer();
                    break;
            }
        }

        // Walk the FIRST_DESC linked list; raise hif_l2 bit 4 for brcmnand_dma_irq.
        void CompleteDmaTransfer()
        {
            LastDescriptorCount = 0;
            uint descPa = _descPa;
            uint guard = 0;
            while (descPa != 0 && guard++ < 256)
            {
                LastDescriptorCount++;
                uint next = ReadPhys32(descPa);
                RunDecodedDescriptor(descPa, DecodeFlashDmaDescriptor(descPa));
                if (next == 0 || next == descPa)
                    break;
                descPa = FoldLinuxDmaPhys(next);
            }
            _dmaStatus = 1;
            _hif?.PulseFlashDmaDone();
            // brcmnand_ctlrdy_irq ignores CTLRDY while dma_pending; DMA path must clear ctlrdy storm.
            _hif?.ClearNandCtlReady();
        }

        struct DmaDescFields
        {
            public ulong FlashAddr;
            public uint DramPa;
            public int Length;
            public int StatusValidOff;
        }

        DmaDescFields DecodeFlashDmaDescriptor(uint descPa)
        {
            var packed = new DmaDescFields
            {
                DramPa = ReadPhys32(descPa + 8),
                Length = DmaTransferBytes(ReadPhys32(descPa + 12)),
                FlashAddr = ReadPhys32(descPa + 20),
                StatusValidOff = 28,
            };
            var compact = new DmaDescFields
            {
                DramPa = ReadPhys32(descPa + 4),
                Length = DmaTransferBytes(ReadPhys32(descPa + 8)),
                FlashAddr = ReadPhys32(descPa + 12),
                StatusValidOff = 20,
            };
            uint dramLo = ReadPhys32(descPa + 12);
            uint dramHi = ReadPhys32(descPa + 16);
            var mainline = new DmaDescFields
            {
                DramPa = (uint)(((ulong)dramHi << 32) | dramLo),
                Length = DmaTransferBytes(ReadPhys32(descPa + 20)),
                FlashAddr = ((ulong)ReadPhys32(descPa + 32) << 32) | ReadPhys32(descPa + 28),
                StatusValidOff = 40,
            };
            int scorePacked = ScoreDmaFields(packed);
            int scoreMain = ScoreDmaFields(mainline);
            int scoreCompact = ScoreDmaFields(compact);
            if (scorePacked >= scoreMain && scorePacked >= scoreCompact && scorePacked > 0)
                return packed;
            if (scoreMain == 0 && scoreCompact == 0 && scorePacked == 0)
                return mainline;
            return scoreMain >= scoreCompact ? mainline : compact;
        }

        int ScoreDmaFields(in DmaDescFields d)
        {
            int s = 0;
            // flash_addr=0 is the empty/CMD_ADDRESS-fallback case — do not prefer it over a real offset.
            if (d.FlashAddr == 0)
                s -= 2;
            else if (d.FlashAddr < 0x20000000UL)
                s += 2;
            else
                s -= 3; // looks like a DRAM/bus pointer sitting in the flash field
            if (d.Length >= PageBytes && d.Length <= 0x400000 && (d.Length % PageBytes) == 0)
                s += 2;
            uint dram = FoldLinuxDmaPhys(d.DramPa);
            if (d.DramPa != 0 && dram < 0x20000000u)
                s += 2;
            else if (d.DramPa == 0)
                s -= 3;
            if (d.FlashAddr >= (ulong)RdkPx013Rootfs.RootfsPartitionOffset
                && d.FlashAddr < (ulong)(RdkPx013Rootfs.RootfsPartitionOffset + 200L * 1024 * 1024))
                s += 3;
            return s;
        }

        void RunDecodedDescriptor(uint descPa, DmaDescFields d)
        {
            if (d.FlashAddr == 0)
                d.FlashAddr = (ulong)_nand.CurrentCmdByteOffset;
            LastFlashAddr = (long)d.FlashAddr;
            if (d.DramPa == 0 || d.Length <= 0)
            {
                WritePhys32(descPa + (uint)d.StatusValidOff, 1);
                return;
            }
            long flashEnd = (long)d.FlashAddr + d.Length;
            if (flashEnd > MaxFlashDmaByteOffset)
                MaxFlashDmaByteOffset = flashEnd;
            CopyFlashToGuestPa((long)d.FlashAddr, d.DramPa, d.Length);
            WritePhys32(descPa + (uint)d.StatusValidOff, 1);
        }

        // Zero length means a dummy descriptor (do not invent a 2 KiB copy from flash 0).
        static int DmaTransferBytes(uint tfrLen) =>
            tfrLen > 0 && tfrLen <= 0x400000u ? (int)tfrLen : 0;

        const int PageBytes = 2048;

        // Copy host-backed NAND bytes into the guest DMA buffer (one 2 KiB NAND page per step).
        void CopyFlashToGuestPa(long flashByteOff, uint dramPa, int length)
        {
            // Normalize Pace/Linux physical aliases before we write the DMA bounce buffer.
            dramPa = FoldLinuxDmaPhys(dramPa);
            int copied = 0;
            while (copied < length)
            {
                int chunk = Math.Min(PageBytes, length - copied);
                _nand.CopyFlashRange(flashByteOff, _pageScratch, 0, chunk);
                uint destPa = dramPa + (uint)copied;
                if (_dram0 != null && destPa < _dram0.Size && destPa + chunk <= _dram0.Size)
                    _dram0.LoadData(destPa, _pageScratch, chunk);
                else
                {
                    for (int i = 0; i < chunk; i++)
                        _bus.Write8(PhysToKseg0(destPa + (uint)i), _pageScratch[i]);
                }
                copied += chunk;
                flashByteOff += chunk;
            }
        }

        public static uint PhysToKseg0(uint phys)
        {
            phys = FoldLinuxDmaPhys(phys);
            if (phys >= 0x80000000u) return phys;
            return 0x80000000u | (phys & 0x1FFFFFFFu);
        }

        /// <summary>
        /// Map Linux MIPS bus/DMA physical addresses onto this emulator's DRAM0 window (starts at phys 0).
        /// </summary>
        public static uint FoldLinuxDmaPhys(uint phys)
        {
            // User TLB PFNs at +512MB fold onto DRAM0 (see MipsBus.PerformTlbLookup).
            if (phys >= 0x20000000u && phys < 0x40000000u)
                return phys - 0x20000000u;
            // dma_map_single on this 3.3 image uses +1GiB style bus addresses (e.g. 0x401A6000).
            if (phys >= 0x40000000u && phys < 0x60000000u)
                return phys - 0x40000000u;
            return phys;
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