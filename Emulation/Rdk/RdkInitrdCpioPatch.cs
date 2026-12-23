using System;
using System.Collections.Generic;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    public static class RdkInitrdCpioPatch
    {
        const string NewcMagic = "070701";

        public static byte[] InjectFbMemTest(byte[] cpio, out string note)
        {
            note = "";
            var entries = Parse(cpio);
            const string initName = "init";
            int initIdx = entries.FindIndex(e => e.Name == initName);
            if (initIdx < 0) throw new InvalidOperationException("init not in cpio");
            string initText = Encoding.ASCII.GetString(entries[initIdx].Body);
            const string needle = "exec /bin/sh";
            if (initText.IndexOf(needle, StringComparison.Ordinal) < 0)
                throw new InvalidOperationException("init missing exec /bin/sh");
            const string scriptName = "bin/fbmemtest";
            if (initText.IndexOf("PX013_FB_OK", StringComparison.Ordinal) < 0)
            {
                string inject =
                    "mount -t devtmpfs devtmpfs /dev 2>/dev/null\n" +
                    "echo \"=== PX013AN framebuffer guest fill ===\"\n" +
                    "/bin/fbmemtest && echo PX013_FB_OK || echo PX013_FB_FAIL\n";
                initText = initText.Replace(needle, inject + needle);
                entries[initIdx].Body = Encoding.ASCII.GetBytes(initText);
                entries[initIdx].Mode = 0x81ED;
                note = "patched init -> /bin/fbmemtest";
            }
            if (entries.FindIndex(e => e.Name == scriptName) < 0)
            {
                string sh =
                    "#!/bin/sh\n" +
                    "BB=/bin/busybox.nosuid\n" +
                    "exec $BB dd if=/dev/urandom of=/dev/mem bs=" + RdkFbUartScript.MemDdBlockSize +
                    " count=" + RdkFbUartScript.MemDdBlockCount + " seek=" + RdkFbUartScript.MemDdSeekBlocks +
                    " && echo PX013_FB_DONE\n";
                entries.Insert(entries.Count - 1, new Entry
                {
                    Name = scriptName,
                    Mode = 0x81ED,
                    Body = Encoding.ASCII.GetBytes(sh)
                });
                note += " added bin/fbmemtest";
            }
            return Serialize(entries);
        }

        // Kept for unit tests that verify cpio rewrite; production path uses InjectFbMemTest.
        public static byte[] AddFbTestElf(byte[] cpio, byte[] elf, out string note) =>
            InjectFbMemTest(cpio, out note);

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