using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Runtime cmdline and NAND layout constants for PX013 squashfs-on-mtdblock boot tests.
    /// </summary>
    public static class RdkPx013Rootfs
    {
        // Host-backed linear flash image (spi + brcmnand partitions); not committed to git.
        // Linear backing must cover cmdlinepart through rootfs@220MiB (≈420MiB used).
        public const int DefaultFlashBytes = 512 * 1024 * 1024;

        // BCHP NAND register block; also reachable as MMIO offset 0x41C800 under 0x10000000.
        public const uint NandPhysBase = 0x0041C800;

        // brcmnand cmdlinepart rootfs @ 220MiB = kernel0(10M)+app0(200M)+kernel1(10M); mtdblock3 offset 0 → here.
        public const long RootfsPartitionOffset = 220L * 1024 * 1024;

        /// <summary>
        /// Pace mtdparts string (spi0 + brcmnand). Root squashfs is brcmnand partition "rootfs";
        /// without spi0 MTD probed yet that is mtdblock3 (spi staging for mtdblock8 is follow-up).
        /// </summary>
        public static string DefaultMtdCmdline =>
            "mtdparts=spi0.0:512K@0M(cfe),3008K(vail0),64K(nvram),512K(cfg),12M(2ndboot);"
            + "brcmnand.0:10M@0M(kernel0),200M(app0),10M(kernel1),200M(rootfs),-(apprw) "
            + "root=/dev/mtdblock3 rootfstype=squashfs ro";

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