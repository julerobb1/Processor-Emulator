using System;
using System.Collections.Generic;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    public static class RdkInitrdCpioPatch
    {
        const string NewcMagic = "070701";
        const string SplashGuestPath = "var/splash.bgra";
        const string SplashBin = "bin/fbsplash";
        const string MemTestBin = "bin/fbmemtest";

        static string DevMemPrep =>
            "mkdir -p /dev\n" +
            "mount -t devtmpfs devtmpfs /dev 2>/dev/null || /bin/busybox.nosuid mdev -s 2>/dev/null\n" +
            "[ -e /dev/mem ] || /bin/busybox.nosuid mknod /dev/mem c 1 1\n" +
            "[ -e /dev/urandom ] || /bin/busybox.nosuid mknod /dev/urandom c 1 9\n";

        public static byte[] InjectFbSplash(byte[] cpio, byte[] bgra, out string note)
        {
            if (bgra == null || bgra.Length != RdkSplashBgra.BytesPerFrame)
                throw new ArgumentException("splash BGRA must be 1280x720x4 bytes");
            note = "";
            var entries = Parse(cpio);
            PatchInitForFb(entries, SplashBin, "PX013 framebuffer splash", "PX013_FB_OK", "PX013_FB_FAIL");
            EnsureDir(entries, "var");
            Upsert(entries, SplashGuestPath, 0x81A4, bgra);
            byte[] elf = RdkPx013FbLoader.ResolveGuestElf("/" + SplashGuestPath, RdkFramebuffer.DefaultPhys);
            Upsert(entries, SplashBin, 0x81ED, elf);
            note = "splash BGRA + MIPS fbsplash ELF";
            return Serialize(entries);
        }

        public static byte[] InjectFbMemTest(byte[] cpio, out string note)
        {
            note = "";
            var entries = Parse(cpio);
            PatchInitForFb(entries, MemTestBin, "PX013AN framebuffer guest fill", "PX013_FB_OK", "PX013_FB_FAIL");
            uint bytes = RdkFbUartScript.MemDdBlockSize * RdkFbUartScript.MemDdBlockCount;
            byte[] elf = RdkPx013FbLoader.ResolveMemtestElf(RdkFramebuffer.DefaultPhys, bytes);
            Upsert(entries, MemTestBin, 0x81ED, elf);
            note = "MIPS fbmemtest urandom ELF";
            return Serialize(entries);
        }

        public static byte[] AddFbTestElf(byte[] cpio, byte[] elf, out string note) =>
            InjectFbMemTest(cpio, out note);

        static void PatchInitForFb(List<Entry> entries, string binPath, string banner, string okTag, string failTag)
        {
            const string initName = "init";
            int initIdx = entries.FindIndex(e => e.Name == initName);
            if (initIdx < 0) throw new InvalidOperationException("init not in cpio");
            string initText = Encoding.ASCII.GetString(entries[initIdx].Body);
            const string needle = "exec /bin/sh";
            if (initText.IndexOf(needle, StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("init missing exec /bin/sh");
            if (initText.IndexOf(okTag, StringComparison.Ordinal) < 0)
            {
                string inject =
                    DevMemPrep +
                    "echo \"=== " + banner + " ===\"\n" +
                    "if /" + binPath + "; then echo " + okTag + "; else echo " + failTag + "; fi\n";
                initText = initText.Replace(needle, inject + needle);
                entries[initIdx].Body = Encoding.ASCII.GetBytes(initText);
                entries[initIdx].Mode = 0x81ED;
            }
        }

        static void EnsureDir(List<Entry> entries, string name)
        {
            if (entries.FindIndex(e => e.Name == name) >= 0)
                return;
            entries.Insert(entries.Count - 1, new Entry { Name = name, Mode = 0x41ED, Body = Array.Empty<byte>() });
        }

        static void Upsert(List<Entry> entries, string name, uint mode, byte[] body)
        {
            int idx = entries.FindIndex(e => e.Name == name);
            if (idx < 0)
            {
                entries.Insert(entries.Count - 1, new Entry { Name = name, Mode = mode, Body = body });
                return;
            }
            entries[idx].Mode = mode;
            entries[idx].Body = body;
        }

        sealed class Entry
        {
            public string Name = "";
            public uint Mode = 0x81A4;
            public byte[] Body = Array.Empty<byte>();
        }

        static List<Entry> Parse(byte[] data)
        {
            var list = new List<Entry>();
            int off = 0;
            while (off + 110 <= data.Length)
            {
                string magic = Encoding.ASCII.GetString(data, off, 6);
                if (magic != NewcMagic) break;
                uint filesize = ReadHex(data, off + 54, 8);
                uint namesize = ReadHex(data, off + 94, 8);
                if (namesize == 0 || namesize > 4096) break;
                int nameOff = off + 110;
                string name = ReadCString(data, nameOff, (int)namesize);
                int bodyOff = off + Pad4(110 + (int)namesize);
                if (bodyOff + filesize > data.Length) break;
                byte[] body = new byte[filesize];
                if (filesize > 0) Buffer.BlockCopy(data, bodyOff, body, 0, (int)filesize);
                uint mode = ReadHex(data, off + 14, 8);
                list.Add(new Entry { Name = name, Mode = mode, Body = body });
                off = bodyOff + Pad4((int)filesize);
                if (name == "TRAILER!!!") break;
            }
            return list;
        }

        static byte[] Serialize(List<Entry> entries)
        {
            var ms = new List<byte>();
            uint ino = 0x300;
            foreach (var e in entries)
            {
                var nameBytes = Encoding.ASCII.GetBytes(e.Name + "\0");
                var hdr = new byte[110];
                Encoding.ASCII.GetBytes(NewcMagic).CopyTo(hdr, 0);
                WriteHex(hdr, 6, ino++);
                WriteHex(hdr, 14, e.Mode);
                WriteHex(hdr, 54, (uint)e.Body.Length);
                WriteHex(hdr, 94, (uint)nameBytes.Length);
                ms.AddRange(hdr);
                ms.AddRange(nameBytes);
                int hdrName = 110 + nameBytes.Length;
                int npad = Pad4(hdrName) - hdrName;
                for (int i = 0; i < npad; i++) ms.Add(0);
                ms.AddRange(e.Body);
                int bpad = Pad4(e.Body.Length) - e.Body.Length;
                for (int i = 0; i < bpad; i++) ms.Add(0);
            }
            return ms.ToArray();
        }

        static int Pad4(int n) => (n + 3) & ~3;

        static uint ReadHex(byte[] b, int off, int len)
        {
            string s = Encoding.ASCII.GetString(b, off, len);
            return Convert.ToUInt32(s, 16);
        }

        static void WriteHex(byte[] b, int off, uint v)
        {
            string s = v.ToString("X8");
            Encoding.ASCII.GetBytes(s).CopyTo(b, off);
        }

        static string ReadCString(byte[] b, int off, int namesize)
        {
            int end = off;
            int lim = off + namesize;
            while (end < lim && b[end] != 0) end++;
            return Encoding.ASCII.GetString(b, off, end - off);
        }
    }
}