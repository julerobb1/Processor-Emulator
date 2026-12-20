using System;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class CdlIdentify
    {
        public string Kind = "unknown";
        public string Note = "";
        public bool Pkcs7;
        public int Pkcs7Len;
        public int SobjOff = -1;
        public int Pack1Off = -1;
        public int HogOff = -1;
        public uint HogEntry;
        public string HogBanner = "";
        public bool InitrdK;
        public string ModelHint = "";
    }

    // Comcast CDL outer wrappers: PKCS#7/CMS, Arris PACK1, Pace Hog / initrd_k.
    //
    // Carl thought "The Hog Assembler greets you" was a competitive BBQ
    // team from Murfreesboro. He brought a dry rub and a folding chair.
    // Me: That is a Pace stub. The entry point is a hex number, not a
    // brisket. Put the chair away.
    // Carl: But they said greet you.
    // Me: It's a banner, Carl. The hog is an assembler. The hog does
    // not take mustard.
    public static class CdlContainer
    {
        public static CdlIdentify Identify(byte[] data)
        {
            var r = new CdlIdentify();
            if (data == null || data.Length < 8) { r.Note = "empty"; return r; }

            if (data[0] == 0x30 && (data[1] == 0x82 || data[1] == 0x83 || data[1] == 0x84))
            {
                r.Pkcs7 = true;
                r.Pkcs7Len = Asn1Length(data, 0, out int hdr);
                r.Note = $"PKCS#7/CMS outer declared_len={r.Pkcs7Len} hdr={hdr}";
            }

            r.SobjOff = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes("SOBJ"), 0);
            r.Pack1Off = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes("PACK1"), 0);

            int hog = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes("The Hog Assembler greets you"), 0);
            if (hog >= 0)
            {
                r.HogOff = hog;
                r.HogBanner = TakeCString(data, hog, 80);
                int ep = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes("Entry point to jump to: 0x"), 0);
                if (ep >= 0)
                {
                    int hex = ep + "Entry point to jump to: 0x".Length;
                    r.HogEntry = ParseHex(data, hex);
                }
            }

            if (data.Length >= 0x24)
            {
                string mag = Encoding.ASCII.GetString(data, 0, Math.Min(8, data.Length));
                if (mag.StartsWith("Pace", StringComparison.Ordinal) &&
                    Encoding.ASCII.GetString(data, 0x28, 4) == "Pimg")
                {
                    r.Kind = "pace-hog";
                    r.HogEntry = r.HogEntry != 0 ? r.HogEntry : (0x80000000u + PaceHogSession.ImagePhys + PaceHogSession.EntryOff);
                    r.Note = (r.Note + "; Pace/Pimg Hog stub at file+0x44").TrimStart(';', ' ');
                }
            }

            int initrd = LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes("initrd_k"), 0);
            if (initrd >= 0 && initrd < 0x40)
            {
                r.InitrdK = true;
                if (r.Kind == "unknown") r.Kind = "px022-initrd_k";
                r.Note = (r.Note + "; initrd_k Hog wrapper (PX022AN class)").TrimStart(';', ' ');
            }

            r.ModelHint = GuessModel(data);

            if (r.Kind == "unknown")
            {
                if (r.SobjOff >= 0) r.Kind = "sobj-cms";
                else if (r.Pack1Off >= 0) r.Kind = "arris-pack1";
                else if (r.Pkcs7) r.Kind = "pkcs7";
                else if (r.HogOff >= 0) r.Kind = "hog";
            }
            return r;
        }

        static string GuessModel(byte[] data)
        {
            foreach (var id in new[] { "CGM4331COM", "CGM4140COM", "PX013AN", "PX022AN", "AX014AN", "CS011AN", "CXD01ANI", "SX022AN" })
            {
                if (LinuxImage.IndexOf(data, Encoding.ASCII.GetBytes(id), 0) >= 0) return id;
            }
            return "";
        }

        public static int Asn1Length(byte[] d, int seqOff, out int headerLen)
        {
            headerLen = 2;
            if (seqOff + 2 > d.Length || d[seqOff] != 0x30) return 0;
            int b = d[seqOff + 1];
            if (b < 0x80) { headerLen = 2; return b; }
            int n = b & 0x7F;
            headerLen = 2 + n;
            if (n == 0 || seqOff + headerLen > d.Length) return 0;
            int len = 0;
            for (int i = 0; i < n; i++) len = (len << 8) | d[seqOff + 2 + i];
            return len;
        }

        static uint ParseHex(byte[] d, int off)
        {
            uint v = 0; int n = 0;
            while (off < d.Length && n < 8)
            {
                char c = (char)d[off];
                int x;
                if (c >= '0' && c <= '9') x = c - '0';
                else if (c >= 'a' && c <= 'f') x = c - 'a' + 10;
                else if (c >= 'A' && c <= 'F') x = c - 'A' + 10;
                else break;
                v = (v << 4) | (uint)x;
                off++; n++;
            }
            return v;
        }

        static string TakeCString(byte[] d, int off, int max)
        {
            int e = off;
            while (e < d.Length && e - off < max && d[e] != 0 && d[e] >= 32) e++;
            return Encoding.ASCII.GetString(d, off, Math.Max(0, e - off));
        }
    }
}
