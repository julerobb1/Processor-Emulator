using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// PX013AN cmdline tweaks for framebuffer guest fills via /dev/mem at bmem base 0x04000000.
    /// </summary>
    public static class RdkPx013Cmdline
    {
        // Linux 3.3 BMIPS: default 192 MB RESERVED @ 64 MB blocks /dev/mem; zero-size override removes it.
        public const string BmemRelease64M = "bmem.0=0M@64M";

        public static string ForFramebufferGuest(string? cmdline)
        {
            string cmd = string.IsNullOrWhiteSpace(cmdline) ? RdkVHandoff.DefaultCmdline : cmdline.Trim();
            if (cmd.IndexOf("bmem", StringComparison.OrdinalIgnoreCase) >= 0)
                return cmd;
            return cmd + " " + BmemRelease64M;
        }
    }
}