using System;
using System.Collections.Generic;
using System.IO;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Runtime-only MIPS32 guest helper that copies BGRA into /dev/mem (not committed to git).
    /// </summary>
    public static class RdkPx013FbLoader
    {
        public static byte[] ResolveGuestElf(string guestSplashPath, uint phys) =>
            LoadElfOrFallback("fbsplash.mips", "RDK_PX013_FBLOADER",
                () => RdkMipsFbMemElf.BuildFileToPhys(guestSplashPath, phys));

        public static byte[] ResolveMemtestElf(uint phys, uint byteCount) =>
            LoadElfOrFallback("fbmemtest.mips", "RDK_PX013_MEMTEST_LOADER",
                () => RdkMipsFbMemElf.BuildUrandomToPhys(phys, byteCount));

        static byte[] LoadElfOrFallback(string localName, string envName, Func<byte[]> fallback)
        {
            string? env = Environment.GetEnvironmentVariable(envName);
            var cand = new List<string>();
            if (!string.IsNullOrWhiteSpace(env)) cand.Add(env.Trim());
            string root = AppDomain.CurrentDomain.BaseDirectory;
            cand.Add(Path.Combine(root, localName));
            cand.Add(Path.Combine(root, "testdata", localName));
            cand.Add(Path.Combine(Path.GetTempPath(), localName));
            foreach (var p in cand)
            {
                if (string.IsNullOrWhiteSpace(p) || !File.Exists(p))
                    continue;
                byte[] bin = File.ReadAllBytes(p);
                if (bin.Length > 4 && bin[0] == 0x7f && bin[1] == (byte)'E' && bin[2] == (byte)'L' && bin[3] == (byte)'F')
                    return bin;
            }
            return fallback();
        }
    }
}