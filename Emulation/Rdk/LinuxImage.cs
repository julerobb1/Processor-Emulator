using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    public enum LinuxImageKind
    {
        Unknown,
        Gzip,
        Elf,
        UImage,
        ArmZImage,
        Arm64Image,
        FlattenedDt,
        MipsRawKernel, // PX013-style decompressed vmlinux dump (no ELF header at 0)
        PaceHog
    }

    public enum RdkMipsKernelId
    {
        Unknown,
        Px013Linux338,
        Px022Linux451,
    }

    public sealed class LinuxImageInfo
    {
        public LinuxImageKind Kind;
        public RdkMipsKernelId MipsId;
        public byte[] Bytes = Array.Empty<byte>();
        public uint LoadPhys;
        public uint EntryVa;
        public uint EntryPhys;
        public bool LittleEndian = true;
        public string Arch = "";
        public string Note = "";
        public string Version = "";
        public uint EmbeddedDtbPhys;
        public uint EmbeddedDtbLength;
        public int GzipNestedOff = -1;
        public int ElfOff = -1;
        public int ZImageOff = -1;
        public uint Arm64TextOffset;
        public uint Arm64ImageSize;
    }

    // Identify and (when compressed) inflate real kernel blobs. Does not invent payloads.
    public static class LinuxImage
    {
        public const uint UImageMagic = 0x27051956;
        public const uint ZImageMagic = 0x016F2818;
        public const uint Arm64Magic = 0x644D5241; // "ARM\x64"
        public const uint FdtMagicBe = 0xD00DFEED;

        public static byte[] MaybeGunzip(byte[] data)
        {
            if (data == null || data.Length < 3) return data ?? Array.Empty<byte>();
            if (data[0] != 0x1F || data[1] != 0x8B) return data;
            using var ms = new MemoryStream(data);
            using var gz = new GZipStream(ms, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            gz.CopyTo(outMs);
            return outMs.ToArray();
        }

        public static byte[] LoadFile(string path)
        {
            byte[] raw = File.ReadAllBytes(path);
            if (path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ||
                (raw.Length >= 2 && raw[0] == 0x1F && raw[1] == 0x8B))
                return MaybeGunzip(raw);
            return raw;
        }

        public static LinuxImageInfo Identify(byte[] data)
        {
            var info = new LinuxImageInfo { Bytes = data ?? Array.Empty<byte>() };
            if (data == null || data.Length < 4) { info.Kind = LinuxImageKind.Unknown; info.Note = "empty"; return info; }

            if (data[0] == 0x1F && data[1] == 0x8B)
            {
                info.Kind = LinuxImageKind.Gzip;
                byte[] inner = MaybeGunzip(data);
                var innerInfo = Identify(inner);
                innerInfo.Note = string.IsNullOrEmpty(innerInfo.Note)
                    ? "gunzipped"
                    : "gunzipped; " + innerInfo.Note;
                return innerInfo;
            }

            if (data.Length >= 4 && data[0] == 0x7F && data[1] == (byte)'E' && data[2] == (byte)'L' && data[3] == (byte)'F')
                return ParseElf(data);

            uint be = ReadBe32(data, 0);
            uint le = ReadLe32(data, 0);
            if (be == UImageMagic || le == UImageMagic)
                return ParseUImage(data, be == UImageMagic);

            if (data.Length > 0x28 && ReadLe32(data, 0x24) == ZImageMagic)
            {
                info.Kind = LinuxImageKind.ArmZImage;
                info.Arch = "arm";
                info.LoadPhys = 0x8000;
                info.EntryPhys = 0x8000;
                info.EntryVa = 0x8000;
                info.ZImageOff = 0;
                info.Note = "ARM zImage (magic 0x016f2818 at +0x24)";
                info.Version = FindLinuxVersion(data);
                return info;
            }

            if (data.Length >= 0x40 && ReadLe32(data, 0x38) == Arm64Magic)
            {
                info.Kind = LinuxImageKind.Arm64Image;
                info.Arch = "arm64";
                info.Arm64TextOffset = (uint)ReadLe64(data, 8);
                info.Arm64ImageSize = (uint)ReadLe64(data, 16);
                info.LoadPhys = 0x80000;
                info.EntryPhys = info.LoadPhys + info.Arm64TextOffset;
                info.EntryVa = info.EntryPhys;
                info.Note = $"ARM64 Image text_offset=0x{info.Arm64TextOffset:X} image_size=0x{info.Arm64ImageSize:X}";
                info.Version = FindLinuxVersion(data);
                return info;
            }

            if (be == FdtMagicBe)
            {
                info.Kind = LinuxImageKind.FlattenedDt;
                info.Arch = "dtb";
                info.Note = "Flattened device tree";
                return info;
            }

            if (data.Length >= 0x30 &&
                Encoding.ASCII.GetString(data, 0, 4) == "Pace" &&
                Encoding.ASCII.GetString(data, 0x28, 4) == "Pimg")
            {
                info.Kind = LinuxImageKind.PaceHog;
                info.Arch = "mips";
                info.LittleEndian = true;
                info.LoadPhys = PaceHogSession.ImagePhys;
                info.EntryVa = 0x80000000u + PaceHogSession.ImagePhys + PaceHogSession.EntryOff;
                info.EntryPhys = PaceHogSession.ImagePhys + PaceHogSession.EntryOff;
                info.Note = "Pace/Pimg Hog stub (PX013AN / PX022AN class)";
                return info;
            }

            if (LooksLikePx013KernelDump(data, out string ver))
            {
                info.Kind = LinuxImageKind.MipsRawKernel;
                info.MipsId = RdkMipsKernelId.Px013Linux338;
                info.Arch = "mips";
                info.LittleEndian = true;
                info.LoadPhys = 0x00001000;
                info.EntryVa = 0x80001400; // CONFIG_BOOT_RAW trampoline: j kernel_entry
                info.EntryPhys = 0x00001400;
                info.Version = ver;
                info.Note = "PX013AN decompressed MIPS vmlinux dump at VA 0x80001000; trampoline 0x80001400 -> kernel_entry 0x806608C0";
                return info;
            }

            if (LooksLikePx022KernelDump(data, out string ver022, out uint dtbOff, out uint dtbLen))
            {
                info.Kind = LinuxImageKind.MipsRawKernel;
                info.MipsId = RdkMipsKernelId.Px022Linux451;
                info.Arch = "mips";
                info.LittleEndian = true;
                info.LoadPhys = 0;
                info.EntryVa = 0x80000010; // BMIPS head (0x80000000 is TLB refill); CFE also uses kernel_entry @0x8079D0B0
                info.EntryPhys = 0x10;
                info.Version = ver022;
                info.EmbeddedDtbPhys = dtbOff;
                info.EmbeddedDtbLength = dtbLen;
                info.Note = "PX022AN decompressed MIPS vmlinux at VA 0x80000000; embedded DTB; entry via head at 0x80000000 -> 0x8079d0b0";
                return info;
            }

            int zoff = FindZImage(data);
            if (zoff >= 0)
            {
                info.Kind = LinuxImageKind.ArmZImage;
                info.Arch = "arm";
                info.ZImageOff = zoff;
                info.LoadPhys = 0x8000;
                info.EntryPhys = 0x8000;
                info.EntryVa = 0x8000;
                info.Bytes = Slice(data, zoff);
                info.Note = $"ARM zImage at file+0x{zoff:X}";
                info.Version = FindLinuxVersion(info.Bytes);
                return info;
            }

            info.Kind = LinuxImageKind.Unknown;
            info.Note = "unrecognized kernel/container";
            info.Version = FindLinuxVersion(data);
            return info;
        }

        static bool LooksLikePx022KernelDump(byte[] data, out string version, out uint dtbPhys, out uint dtbLen)
        {
            version = FindLinuxVersion(data);
            dtbPhys = 0;
            dtbLen = 0;
            if (data.Length < 0x900000) return false;
            if (version.IndexOf("4.1.51", StringComparison.Ordinal) < 0) return false;
            uint w0 = ReadLe32(data, 0);
            if (((w0 >> 26) & 0x3F) != 2) return false;
            uint target = (w0 & 0x03FFFFFFu) << 2;
            if (target != 0x79D0B0) return false;
            // CONFIG_EMBEDDED_DTB: be32 0xd00dfeed inside the image
            int lim = Math.Min(data.Length - 4, 0xA00000);
            for (int i = 0; i <= lim; i += 4)
            {
                if (ReadBe32(data, i) != FdtMagicBe) continue;
                if (i + 8 > data.Length) continue;
                uint totalsize = ReadBe32(data, i + 4);
                if (totalsize < 256 || totalsize > 512 * 1024 || i + totalsize > data.Length) continue;
                dtbPhys = (uint)i;
                dtbLen = totalsize;
                return true;
            }
            return false;
        }

        static bool LooksLikePx013KernelDump(byte[] data, out string version)
        {
            version = FindLinuxVersion(data);
            if (data.Length < 0x700000) return false;
            // Dump starts at VA 0x80001000: first 0x400 bytes zero, then j kernel_entry.
            for (int i = 0; i < 0x400; i++) if (data[i] != 0) return false;
            uint w = ReadLe32(data, 0x400);
            if (((w >> 26) & 0x3F) != 2) return false; // j
            uint target = (w & 0x03FFFFFFu) << 2;
            if (target != 0x6608C0) return false;
            if (version.IndexOf("3.3.8", StringComparison.Ordinal) < 0 &&
                version.IndexOf("BMIPS", StringComparison.Ordinal) < 0)
            {
                // still accept if the trampoline matched; version string is extra evidence
            }
            return version.Length > 0 || data.Length == 8823392;
        }

        static LinuxImageInfo ParseElf(byte[] data)
        {
            var info = new LinuxImageInfo { Bytes = data, Kind = LinuxImageKind.Elf, ElfOff = 0 };
            int cls = data[4];
            int end = data[5]; // 1 LE, 2 BE
            info.LittleEndian = end != 2;
            ushort machine = info.LittleEndian ? ReadLe16(data, 18) : ReadBe16(data, 18);
            info.Arch = machine switch { 8 => "mips", 40 => "arm", 183 => "arm64", _ => "elf-" + machine };
            if (cls == 1)
            {
                uint entry = info.LittleEndian ? ReadLe32(data, 24) : ReadBe32(data, 24);
                info.EntryVa = entry;
                info.EntryPhys = entry & 0x1FFFFFFFu;
                info.LoadPhys = info.EntryPhys;
            }
            else if (cls == 2 && data.Length >= 40)
            {
                ulong entry = info.LittleEndian ? ReadLe64(data, 24) : ReadBe64(data, 24);
                info.EntryVa = (uint)entry;
                info.EntryPhys = (uint)entry;
                info.LoadPhys = info.EntryPhys;
            }
            info.Version = FindLinuxVersion(data);
            info.Note = $"ELF{cls * 32} {info.Arch} entry=0x{info.EntryVa:X8}";
            return info;
        }

        static LinuxImageInfo ParseUImage(byte[] data, bool big)
        {
            var info = new LinuxImageInfo { Bytes = data, Kind = LinuxImageKind.UImage };
            uint Load(int off) => big ? ReadBe32(data, off) : ReadLe32(data, off);
            info.LoadPhys = Load(16);
            info.EntryPhys = Load(20);
            info.EntryVa = info.EntryPhys;
            byte arch = data[29];
            info.Arch = arch switch { 2 => "arm", 5 => "mips", 22 => "arm64", _ => "uimage-" + arch };
            info.LittleEndian = !big;
            info.Version = FindLinuxVersion(data);
            info.Note = $"uImage load=0x{info.LoadPhys:X8} entry=0x{info.EntryPhys:X8}";
            return info;
        }

        static int FindZImage(byte[] data)
        {
            int lim = Math.Min(data.Length - 0x28, 16 * 1024 * 1024);
            for (int i = 0; i <= lim; i += 4)
                if (ReadLe32(data, i + 0x24) == ZImageMagic) return i;
            return -1;
        }

        public static string FindLinuxVersion(byte[] data)
        {
            byte[] needle = Encoding.ASCII.GetBytes("Linux version ");
            int i = IndexOf(data, needle, 0);
            if (i < 0) return "";
            int end = i;
            while (end < data.Length && end - i < 180 && data[end] != 0 && data[end] != (byte)'\n') end++;
            return Encoding.ASCII.GetString(data, i, end - i);
        }

        public static int IndexOf(byte[] hay, byte[] needle, int start)
        {
            int last = hay.Length - needle.Length;
            for (int i = start; i <= last; i++)
            {
                int j = 0;
                for (; j < needle.Length && hay[i + j] == needle[j]; j++) { }
                if (j == needle.Length) return i;
            }
            return -1;
        }

        public static byte[] Slice(byte[] data, int off)
        {
            if (off <= 0) return data;
            var n = new byte[data.Length - off];
            Buffer.BlockCopy(data, off, n, 0, n.Length);
            return n;
        }

        public static uint ReadLe32(byte[] d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));
        public static uint ReadBe32(byte[] d, int o) => (uint)((d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3]);
        public static ushort ReadLe16(byte[] d, int o) => (ushort)(d[o] | (d[o + 1] << 8));
        public static ushort ReadBe16(byte[] d, int o) => (ushort)((d[o] << 8) | d[o + 1]);
        public static ulong ReadLe64(byte[] d, int o) => ReadLe32(d, o) | ((ulong)ReadLe32(d, o + 4) << 32);
        public static ulong ReadBe64(byte[] d, int o)
        {
            return ((ulong)ReadBe32(d, o) << 32) | ReadBe32(d, o + 4);
        }
    }
}
