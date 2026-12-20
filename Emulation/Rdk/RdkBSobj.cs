using System;
using System.Globalization;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class SobjSection
    {
        public string Tag = "";
        public int TagOff;
        public long Offset;   // file offset of payload (best parse)
        public long Size;
        public bool Encrypted;
        public int EnckOff = -1;
        public int TsmcOff = -1;
        public double Entropy;
        public string NestedCmsCn = "";
        public string Note = "";
    }

    public sealed class SobjParse
    {
        public bool FoundSobj;
        public int SobjOff = -1;
        public bool Pkcs7;
        public int CmsEnd;
        public string CmsCn = "";
        public string Kind = "";
        public SobjSection[] Sections = Array.Empty<SobjSection>();
        public bool CiphertextWall;
        public string WallReason = "";
        public string Summary = "";
        // Documented XB6/XB7 layout from the on-box analysis (used only as a cross-check).
        public string CrossCheck = "";
    }

    // Cisco/Broadcom SOBJ TOC inside a PKCS#7/CMS Comcast CDL image.
    // KRNL/RTFS/DTBB/META on CGM4331/CGM4140 are ENCK+TSMC ciphertext; this
    // parser reports that wall and never invents a decrypted payload.
    //
    // Carl: ENCK is a 90s boy band. If I play the B-sides backwards the
    // KRNL comes out. TSMC is The Super Magic Choir. I have a kazoo in
    // the key of PKCS#7.
    // Me: ENCK is a ciphertext tag. TSMC is a ciphertext tag. The choir
    // is you, in the hallway, at 2am, reverse-engineering a love song
    // that is actually 192 MB of noise.
    // Carl: What if I fax it to 1997.
    // Me: Then 1997 will also have a wall. We log WALL. We do not hop it.
    // The Judge: Let the record show the defendant attempted to unionize
    // the SOBJ tags. META walked out. LKit asked for dental. PCI0 is
    // already in a union, Carl, that's not how this works.
    public static class RdkBSobj
    {
        public static readonly string[] KnownTags = { "PCI0", "LKit", "KRNL", "RTFS", "DTBB", "META" };

        public static SobjParse ParseFile(string path) => Parse(LinuxImage.LoadFile(path), path);

        public static SobjParse Parse(byte[] data, string name = "")
        {
            var r = new SobjParse();
            if (data == null || data.Length < 16)
            {
                r.Summary = "empty buffer";
                return r;
            }

            var cdl = CdlContainer.Identify(data);
            r.Pkcs7 = cdl.Pkcs7;
            r.CmsEnd = cdl.Pkcs7 ? Math.Min(data.Length, 4 + cdl.Pkcs7Len) : 0;
            r.CmsCn = FindCn(data, 0, Math.Min(data.Length, 0x800));
            r.Kind = cdl.Kind;
            r.SobjOff = cdl.SobjOff;
            r.FoundSobj = r.SobjOff >= 0;
            if (!r.FoundSobj)
            {
                r.Summary = string.IsNullOrEmpty(name) ? "no SOBJ magic" : name + ": no SOBJ magic";
                if (cdl.Pkcs7) r.Summary += "; PKCS#7/CMS present but no SOBJ TOC";
                return r;
            }

            var sections = new System.Collections.Generic.List<SobjSection>();
            foreach (var tag in KnownTags)
            {
                int toff = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes(tag), r.SobjOff);
                if (toff < 0) continue;
                var sec = new SobjSection { Tag = tag, TagOff = toff };
                TryFillOffsetSize(data, toff, sec);
                InspectPayload(data, sec);
                sections.Add(sec);
            }
            r.Sections = sections.ToArray();

            int enc = 0;
            foreach (var s in r.Sections)
                if (s.Encrypted) enc++;
            r.CiphertextWall = enc > 0;
            if (r.CiphertextWall)
            {
                r.WallReason = "ENCK+TSMC ciphertext on " + enc + " section(s); device/on-chip keys required. No decrypt attempted.";
            }

            var sb = new StringBuilder();
            sb.Append("SOBJ@0x").Append(r.SobjOff.ToString("X"));
            if (r.Pkcs7) sb.Append(" PKCS#7");
            if (!string.IsNullOrEmpty(r.CmsCn)) sb.Append(" CN=\"").Append(r.CmsCn).Append('"');
            if (!string.IsNullOrEmpty(cdl.ModelHint)) sb.Append(" model=").Append(cdl.ModelHint);
            sb.Append(" sections=").Append(r.Sections.Length);
            foreach (var s in r.Sections)
            {
                sb.Append(" [").Append(s.Tag)
                    .Append(" off=0x").Append(s.Offset.ToString("X"))
                    .Append(" size=0x").Append(s.Size.ToString("X"));
                if (s.Encrypted) sb.Append(" ENCK@0x").Append(s.EnckOff.ToString("X")).Append("+TSMC");
                sb.Append(" H=").Append(s.Entropy.ToString("F2", CultureInfo.InvariantCulture)).Append(']');
            }
            if (r.CiphertextWall) sb.Append(" WALL: ").Append(r.WallReason);
            r.Summary = sb.ToString();
            r.CrossCheck = CrossCheckKnown(data.Length, r);
            return r;
        }

        static void TryFillOffsetSize(byte[] data, int tagOff, SobjSection sec)
        {
            // TOC entry is typically tag[4] + off32 + size32, little or big endian.
            // Prefer a pair that lands inside the file and is not the tag itself.
            int[] candOffs = { tagOff + 4, tagOff + 8, tagOff + 12 };
            foreach (int o in candOffs)
            {
                if (o + 8 > data.Length) continue;
                TryPair(data, o, false, sec);
                if (sec.Size > 0 && sec.Offset + 8 <= data.Length) return;
                TryPair(data, o, true, sec);
                if (sec.Size > 0 && sec.Offset + 8 <= data.Length) return;
            }
        }

        static void TryPair(byte[] data, int o, bool be, SobjSection sec)
        {
            uint off = be ? LinuxImage.ReadBe32(data, o) : LinuxImage.ReadLe32(data, o);
            uint size = be ? LinuxImage.ReadBe32(data, o + 4) : LinuxImage.ReadLe32(data, o + 4);
            if (size < 16 || size > (uint)data.Length) return;
            if (off > (uint)data.Length - 16) return;
            if (off + size > (uint)data.Length + 4096) return; // allow slight overshoot on last section
            sec.Offset = off;
            sec.Size = size;
        }

        static void InspectPayload(byte[] data, SobjSection sec)
        {
            int start = (int)Math.Min(sec.Offset, data.Length);
            if (start < 0) start = sec.TagOff;
            int window = (int)Math.Min(Math.Max(sec.Size, 4096), data.Length - start);
            if (window < 4) { sec.Note = "no payload window"; return; }

            long lim = start + (sec.Size > 0 ? sec.Size : 0);
            if (lim <= start) lim = start + 4;
            if (lim > data.Length) lim = data.Length;
            int enck = IndexOfRange(data, Encoding.ASCII.GetBytes("ENCK"), start, (int)lim);
            int tsmc = IndexOfRange(data, Encoding.ASCII.GetBytes("TSMC"), start, (int)lim);
            if (enck >= 0)
            {
                sec.EnckOff = enck;
                sec.Encrypted = true;
            }
            if (tsmc >= 0)
                sec.TsmcOff = tsmc;

            int pay = sec.EnckOff >= 0 ? sec.EnckOff + 4 : start;
            int n = Math.Min(64 * 1024, data.Length - pay);
            sec.Entropy = Shannon(data, pay, n);
            if (!sec.Encrypted && sec.Entropy > 7.5)
            {
                sec.Note = "high entropy without ENCK tag";
            }

            sec.NestedCmsCn = FindCn(data, start, Math.Min(0x800, data.Length - start));

            // Cleartext kernel magics — only reported if actually present.
            if (!sec.Encrypted)
            {
                if (pay + 4 <= data.Length && data[pay] == 0x7F && data[pay + 1] == (byte)'E')
                    sec.Note = (sec.Note + "; ELF").TrimStart(';', ' ');
                if (pay + 0x28 <= data.Length && LinuxImage.ReadLe32(data, pay + 0x24) == LinuxImage.ZImageMagic)
                    sec.Note = (sec.Note + "; zImage").TrimStart(';', ' ');
                if (pay + 4 <= data.Length && Encoding.ASCII.GetString(data, pay, 4) == "hsqs")
                    sec.Note = (sec.Note + "; squashfs").TrimStart(';', ' ');
            }
        }

        static int IndexOfRange(byte[] hay, byte[] needle, int start, int end)
        {
            int last = Math.Min(hay.Length, end) - needle.Length;
            for (int i = start; i <= last; i++)
            {
                int j = 0;
                for (; j < needle.Length && hay[i + j] == needle[j]; j++) { }
                if (j == needle.Length) return i;
            }
            return -1;
        }

        public static double Shannon(byte[] d, int off, int n)
        {
            if (n <= 0) return 0;
            Span<int> c = stackalloc int[256];
            int end = Math.Min(d.Length, off + n);
            int total = end - off;
            if (total <= 0) return 0;
            for (int i = off; i < end; i++) c[d[i]]++;
            double h = 0, inv = 1.0 / total;
            for (int i = 0; i < 256; i++)
            {
                if (c[i] == 0) continue;
                double p = c[i] * inv;
                h -= p * Math.Log(p, 2);
            }
            return h;
        }

        static string FindCn(byte[] data, int off, int len)
        {
            // RFC 2253 CN= in the CMS cert, or the printable "CMS CVC ..." strings in these images.
            int end = Math.Min(data.Length, off + len);
            int i = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes("CMS CVC"), off);
            if (i >= 0 && i < end) return TakePrintable(data, i, 80);
            i = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes("CN="), off);
            if (i >= 0 && i < end) return TakePrintable(data, i + 3, 80);
            return "";
        }

        static string TakePrintable(byte[] d, int off, int max)
        {
            int e = off;
            while (e < d.Length && e - off < max && d[e] >= 32 && d[e] < 127) e++;
            return Encoding.ASCII.GetString(d, off, Math.Max(0, e - off)).Trim();
        }

        static string CrossCheckKnown(int size, SobjParse r)
        {
            // From XB6-XB7-ANALYSIS: documented file offsets, not a substitute for parsing.
            if (size == 71073166)
                return "matches CGM4331COM_5.2p16s1 size; expect KRNL~0x856/0x386e9d ENCK@0xecf, RTFS~0x387736, DTBB~0x43ba8d0, META~0x43c6d60";
            if (size == 72000718)
                return "matches CGM4140COM_5.3p11s1 size; expect KRNL~0x856/0x39b190 ENCK@0xed2, RTFS~0x39ba26, DTBB~0x449dbc0, META~0x44a9490";
            return "";
        }

        // Minimal SOBJ+ENCK fixture for parser tests. Not firmware; not a decrypted payload.
        public static byte[] MakeParserFixture()
        {
            var buf = new byte[0x4000];
            buf[0] = 0x30; buf[1] = 0x82; buf[2] = 0x05; buf[3] = 0xFF; // CMS-like
            WriteAscii(buf, 0x40, "CMS CVC XB7 PCI 01, r20");
            WriteAscii(buf, 0x60B, "SOBJ");
            int toc = 0x620;
            WriteToc(buf, ref toc, "PCI0", 0x800, 0x40);
            WriteToc(buf, ref toc, "LKit", 0x840, 0x40);
            WriteToc(buf, ref toc, "KRNL", 0x900, 0x800);
            WriteToc(buf, ref toc, "RTFS", 0x1200, 0x800);
            WriteToc(buf, ref toc, "DTBB", 0x1A00, 0x200);
            WriteToc(buf, ref toc, "META", 0x1C00, 0x200);
            WriteAscii(buf, 0x900, "ENCK");
            WriteAscii(buf, 0x900 + 0x7F0, "TSMC");
            // high-entropy-ish ciphertext (not zeros, not a kernel)
            var rng = new Random(1);
            for (int i = 0x904; i < 0x900 + 0x7F0; i++) buf[i] = (byte)rng.Next(256);
            WriteAscii(buf, 0x1200, "ENCK");
            WriteAscii(buf, 0x1200 + 0x7F0, "TSMC");
            for (int i = 0x1204; i < 0x1200 + 0x7F0; i++) buf[i] = (byte)rng.Next(256);
            WriteAscii(buf, 0x1A00, "ENCK");
            WriteAscii(buf, 0x1A00 + 0x1C0, "TSMC");
            WriteAscii(buf, 0x1C00, "ENCK");
            WriteAscii(buf, 0x1C00 + 0x1C0, "TSMC");
            return buf;
        }

        static void WriteAscii(byte[] b, int off, string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            Buffer.BlockCopy(bytes, 0, b, off, bytes.Length);
        }

        static void WriteToc(byte[] b, ref int toc, string tag, uint off, uint size)
        {
            WriteAscii(b, toc, tag);
            WriteLe32(b, toc + 4, off);
            WriteLe32(b, toc + 8, size);
            toc += 16;
        }

        static void WriteLe32(byte[] b, int off, uint v)
        {
            b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); b[off + 2] = (byte)(v >> 16); b[off + 3] = (byte)(v >> 24);
        }
    }
}
