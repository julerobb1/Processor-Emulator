using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    public static class RdkPx013Rootfs
    {
        public const int DefaultFlashBytes = 384 * 1024 * 1024;
        // Mach-ioremap uses uncached bus addresses in the low 0x04xxxxxx window.
        public const uint NandPhysBase = 0x0041C800;

        /// <summary>
        /// Kernel cmdline for a single rootfs partition on brcmnand.0 (matches in-tree mtdparts strings).
        /// </summary>
        public const long RootfsPartitionOffset = 220L * 1024 * 1024;

        public static string DefaultMtdCmdline =>
            "mtdparts=spi0.0:512K@0M(cfe),3008K(vail0),64K(nvram),512K(cfg),12M(2ndboot);"
            + "brcmnand.0:10M@0M(kernel0),200M(app0),10M(kernel1),200M(rootfs),-(apprw) "
            + "root=/dev/mtdblock8 rootfstype=squashfs ro";

        public static string ComposeCmdline(string? extra)
        {
            string cmd = string.IsNullOrWhiteSpace(extra) ? DefaultMtdCmdline : extra.Trim();
            if (cmd.IndexOf("mtdparts=", StringComparison.Ordinal) < 0)
                cmd = DefaultMtdCmdline + " " + cmd;
            if (cmd.IndexOf("root=", StringComparison.Ordinal) < 0)
                cmd += " root=/dev/mtdblock0 rootfstype=squashfs ro";
            return cmd;
        }
    }
}