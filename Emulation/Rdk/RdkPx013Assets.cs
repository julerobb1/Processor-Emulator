using System;
using System.Collections.Generic;
using System.IO;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Runtime resolution for PX013 test blobs (env, app base, testdata, temp only — never committed).
    /// </summary>
    public static class RdkPx013Assets
    {
        public static IEnumerable<string> CandidatePaths(string? envPath, params string[] localNames)
        {
            if (!string.IsNullOrWhiteSpace(envPath))
                yield return envPath.Trim();
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string tmp = Path.GetTempPath();
            foreach (string name in localNames)
            {
                yield return Path.Combine(root, name);
                yield return Path.Combine(root, "testdata", name);
                yield return Path.Combine("testdata", name);
                yield return Path.Combine(tmp, name);
                yield return Path.Combine(tmp, "px013", name);
            }
        }

        public static string? FindFirstExisting(string envName, params string[] localNames)
        {
            string? env = Environment.GetEnvironmentVariable(envName);
            foreach (string p in CandidatePaths(env, localNames))
            {
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
                    return p;
            }
            return null;
        }

        public static string FindPx013Kernel() =>
            FindFirstExisting("RDK_PX013_KERNEL",
                "px013-kernel.bin.gz", "px013-kernel.bin") ?? "";

        public static string FindPx013Initrd() =>
            FindFirstExisting("RDK_PX013_INITRD",
                "px013-initrd.cpio.gz", "px013-initrd.cpio") ?? "";

        public static string FindPx013Rootfs() =>
            FindFirstExisting("RDK_PX013_ROOTFS",
                "px013-rootfs.squashfs") ?? "";
    }
}