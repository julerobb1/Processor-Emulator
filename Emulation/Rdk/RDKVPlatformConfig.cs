namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class RDKVPlatformConfig
    {
        public string PlatformName = "";
        public string DeviceModel = "";
        public string ProcessorType = "";
        public string Soc = "";
        public long MemorySize;
        public string Notes = "";

        public static RDKVPlatformConfig PaceXi3() => new()
        {
            PlatformName = "Comcast RDK-V",
            DeviceModel = "PX013AN Pace Xi3",
            ProcessorType = "MIPS BMIPS5000",
            Soc = "Broadcom BCM7435",
            MemorySize = 256L * 1024 * 1024,
            Notes = "Hog stub + Linux 3.3.8-2.2; extracted kernel dump at VA 0x80001000"
        };

        public static RDKVPlatformConfig ArrisXg1v4() => new()
        {
            PlatformName = "Comcast RDK-V",
            DeviceModel = "AX014AN Arris XG1v4",
            ProcessorType = "ARM Cortex-A15",
            Soc = "Broadcom BCM7439B0 / BCM7449 class",
            MemorySize = 512L * 1024 * 1024,
            Notes = "zImage + HOST-ASSISTED DTB (BOLT DTB not in KERN)"
        };

        public static RDKVPlatformConfig PacePx022() => new()
        {
            PlatformName = "Comcast RDK-V",
            DeviceModel = "PX022AN",
            ProcessorType = "MIPS (Hog)",
            Soc = "Broadcom BCM7xxx",
            MemorySize = 256L * 1024 * 1024,
            Notes = "initrd_k / Hog assembler CDL wrapper"
        };

        public static RDKVPlatformConfig DirectvC61() => new()
        {
            PlatformName = "DirecTV",
            DeviceModel = "C61",
            ProcessorType = "ARM Cortex-A15",
            Soc = "Broadcom BCM7252 class",
            MemorySize = 512L * 1024 * 1024,
            Notes = "ARM STB: HOST-ASSISTED DTB (GIC-400 + arch timer + UART); Thumb-2 still incomplete"
        };

        public static RDKVPlatformConfig DirectvHr54() => new()
        {
            PlatformName = "DirecTV",
            DeviceModel = "HR54",
            ProcessorType = "ARM Cortex-A15",
            Soc = "Broadcom BCM7xxx ARM STB",
            MemorySize = 512L * 1024 * 1024,
            Notes = "ARM STB: same GIC/timer/UART path as C61; real image still needs Thumb-2 + eMMC"
        };
    }
}
