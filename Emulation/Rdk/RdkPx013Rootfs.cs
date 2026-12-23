using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Runtime cmdline and NAND layout constants for PX013 squashfs-on-mtdblock boot tests.
    /// </summary>
    public static class RdkPx013Rootfs
    {
        // Host-backed linear flash image (spi + brcmnand partitions); not committed to git.
        public const int DefaultFlashBytes = 384 * 1024 * 1024;

        // BCHP NAND register block; also reachable as MMIO offset 0x41C800 under 0x10000000.
        public const uint NandPhysBase = 0x0041C800;

        // Byte offset within the synthetic NAND where the Pace rootfs squashfs blob is placed.
        public const long RootfsPartitionOffset = 220L * 1024 * 1024;

        /// <summary>
        /// Pace-style mtdparts: SPI CFE chain plus brcmnand.0 layout; root is mtdblock8 (see below).
        /// </summary>
        public static string DefaultMtdCmdline =>
            "mtdparts=spi0.0:512K@0M(cfe),3008K(vail0),64K(nvram),512K(cfg),12M(2ndboot);"
            + "brcmnand.0:10M@0M(kernel0),200M(app0),10M(kernel1),200M(rootfs),-(apprw) "
            + "root=/dev/mtdblock8 rootfstype=squashfs ro";

        /// <summary>
        /// Ensures mtdparts and squashfs root= are present when tests pass a partial cmdline.
        /// </summary>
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