using System.Collections.Generic;
using ProcessorEmulator.Emulation;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// BCM7435 EBI chip-select MMIO at phys 0x0041A800 (BCHP_EBI_CS_BASE_0).
    /// Linux brcmstb_mtd_setup() reads these before registering brcmnand.
    /// </summary>
    public sealed class RdkBcm7435Ebi : IBusDevice
    {
        // BCHP absolute phys; paired CS base (+0) and config (+4) every 8 bytes.
        public const uint PhysBase = 0x0041A800;
        public const uint MapSize = 0x100;

        // BCHP_EBI_CS_BASE_0_size_SIZE_128MB — low nibble of CS base register.
        internal const uint CsSize128Mb = 14;

        readonly uint[] _regs = new uint[MapSize / 4];

        public uint StartAddress => PhysBase;
        public uint Size => MapSize;

        public RdkBcm7435Ebi()
        {
            // 128 MiB window at 0x1C000000; size field in bits [3:0] per BCHP.
            _regs[0] = 0x1C000000u | CsSize128Mb;
            // CS0 enabled (NOR path); brcmstb overrides to NAND when NAND_CS_NAND_SELECT bit 8 is set.
            _regs[1] = 0x00000001u;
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
            int idx = (int)(off / 4);
            return idx >= 0 && idx < _regs.Length ? _regs[idx] : 0;
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            int idx = (int)(off / 4);
            if (idx >= 0 && idx < _regs.Length)
                _regs[idx] = value;
        }
    }
}