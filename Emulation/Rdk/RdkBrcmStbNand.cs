using System;
using System.IO;
using ProcessorEmulator.Emulation;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// File-backed BRCM STB NAND (brcmnand-v6.x @ phys 0x0041C800) for squashfs on mtdblock.
    /// </summary>
    /// <summary>Second mmap window; BCM boards differ on whether nand is at 0x0041c800 or 0x1041c800.</summary>
    public sealed class RdkBrcmStbNandAlias : IBusDevice
    {
        readonly RdkBrcmStbNand _core;
        public RdkBrcmStbNandAlias(RdkBrcmStbNand core, uint start) { _core = core; StartAddress = start; }
        public uint StartAddress { get; }
        public uint Size => _core.Size;
        public byte Read8(uint off) => _core.Read8(off);
        public void Write8(uint off, byte v) => _core.Write8(off, v);
        public uint Read32(uint off) => _core.Read32(off);
        public void Write32(uint off, uint v) => _core.Write32(off, v);
    }

    public sealed class RdkBrcmStbNand : IBusDevice
    {
        public const uint DefaultStart = RdkPx013Rootfs.NandPhysBase;
        public const uint MapSize = 0x1000;
        const int PageBytes = 2048;
        const int FcWords = PageBytes / 4;

        readonly byte[] _flash;
        readonly Action<int>? _pulseIrq;
        readonly uint[] _fc = new uint[FcWords];
        uint _cmdAddr;
        uint _cmdExt;
        uint _intfc = 0x80000000u;
        int _nandIrq = 67;
        int _llIdIdx;
        readonly byte[] _nandId = { 0x2C, 0xF1, 0x00, 0x95, 0x00, 0x00, 0x00, 0x00 };

        public uint StartAddress { get; }
        public uint Size => MapSize;

        public RdkBrcmStbNand(byte[] flashImage, uint start = DefaultStart, Action<int>? pulseIrq = null)
        {
            StartAddress = start;
            _flash = flashImage ?? throw new ArgumentNullException(nameof(flashImage));
            _pulseIrq = pulseIrq;
        }

        public static byte[] LoadFlashImage(string squashfsPath, int totalBytes = RdkPx013Rootfs.DefaultFlashBytes,
            long squashfsOffset = RdkPx013Rootfs.RootfsPartitionOffset)
        {
            byte[] img = new byte[totalBytes];
            for (int i = 0; i < img.Length; i++)
                img[i] = 0xFF;
            byte[] blob = File.ReadAllBytes(squashfsPath);
            if (squashfsOffset < 0 || squashfsOffset + blob.LongLength > img.Length)
                throw new InvalidOperationException("rootfs image does not fit NAND partition offset=" + squashfsOffset);
            Buffer.BlockCopy(blob, 0, img, (int)squashfsOffset, blob.Length);
            return img;
        }

        public void SetIrqLine(int linuxIrq) => _nandIrq = linuxIrq;

        public byte Read8(uint off) => (byte)(Read32(off & ~3u) >> (int)((off & 3) * 8));

        public void Write8(uint off, byte value)
        {
            uint al = off & ~3u;
            uint cur = Read32(al);
            int sh = (int)((off & 3) * 8);
            cur = (cur & ~(0xFFu << sh)) | ((uint)value << sh);
            Write32(al, cur);
        }

        public uint Read32(uint off)
        {
            off &= ~3u;
            if (off >= 0x400 && off < 0x400 + PageBytes)
                return _fc[(off - 0x400) / 4];
            switch (off)
            {
                case 0x00: return 0x00000602u; // BRCMNAND v6.2
                case 0x14: return _intfc;
                case 0x19c: return (uint)(_llIdIdx < _nandId.Length ? _nandId[_llIdIdx++] : 0);
                case 0x194: return 0x2C000000u | (uint)(_nandId[1] << 8);
                case 0x198: return 0xF1000000u;
                case 0x800: return 1; // FLASH_DMA_REVISION
                case 0x814: return 0; // FLASH_DMA_STATUS idle
                default:
                    return 0;
            }
        }

        public void Write32(uint off, uint value)
        {
            off &= ~3u;
            switch (off)
            {
                case 0x08:
                    _cmdExt = value;
                    break;
                case 0x0c:
                    _cmdAddr = value;
                    break;
                case 0x20:
                    if ((value & 0x80000) != 0)
                        _llIdIdx = 0;
                    break;
                case 0x04:
                    OnCmdStart(value);
                    break;
                case 0x80c:
                    if ((value & 3) != 0)
                        CompleteDma();
                    break;
            }
        }

        void OnCmdStart(uint value)
        {
            if (value == 0) return;
            long byteOff = ((long)(_cmdExt & 0xFFFF) << 32) | _cmdAddr;
            if (byteOff < 0) byteOff = 0;
            LoadFcPage(byteOff);
            _intfc = 0xC0000001u;
            _pulseIrq?.Invoke(_nandIrq);
        }

        void CompleteDma()
        {
            _intfc = 0xC0000000u;
            _pulseIrq?.Invoke(_nandIrq + 1);
        }

        void LoadFcPage(long byteOff)
        {
            for (int w = 0; w < FcWords; w++)
            {
                int bo = (int)byteOff + w * 4;
                uint word = 0xFFFFFFFFu;
                if (bo >= 0 && bo + 3 < _flash.Length)
                {
                    word = (uint)(_flash[bo] | (_flash[bo + 1] << 8) | (_flash[bo + 2] << 16) | (_flash[bo + 3] << 24));
                }
                _fc[w] = word;
            }
        }
    }
}