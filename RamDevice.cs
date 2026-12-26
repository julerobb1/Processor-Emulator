using System;

namespace ProcessorEmulator.Emulation
{
    public class RamDevice : IBusDevice
    {
        public uint StartAddress { get; }
        public uint Size { get; }
        private readonly byte[] _memory;
        public byte[] Memory => _memory; // PACE_HOG snapshot

        public RamDevice(uint startAddress, uint size)
        {
            StartAddress = startAddress;
            Size = size;
            _memory = new byte[size];
        }

        public uint Read32(uint offset)
        {
            if (offset + 4 > Size) return 0; // Or throw
            return (uint)(_memory[offset] |
                          (_memory[offset + 1] << 8) |
                          (_memory[offset + 2] << 16) |
                          (_memory[offset + 3] << 24));
        }

        public void Write32(uint offset, uint value)
        {
            if (offset + 4 > Size) return; // Or throw
            _memory[offset] = (byte)(value & 0xFF);
            _memory[offset + 1] = (byte)((value >> 8) & 0xFF);
            _memory[offset + 2] = (byte)((value >> 16) & 0xFF);
            _memory[offset + 3] = (byte)((value >> 24) & 0xFF);
        }
        
        public byte Read8(uint offset)
        {
            if (offset >= Size) return 0;
            return _memory[offset];
        }

        public void Write8(uint offset, byte value)
        {
            if (offset >= Size) return;
            _memory[offset] = value;
        }

        public void LoadData(uint offset, byte[] data)
        {
            Array.Copy(data, 0, _memory, offset, data.Length);
        }

        /// <summary>Copy the first <paramref name="length"/> bytes of <paramref name="data"/> into RAM.</summary>
        public void LoadData(uint offset, byte[] data, int length)
        {
            Array.Copy(data, 0, _memory, offset, length);
        }
    }

    // Second physical window onto the same DRAM. BCM7435 Linux 3.3 uses
    // kseg0 (phys 0) for memcpy/page_address and TLB PFNs at +512MB
    // (PHYS_OFFSET / high page-to-pfn) for user mappings.
    public sealed class AliasedRamDevice : IBusDevice
    {
        readonly RamDevice _ram;
        public uint StartAddress { get; }
        public uint Size { get; }

        public AliasedRamDevice(RamDevice ram, uint startAddress, uint size)
        {
            _ram = ram ?? throw new ArgumentNullException(nameof(ram));
            StartAddress = startAddress;
            Size = size;
        }

        uint Map(uint offset) => offset; // alias window is 1:1 onto ram[0..]

        public uint Read32(uint offset) => _ram.Read32(Map(offset));
        public void Write32(uint offset, uint value) => _ram.Write32(Map(offset), value);
        public byte Read8(uint offset) => _ram.Read8(Map(offset));
        public void Write8(uint offset, byte value) => _ram.Write8(Map(offset), value);
    }
}
