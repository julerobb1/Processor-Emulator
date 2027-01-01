using System;
using System.IO;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Optional MMIO trace for gated PX013 rootfs IRQ/NAND bring-up (env RDK_PX013_MMIO_TRACE=1).
    /// Arms when the first BCHP_NAND CMD_START is observed; logs BCHP/L1 accesses until cap.
    /// </summary>
    public static class RdkPx013MmioTrace
    {
        public static bool Enabled =>
            string.Equals(Environment.GetEnvironmentVariable("RDK_PX013_MMIO_TRACE"), "1", StringComparison.Ordinal);

        static bool _armed;
        static int _lines;
        const int Cap = 120;
        static readonly StringBuilder _buf = new();

        public static void ArmOnFirstNandCmd()
        {
            if (!Enabled || _armed) return;
            _armed = true;
            _lines = 0;
            _buf.Clear();
            Line("--- arm on first BCHP_NAND_CMD_START ---");
        }

        public static void Log(bool write, uint phys, uint value)
        {
            if (!Enabled || !_armed || _lines >= Cap) return;
            if (!InRange(phys)) return;
            Line((write ? "W" : "R") + " phys=0x" + phys.ToString("X8") + " val=0x" + value.ToString("X8"));
        }

        static bool InRange(uint phys) =>
            (phys >= 0x0041A000u && phys < 0x0041D200u)
            || (phys >= 0x1041A000u && phys < 0x1041D200u)
            || (phys >= 0x00415000u && phys < 0x00415200u)
            || (phys >= 0x10415000u && phys < 0x10415200u);

        static void Line(string s)
        {
            _lines++;
            _buf.AppendLine(s);
        }

        public static void FlushToTempFile()
        {
            if (!Enabled || _buf.Length == 0) return;
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "px013-mmio-trace.txt"), _buf.ToString()); }
            catch { /* diagnostic only */ }
        }
    }
}