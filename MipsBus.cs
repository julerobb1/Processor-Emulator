using System;
using ProcessorEmulator.Core;

namespace ProcessorEmulator.Emulation
{
    /// <summary>
    /// Manages the MIPS address space, routing memory accesses to the correct devices.
    /// This implementation uses a fast lookup table for O(1) device discovery.
    /// </summary>
    public class MipsBus
    {
        // A lookup table mapping the upper 16 bits of the address space to a device.
        // This gives 65,536 entries, each covering a 64KB chunk of the 4GB address space.
        private readonly IBusDevice[] _lookupTable = new IBusDevice[1 << 16];
        private readonly System.Collections.Generic.List<IBusDevice> _devices = new System.Collections.Generic.List<IBusDevice>();
        // Sub-page overlays checked before the 64KB lookup so they do not
        // steal a whole slot (BcmSysControlRegs at 0x10400000: calib 07C0/07C8, tick 07D4).
        private readonly System.Collections.Generic.List<IBusDevice> _overlays = new System.Collections.Generic.List<IBusDevice>();

        private readonly CP0 _cp0;
        public bool IsBigEndian { get; set; } = true; // Default to Big Endian for MIPS set-top boxes
        // HOST-ASSISTED: Linux 4.1 BMIPS vec0 jumps to kernel_entry, not tlb_refill. Map
        // kuseg pages on demand until trap_init installs real handlers.
        public static bool Px022IdentityTlbAssist;
        /// <summary>PX022 Linux 4.1 bmips: some firmware paths ERET into useg with EPC=phys
        /// offset (0xB04, 0x3ACFD0). Promote to kseg0 and stay in kernel mode.</summary>
        public static bool Px022EretLowKsegFix;
        // PX022AN 512 MB @0 + 512 MB @0x20000000
        public const uint Px022DramBytes = 0x40000000u;

        // Observe-only CP0 view for PcSampler.
        public string Cp0Snapshot() => _cp0 == null ? "cp0=null" : "Status=0x" + _cp0.Status.ToString("X8") + " Cause=0x" + _cp0.Cause.ToString("X8") + " Count=0x" + _cp0.Count.ToString("X8") + " Compare=0x" + _cp0.Compare.ToString("X8") + " EPC=0x" + _cp0.EPC.ToString("X8") + " BadVA=0x" + _cp0.BadVAddr.ToString("X8");

        public MipsBus(CP0 cp0)
        {
            _cp0 = cp0;
        }

        public uint PeekEpc()
        {
            return _cp0 != null ? _cp0.EPC : 0;
        }

        public void PokeEpc(uint epc)
        {
            if (_cp0 != null)
                _cp0.EPC = epc;
        }

        // Live f9afdbc: after heal=1 at
        // 0x80057470, EXL left the jal
        // unexecuted (fallthrough log-only).
        // Clear EXL/Cause when EPC is that
        // site so a re-fetch runs dump jal.
        public void ClearExlIfEpc(uint epc)
        {
            if (_cp0 == null || epc == 0 || (epc & 3) != 0)
                return;
            uint cur = _cp0.EPC;
            if (cur != epc && cur != epc + 4)
                return;
            _cp0.Status &= ~(1u << 1);
            _cp0.Cause &= 0x7FFFFF83u;
            _cp0.EPC = epc;
        }

        // Dump-true trampoline 0x80014F40
        // mtc0 $0,$12 (Status:=0). Do not
        // invent KSEG / pages.
        public bool TryExecDumpMemMtc0ZeroStatus(uint insn)
        {
            if (insn != 0x40806000u || _cp0 == null)
                return false;
            _cp0.WriteRegister(12, 0);
            return true;
        }

        // Dump-true 0x80014F2C mtc0 $t0,$12
        // (Status:=rt). Do not invent
        // KSEG / KData / pages.
        public bool TryExecDumpMemMtc0Status(uint insn, uint value)
        {
            if ((insn >> 26) != 16 || ((insn >> 21) & 31) != 4
                || ((insn >> 11) & 31) != 12 || _cp0 == null)
                return false;
            _cp0.WriteRegister(12, value);
            return true;
        }

        public bool TryFindTlbPfn(uint vaddr, out uint pfn, out bool valid)
        {
            return _cp0.TryFindTlbPfn(vaddr, out pfn, out valid);
        }

        /// <summary>
        /// Maps a device to a specific range of the address space.
        /// </summary>
        // PACE_HOG: skip the WinCE VA remap hooks (off by default).
        public static bool NoCeHooks;

        private IBusDevice DevAt(uint paddr, out uint off)
        {
            for (int i = 0; i < _overlays.Count; i++)
            {
                IBusDevice o = _overlays[i];
                uint start = o.StartAddress;
                if (paddr >= start && (paddr - start) < o.Size)
                {
                    off = paddr - start;
                    return o;
                }
            }
            IBusDevice d = _lookupTable[paddr >> 16];
            off = d != null ? paddr - d.StartAddress : 0;
            return d;
        }

        private IBusDevice RawDev(uint vaddr, bool store, out uint off)
        {
            uint p = Translate(vaddr, store);
            IBusDevice d = DevAt(p, out off);
            if (d == null)
                throw new AddressErrorException($"{(store ? "Write to" : "Read from")} unmapped physical address 0x{p:X8}");
            return d;
        }

        /// <summary>
        /// Sub-page device that does not claim a 64KB lookup slot.
        /// EXTRAROM_BTV IR lives at phys 0x10400140/0x10400144 only, leaving
        /// BcmSysControlRegs (calib 07C0/07C8, tick 07D4) on 0x10400000.
        /// </summary>
        public void AddOverlayDevice(IBusDevice device)
        {
            if (device == null)
                throw new ArgumentNullException(nameof(device));
            if (device.Size == 0)
                throw new ArgumentException("overlay size must be non-zero", nameof(device));
            _overlays.Add(device);
        }

        public void AddDevice(IBusDevice device)
        {
            // Determine the start and end indices in the lookup table
            uint startIdx = device.StartAddress >> 16;
            uint endIdx = (device.StartAddress + device.Size - 1) >> 16;

            for (uint i = startIdx; i <= endIdx; i++)
            {
                if (_lookupTable[i] != null)
                {
                    throw new InvalidOperationException($"Address space conflict. Block 0x{i:X4}0000 is already mapped.");
                }
                _lookupTable[i] = device;
            }
            _devices.Add(device);
        }

        public void Tick(int cycles)
        {
            for (int i = 0; i < _devices.Count; i++)
            {
                if (_devices[i] is BcmSysControlRegs sysctl)
                    sysctl.Tick(cycles);
            }
        }
        
        public uint Translate(uint vaddr)
        {
            return Translate(vaddr, isStore: false);
        }

        public uint Translate(uint vaddr, bool isStore)
        {
            // User mode may not touch kernel segments; that is AdEL/AdES, not a TLB miss.
            if (MipsCpuEmulator.Mips32Ext && _cp0.IsUserMode && vaddr >= 0x80000000u)
                throw new GuestAddressErrorException(vaddr, isStore);

            // kseg0 (0x80000000 - 0x9FFFFFFF) and kseg1 (0xA0000000 - 0xBFFFFFFF)
            // are unmapped (direct mapped) physical memory regions.
            if ((vaddr & 0xE0000000) == 0x80000000 || (vaddr & 0xE0000000) == 0xA0000000)
            {
                return vaddr & 0x1FFFFFFF; // Direct map to lower 512MB physical
            }

            return PerformTlbLookup(vaddr, isStore);
        }

        private uint PerformTlbLookup(uint vaddr, bool isStore)
        {
            CP0.TlbTranslateStatus status = _cp0.TryTranslate(vaddr, isStore, out uint paddr);
            if (status == CP0.TlbTranslateStatus.Hit)
            {
                // PX013AN Linux 3.3: user PTEs carry PFNs at +512MB while
                // page_address/kseg0 memcpy uses phys 0. Fold that window
                // back onto DRAM0. Do not alias the 0x20000000 bus itself
                // (the kernel panics on DRAM0 wraparound if 0 and 0x20000000
                // read as the same memory).
                if (MipsCpuEmulator.Mips32Ext && vaddr < 0x80000000u
                    && paddr >= 0x20000000u && paddr < 0x40000000u)
                    paddr -= 0x20000000u;
                return paddr;
            }

            if (TryPx022IdentityRefill(vaddr, isStore, status, out paddr))
                return paddr;

            bool invalid = status == CP0.TlbTranslateStatus.Invalid;
            bool modified = status == CP0.TlbTranslateStatus.Modified;
            string kind = modified ? "TLB Modified" : invalid ? "TLB Invalid" : "TLB Miss";
            throw new TlbMissException($"{kind} for virtual address 0x{vaddr:X8}", vaddr, isStore, invalid, modified);
        }

        public bool TryPx022Refill(uint vaddr, bool isStore)
        {
            CP0.TlbTranslateStatus st = _cp0.TryTranslate(vaddr, isStore, out _);
            if (st == CP0.TlbTranslateStatus.Hit)
                return true;
            return TryPx022IdentityRefill(vaddr, isStore, st, out _);
        }

        bool TryPx022IdentityRefill(uint vaddr, bool isStore, CP0.TlbTranslateStatus status, out uint paddr)
        {
            paddr = 0;
            if (!Px022IdentityTlbAssist || !MipsCpuEmulator.Mips32Ext)
                return false;
            if (vaddr >= 0x80000000u && vaddr < 0xC0000000u)
                return false;
            if (vaddr < 0x80000000u)
            {
                // UM below 4MB still aliases head.S (PC promote handles fetch); kernel
                // copy_to_user at e.g. 0x0003E000 needs identity PTEs for TLBS in 0x803ad0d8.
                if (_cp0.IsUserMode && vaddr < 0x00400000u)
                    return false;
            }
            if (status == CP0.TlbTranslateStatus.Modified)
            {
                if (!_cp0.TrySetTlbDirty(vaddr))
                    return false;
                if (_cp0.TryTranslate(vaddr, isStore, out paddr) == CP0.TlbTranslateStatus.Hit)
                {
                    if (paddr >= 0x20000000u && paddr < 0x40000000u)
                        paddr -= 0x20000000u;
                    return true;
                }
                return false;
            }
            if (status != CP0.TlbTranslateStatus.Miss && status != CP0.TlbTranslateStatus.Invalid)
                return false;
            uint phys;
            if (vaddr < 0x80000000u)
                phys = vaddr;
            else if (vaddr >= 0xC0000000u)
                phys = vaddr & 0x1FFFFFFFu;
            else
                return false;
            if (phys >= Px022DramBytes)
                return false;
            uint pfn = (phys & 0xFFFFF000u) >> 12;
            _cp0.PrepareTlbException(vaddr);
            _cp0.EntryLo0 = (pfn << 6) | 6u;
            _cp0.EntryLo1 = ((pfn + 1) << 6) | 6u;
            _cp0.WriteRegister(5, 0);
            _cp0.WriteTLBEntryRandom();
            if (_cp0.TryTranslate(vaddr, isStore, out paddr) != CP0.TlbTranslateStatus.Hit)
                return false;
            if (paddr >= 0x20000000u && paddr < 0x40000000u)
                paddr -= 0x20000000u;
            return true;
        }

        private static uint Swap(uint value)
        {
            return ((value & 0xFF000000) >> 24) |
                   ((value & 0x00FF0000) >> 8) |
                   ((value & 0x0000FF00) << 8) |
                   ((value & 0x000000FF) << 24);
        }

        public uint Read32(uint vaddr)
        {
            if (NoCeHooks && !IsBigEndian) { var d = RawDev(vaddr, false, out uint o); return d.Read32(o); }
            uint origVa0 = vaddr;
            vaddr = CeRomTocFiles.MapBindImpIatRealVa(vaddr);
            vaddr = CeRomTocFiles.MapDdiNopProcessInfoVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispFetchVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesTextBaseVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData3Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesText2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopCoredllImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesysSlot2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesys48dVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopVallocDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopDestVa(vaddr);
            vaddr = CeRomTocFiles.MapProcessHeapSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapCoredllSharedVa(this, vaddr);
            vaddr = CeRomTocFiles.MapFirmwareSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapVallocHostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomE32HostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocSrcVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocDestVa(vaddr);
            vaddr = CeRomTocFiles.MapExeXipVa(this, vaddr);
            vaddr = CeRomTocFiles.MapUserKDataVa(vaddr);
            vaddr = CeRomTocFiles.MapFfffF000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapFfffE000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr7eb8Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr1db0Va(this, vaddr);
            vaddr = CeRomTocFiles.MapStk2470Va(this, vaddr);
            vaddr = CeRomTocFiles.MapC0000088Va(this, vaddr);
            vaddr = CeRomTocFiles.MapBadAVa(this, vaddr);
            if (CeRomTocFiles.TrySkipFfffFe54LoadZero(this, vaddr))
                return 0;
            if (CeRomTocFiles.TrySkipBadALhuZero(this, vaddr))
                return 0;
            uint paddr = Translate(vaddr, isStore: false);
            IBusDevice device = DevAt(paddr, out uint devOff);

            if (device != null)
            {
                uint val = device.Read32(devOff);
                PcSampler.NoteR(paddr, vaddr, val, origVa0);
                return IsBigEndian ? Swap(val) : val;
            }
            throw new AddressErrorException($"Read from unmapped physical address 0x{paddr:X8}");
        }

        public void Write32(uint vaddr, uint value)
        {
            if (NoCeHooks && !IsBigEndian) { var d = RawDev(vaddr, true, out uint o); d.Write32(o, value); return; }
            HostHardDisk.NoteDispC8Write(vaddr, value, this);
            uint origVa = vaddr;
            vaddr = CeRomTocFiles.MapBindImpIatRealVa(vaddr);
            vaddr = CeRomTocFiles.MapDdiNopProcessInfoVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispFetchVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesTextBaseVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData3Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesText2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopCoredllImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesysSlot2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesys48dVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopVallocDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopDestVa(vaddr);
            vaddr = CeRomTocFiles.MapProcessHeapSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapCoredllSharedVa(this, vaddr);
            vaddr = CeRomTocFiles.MapFirmwareSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapVallocHostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomE32HostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocSrcVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocDestVa(vaddr);
            vaddr = CeRomTocFiles.MapUserKDataVa(vaddr);
            vaddr = CeRomTocFiles.MapFfffF000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapFfffE000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr7eb8Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr1db0Va(this, vaddr);
            vaddr = CeRomTocFiles.MapStk2470Va(this, vaddr);
            vaddr = CeRomTocFiles.MapC0000088Va(this, vaddr);
            vaddr = CeRomTocFiles.MapBadAVa(this, vaddr);
            if (CeRomTocFiles.TrySkipC0000088Store(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkipFfffE000ListInsertStore(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkipFfffF000ListInsertStore(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkipPage0ListInsertStore(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkipLowUsegListInsertStore(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkipListInsertAnyDestMiss(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkip15C28StkStore(this, vaddr))
                return;
            if (CeRomTocFiles.TrySkipBadABeforeE000DestMissStore(this, vaddr))
                return;
            PcSampler.NoteW(this, origVa, vaddr, value);
            CeRomTocFiles.TryNoteDdiNopIatStore(origVa, vaddr, value);
            CeRomTocFiles.TryNoteBindImpIatSw(origVa, value);
            bool watch = CeRomTocFiles.TryNoteDdiNopDecompStore(vaddr, value);
            try
            {
                uint paddr = Translate(vaddr, isStore: true);
                IBusDevice device = DevAt(paddr, out uint devOff);

                if (device != null)
                {
                    uint valueToStore = IsBigEndian ? Swap(value) : value;
                    device.Write32(devOff, valueToStore);
                    return;
                }
                throw new AddressErrorException($"Write to unmapped physical address 0x{paddr:X8}");
            }
            catch
            {
                if (watch)
                    CeRomTocFiles.TryNoteDdiNopDecompStoreThrow(vaddr);
                throw;
            }
        }
        
        public byte Read8(uint vaddr)
        {
            if (NoCeHooks && !IsBigEndian) { var d = RawDev(vaddr, false, out uint o); return d.Read8(o); }
            vaddr = CeRomTocFiles.MapBindImpIatRealVa(vaddr);
            vaddr = CeRomTocFiles.MapDdiNopProcessInfoVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispFetchVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesTextBaseVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData3Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesText2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopCoredllImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesysSlot2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesys48dVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopVallocDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopDestVa(vaddr);
            vaddr = CeRomTocFiles.MapProcessHeapSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapCoredllSharedVa(this, vaddr);
            vaddr = CeRomTocFiles.MapFirmwareSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapVallocHostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomE32HostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocSrcVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocDestVa(vaddr);
            vaddr = CeRomTocFiles.MapExeXipVa(this, vaddr);
            vaddr = CeRomTocFiles.MapUserKDataVa(vaddr);
            vaddr = CeRomTocFiles.MapFfffF000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapFfffE000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr7eb8Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr1db0Va(this, vaddr);
            vaddr = CeRomTocFiles.MapStk2470Va(this, vaddr);
            vaddr = CeRomTocFiles.MapC0000088Va(this, vaddr);
            vaddr = CeRomTocFiles.MapBadAVa(this, vaddr);
            if (CeRomTocFiles.TrySkipFfffFe54LoadZero(this, vaddr))
                return 0;
            if (CeRomTocFiles.TrySkipBadALhuZero(this, vaddr))
                return 0;
            uint paddr = Translate(vaddr, isStore: false);
            IBusDevice device = DevAt(paddr, out uint devOff);

            if (device != null)
            {
                // For byte access, endianness of the byte itself doesn't matter,
                // but the address translation must be correct.
                return device.Read8(devOff);
            }
            throw new AddressErrorException($"Read from unmapped physical address 0x{paddr:X8}");
        }

        public void Write8(uint vaddr, byte value)
        {
            if (NoCeHooks && !IsBigEndian) { var d = RawDev(vaddr, true, out uint o); d.Write8(o, value); return; }
            HostHardDisk.NoteDispC8Write(vaddr, value, this);
            vaddr = CeRomTocFiles.MapBindImpIatRealVa(vaddr);
            vaddr = CeRomTocFiles.MapDdiNopProcessInfoVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispFetchVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesTextBaseVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesDispData3Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesText2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopGwesImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopCoredllImageVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesysSlot2Va(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopFilesys48dVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopVallocDataVa(this, vaddr);
            vaddr = CeRomTocFiles.MapDdiNopDestVa(vaddr);
            vaddr = CeRomTocFiles.MapProcessHeapSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapCoredllSharedVa(this, vaddr);
            vaddr = CeRomTocFiles.MapFirmwareSlotVa(this, vaddr);
            vaddr = CeRomTocFiles.MapVallocHostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomE32HostVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocSrcVa(vaddr);
            vaddr = CeRomTocFiles.MapExtraRomTocDestVa(vaddr);
            vaddr = CeRomTocFiles.MapUserKDataVa(vaddr);
            vaddr = CeRomTocFiles.MapFfffF000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapFfffE000Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr7eb8Va(this, vaddr);
            vaddr = CeRomTocFiles.MapJalr1db0Va(this, vaddr);
            vaddr = CeRomTocFiles.MapStk2470Va(this, vaddr);
            vaddr = CeRomTocFiles.MapC0000088Va(this, vaddr);
            vaddr = CeRomTocFiles.MapBadAVa(this, vaddr);
            if (CeRomTocFiles.TrySkipFfffE000SbZero(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkipFfffE428SbJalr(this, vaddr, value))
                return;
            if (CeRomTocFiles.TrySkipFfffEa88Sb(this, vaddr, value))
                return;
            bool watch = CeRomTocFiles.TryNoteDdiNopDecompStore(vaddr, value);
            try
            {
                uint paddr = Translate(vaddr, isStore: true);
                IBusDevice device = DevAt(paddr, out uint devOff);

                if (device != null)
                {
                    device.Write8(devOff, value);
                    return;
                }
                throw new AddressErrorException($"Write to unmapped physical address 0x{paddr:X8}");
            }
            catch
            {
                if (watch)
                    CeRomTocFiles.TryNoteDdiNopDecompStoreThrow(vaddr);
                throw;
            }
        }

        public void WriteBytes(uint vaddr, byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));

            for (uint i = 0; i < data.Length; i++)
            {
                Write8(vaddr + i, data[i]);
            }
        }
    }
}