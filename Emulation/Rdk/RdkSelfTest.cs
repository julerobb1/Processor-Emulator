using System;
using System.IO;
using System.Text;
using ProcessorEmulator.Arm;

namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class TeeTextWriter : TextWriter
    {
        readonly TextWriter _a, _b;
        public TeeTextWriter(TextWriter a, TextWriter b) { _a = a; _b = b; }
        public override Encoding Encoding => _a.Encoding;
        public override void Write(char value) { _a.Write(value); _b.Write(value); }
        public override void Write(string? value) { _a.Write(value); _b.Write(value); }
        public override void WriteLine(string? value) { _a.WriteLine(value); _b.WriteLine(value); }
    }

    // Bounded RDK checks. Carl registered this process as an emotional
    // support binary. The FAA has questions. If it hangs on CPU1, Carl
    // put Steve back on the command line. Steve is still a myth.
    public static class RdkSelfTest
    {
        public static int Run(TextWriter w)
        {
            int fail = 0;
            fail += Expect(w, "sobj-fixture", TestSobjFixture);
            fail += Expect(w, "sobj-real-if-present", TestSobjRealIfPresent);
            fail += Expect(w, "cdl-hog-identify", TestCdlHogIdentify);
            fail += Expect(w, "arm-a32-uart", TestArmA32Uart);
            fail += Expect(w, "rdkb-cleartext-boot", TestRdkBCleartextBoot);
            fail += Expect(w, "px013-handoff", TestPx013Handoff);
            fail += Expect(w, "px013-kernel", TestPx013Kernel);
            w.WriteLine(fail == 0 ? "RDK selftest PASS" : "RDK selftest FAIL count=" + fail);
            return fail == 0 ? 0 : 1;
        }

        static int Expect(TextWriter w, string name, Func<TextWriter, string> fn)
        {
            try
            {
                string msg = fn(w);
                w.WriteLine("PASS " + name + " " + msg);
                return 0;
            }
            catch (Exception ex)
            {
                w.WriteLine("FAIL " + name + " " + ex.GetType().Name + ": " + ex.Message);
                return 1;
            }
        }

        static string TestSobjFixture(TextWriter w)
        {
            var p = RdkBSobj.Parse(RdkBSobj.MakeParserFixture(), "fixture");
            if (!p.FoundSobj) throw new Exception("SOBJ not found");
            if (!p.CiphertextWall) throw new Exception("expected ENCK wall on fixture");
            bool krnl = false;
            foreach (var s in p.Sections)
                if (s.Tag == "KRNL" && s.Encrypted && s.EnckOff >= 0 && s.TsmcOff >= 0) krnl = true;
            if (!krnl) throw new Exception("KRNL ENCK+TSMC not parsed: " + p.Summary);
            if (p.Summary.IndexOf("WALL", StringComparison.Ordinal) < 0)
                throw new Exception("wall not in summary");
            return p.Summary;
        }

        static string TestSobjRealIfPresent(TextWriter w)
        {
            string[] cand =
            {
                "/workspace/rdk-dl/CGM4331COM_5.2p16s1_PROD_sey-signed.bin",
                "/workspace/rdk-dl/CGM4140COM_5.3p11s1_PROD_sey-signed.bin",
                "rdk-dl/CGM4331COM_5.2p16s1_PROD_sey-signed.bin",
                "rdk-dl/CGM4140COM_5.3p11s1_PROD_sey-signed.bin"
            };
            foreach (var pth in cand)
            {
                if (!File.Exists(pth)) continue;
                var p = RdkBSobj.ParseFile(pth);
                if (!p.FoundSobj) throw new Exception(pth + " no SOBJ");
                if (!p.CiphertextWall) throw new Exception(pth + " expected ENCK wall, got " + p.Summary);
                w.WriteLine(p.Summary);
                if (!string.IsNullOrEmpty(p.CrossCheck)) w.WriteLine(p.CrossCheck);
                return Path.GetFileName(pth) + " wall=yes sections=" + p.Sections.Length;
            }
            return "skipped (no CGM4331/CGM4140 image on disk)";
        }

        static string TestCdlHogIdentify(TextWriter w)
        {
            var hog = new byte[0x200];
            Encoding.ASCII.GetBytes("Pace").CopyTo(hog, 0);
            Encoding.ASCII.GetBytes("Pimg").CopyTo(hog, 0x28);
            Encoding.ASCII.GetBytes("The Hog Assembler greets you").CopyTo(hog, 0x80);
            Encoding.ASCII.GetBytes("Entry point to jump to: 0x86400338").CopyTo(hog, 0xC0);
            var id = CdlContainer.Identify(hog);
            if (id.Kind != "pace-hog") throw new Exception("kind=" + id.Kind);
            if (id.HogEntry != 0x86400338) throw new Exception("entry=" + id.HogEntry.ToString("X"));
            return "Pace/Pimg entry=0x" + id.HogEntry.ToString("X8");
        }

        static string TestArmA32Uart(TextWriter w)
        {
            var bus = new ArmRam(0x100000, _ => { });
            bus.UartBase = 0xF0406B00;
            var cpu = new ArmV7Core(bus);
            var prog = RdkBBootSession.MakeCleartextA32UartProbe();
            Buffer.BlockCopy(prog, 0, bus.Mem, 0x8000, prog.Length);
            cpu.BootLinux(0x8000, 0);
            cpu.Step(32);
            if (bus.UartOut.ToString() != "H")
                throw new Exception("uart='" + bus.UartOut + "' stop=" + cpu.StopReason + " pc=0x" + cpu.R[15].ToString("X8") + " unimpl=" + cpu.LastUnimpl);
            if (cpu.R[15] != 0x8010)
                throw new Exception("expected tight b . at 0x8010, pc=0x" + cpu.R[15].ToString("X8"));
            return "UART H steps=" + cpu.Steps + " pc=0x" + cpu.R[15].ToString("X8");
        }

        static string TestRdkBCleartextBoot(TextWriter w)
        {
            var r = RdkBBootSession.Boot(RdkBBootSession.MakeCleartextA32UartProbe(), "a32-probe", null, null, 64, _ => { });
            if (r.CiphertextWall) throw new Exception("probe is cleartext");
            if (r.Uart != "H")
                throw new Exception("uart='" + r.Uart + "' stop=" + r.StopReason);
            return r.StopReason;
        }

        static string TestPx013Handoff(TextWriter w)
        {
            string cmd = RdkVHandoff.ComposeCmdline(null, null, 0);
            if (cmd.IndexOf("maxcpus=1", StringComparison.Ordinal) < 0)
                throw new Exception("default cmdline missing maxcpus=1: " + cmd);
            if (cmd.IndexOf("console=ttyS0", StringComparison.Ordinal) < 0)
                throw new Exception("default cmdline missing console: " + cmd);
            var ramdisk = new byte[] { 0x1F, 0x8B, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x03 };
            string withRd = RdkVHandoff.ComposeCmdline("rdinit=/init", ramdisk, RdkVHandoff.DefaultInitrdPhys);
            if (withRd.IndexOf("rd_start=0x82000000", StringComparison.Ordinal) < 0)
                throw new Exception("rd_start missing: " + withRd);
            if (withRd.IndexOf("rd_size=" + ramdisk.Length, StringComparison.Ordinal) < 0)
                throw new Exception("rd_size missing: " + withRd);
            if (withRd.IndexOf("rdinit=/init", StringComparison.Ordinal) < 0)
                throw new Exception("rdinit dropped: " + withRd);
            var ram = new ProcessorEmulator.Emulation.RamDevice(0, 0x1000000);
            RdkVHandoff.InstallEarlyVectors(ram);
            uint j = ram.Read32(0x180);
            if (j == 0) throw new Exception("vector 0x80000180 still empty");
            uint eret = ram.Read32(RdkVHandoff.EarlyHandlerVa & 0x1FFFFFFFu);
            if (eret == 0) throw new Exception("early handler empty");
            RdkVHandoff.WritePiggy(ram, cmd);
            byte b0 = ram.Read8(RdkVHandoff.PiggyVa & 0x1FFFFFFFu);
            if (b0 != (byte)'m') throw new Exception("piggy not written");
            return "cmd='" + cmd + "' rd='" + withRd + "' vec=0x" + j.ToString("X8");
        }

        static string TestPx013Kernel(TextWriter w)
        {
            string path = RdkVBootSession.FindPx013Kernel();
            if (string.IsNullOrEmpty(path))
                throw new Exception("px013-kernel.bin not found (set RDK_PX013_KERNEL or place testdata/px013-kernel.bin.gz)");
            byte[] data = LinuxImage.LoadFile(path);
            var ident = LinuxImage.Identify(data);
            if (ident.Kind != LinuxImageKind.MipsRawKernel)
                throw new Exception("expected MipsRawKernel, got " + ident.Kind + " " + ident.Note);
            if (ident.Version.IndexOf("3.3.8", StringComparison.Ordinal) < 0)
                throw new Exception("version=" + ident.Version);
            var log = new StringBuilder();
            var opt = new RdkVBootOptions { MaxSteps = 20_000_000, WallSeconds = 60 };
            var r = RdkVBootSession.Run(data, path, opt, s => log.AppendLine(s));
            w.WriteLine("px013 kind=" + r.Kind);
            w.WriteLine("px013 version=" + r.Version);
            w.WriteLine("px013 cmdline=" + r.Cmdline);
            w.WriteLine("px013 note=" + r.Note);
            w.WriteLine("px013 steps=" + r.Steps);
            w.WriteLine("px013 start=0x" + r.StartPc.ToString("X8") + " end=0x" + r.EndPc.ToString("X8"));
            w.WriteLine("px013 uart-len=" + r.Uart.Length);
            if (r.Uart.Length > 0) w.WriteLine("px013 uart<<" + r.Uart.Replace("\r", "") + ">>");
            w.WriteLine("px013 first-exc=" + r.FirstExc);
            w.WriteLine("px013 assists=" + r.EarlyVecAssists);
            w.WriteLine("px013 stop=" + r.StopReason);
            if (r.PcSamples.Length > 0)
            {
                var sb = new StringBuilder("px013 pc");
                int n = Math.Min(12, r.PcSamples.Length);
                for (int i = 0; i < n; i++) sb.Append(" 0x").Append(r.PcSamples[i].ToString("X8"));
                w.WriteLine(sb.ToString());
            }
            if (r.StartPc != 0x80001400) throw new Exception("entry trampoline expected 0x80001400");
            if (r.Steps < 1) throw new Exception("no instructions retired");
            if (r.EndPc == r.StartPc && r.FirstExc.Length == 0)
                throw new Exception("PC did not advance");
            if (r.Uart.IndexOf("Linux version 3.3.8", StringComparison.Ordinal) < 0)
                throw new Exception("kernel banner missing from UART: " + r.Uart);
            if (r.Cmdline.IndexOf("maxcpus=1", StringComparison.Ordinal) < 0)
                throw new Exception("injected cmdline missing maxcpus=1");
            if (r.Uart.IndexOf("Kernel command line: maxcpus=1", StringComparison.Ordinal) < 0)
                throw new Exception("kernel did not take piggy cmdline: " + r.Uart);
            if (r.Uart.IndexOf("SMP: Booting CPU1", StringComparison.Ordinal) >= 0)
                throw new Exception("still waiting on CPU1");
            return "steps=" + r.Steps + " pc 0x" + r.StartPc.ToString("X8") + "->0x" + r.EndPc.ToString("X8") + " uart=" + r.Uart.Length + " " + r.StopReason;
        }
    }
}
