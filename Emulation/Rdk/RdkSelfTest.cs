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
            fail += Expect(w, "uart-thre-iir", TestUartThreIir);
            fail += Expect(w, "uart-rx-irq67", TestUartRxIrq67);
            fail += Expect(w, "mips32-linux-isa", TestMips32LinuxIsa);
            fail += Expect(w, "px013-kernel", TestPx013Kernel);
            fail += Expect(w, "px013-initrd", TestPx013Initrd);
            fail += Expect(w, "px013-fb", TestPx013Framebuffer);
            fail += Expect(w, "rdk-fb-device", TestRdkFramebufferDevice);
            fail += Expect(w, "initrd-fb-patch", TestInitrdFbPatch);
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
            string autoRd = RdkVHandoff.ComposeCmdline(null, ramdisk, RdkVHandoff.DefaultInitrdPhys);
            if (autoRd.IndexOf("rdinit=/init", StringComparison.Ordinal) < 0)
                throw new Exception("initrd cmdline missing rdinit=/init: " + autoRd);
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

        static string TestUartThreIir(TextWriter w)
        {
            bool irq = false;
            var mmio = new Bcm7xxxMmio(_ => { }, 0x10000000, 0x00800000) { IrqLine = p => irq = p };
            if (mmio.Read32(0x406B08) != 0x01)
                throw new Exception("IIR idle expected 0x01");
            mmio.Write32(0x406B04, 2); // IER.THRI
            if (!irq) throw new Exception("THRI did not assert IrqLine");
            uint iir = mmio.Read32(0x406B08);
            if (iir != 0x02)
                throw new Exception("IIR THRE expected 0x02 got 0x" + iir.ToString("X"));
            mmio.Write32(0x406B04, 0);
            if (irq) throw new Exception("clearing IER left IrqLine asserted");
            if (mmio.Read32(0x406B08) != 0x01)
                throw new Exception("IIR did not return to no-int");
            return "IER.THRI -> IIR=0x02";
        }

        static string TestUartRxIrq67(TextWriter w)
        {
            const uint ttyS0 = 0x406B00;
            bool irq = false;
            var mmio = new Bcm7xxxMmio(_ => { }, 0x10000000, 0x00800000) { IrqLine = p => irq = p };
            mmio.UartRxPush(ttyS0, (byte)'Q');
            if ((mmio.Read32(0x406B14) & 1) == 0) throw new Exception("LSR.DR clear with RX byte");
            mmio.Write32(0x406B04, 1); // IER.RDAI
            if (!irq) throw new Exception("RDAI did not assert IrqLine");
            if ((mmio.Read32(0x406B08) & 0x0F) != 0x04) throw new Exception("IIR RDA expected 0x04");
            uint l1w2 = mmio.Read32(0x41B508); // bcm7038-l1 W2 STATUS, irq 67 -> bit 3
            if ((l1w2 & 8) == 0) throw new Exception("L1 W2 missing irq67 bit got 0x" + l1w2.ToString("X"));
            if (mmio.Read32(ttyS0) != 'Q') throw new Exception("RBR pop");
            if ((mmio.Read32(0x406B14) & 1) != 0) throw new Exception("LSR.DR stuck after RBR");
            return "RBR+LSR.DR+IIR=0x04+L1 irq67";
        }

        static string TestMips32LinuxIsa(TextWriter w)
        {
            string msg = Mips32LinuxIsa.RunAll();
            w.WriteLine("mips32-linux-isa " + msg);
            return msg;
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

        static string TestPx013Initrd(TextWriter w)
        {
            string path = Environment.GetEnvironmentVariable("RDK_PX013_INITRD") ?? "";
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                string[] td =
                {
                    Path.Combine("testdata", "px013-initrd.cpio.gz"),
                    Path.Combine("testdata", "px013-initrd.cpio")
                };
                path = "";
                foreach (var p in td)
                    if (File.Exists(p)) { path = p; break; }
            }
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return "skipped (no initrd; set RDK_PX013_INITRD or place testdata/px013-initrd.cpio.gz)";

            string kern = RdkVBootSession.FindPx013Kernel();
            if (string.IsNullOrEmpty(kern))
                throw new Exception("initrd present but px013 kernel not found");
            byte[] rd = LinuxImage.LoadFile(path);
            if (rd.Length < 128 || rd[0] != (byte)'0' || rd[1] != (byte)'7')
                throw new Exception("initrd is not a newc cpio (after gunzip)");
            var opt = new RdkVBootOptions
            {
                MaxSteps = RdkVBootSession.InitrdMaxSteps,
                WallSeconds = 600,
                Initrd = rd,
                Cmdline = "maxcpus=1 console=ttyS0,115200 rdinit=/init"
            };
            var log = new StringBuilder();
            var r = RdkVBootSession.RunFile(kern, opt, s => log.AppendLine(s));
            w.WriteLine("px013-initrd steps=" + r.Steps);
            w.WriteLine("px013-initrd start=0x" + r.StartPc.ToString("X8") + " end=0x" + r.EndPc.ToString("X8"));
            w.WriteLine("px013-initrd cmdline=" + r.Cmdline);
            w.WriteLine("px013-initrd uart-len=" + r.Uart.Length);
            if (r.Uart.Length > 0) w.WriteLine("px013-initrd uart<<" + r.Uart.Replace("\r", "") + ">>");
            w.WriteLine("px013-initrd first-exc=" + r.FirstExc);
            w.WriteLine("px013-initrd stop=" + r.StopReason);
            w.WriteLine("px013-initrd saw-initramfs=" + r.SawInitramfs + " saw-userspace=" + r.SawUserspace + " syscalls=" + r.SyscallCount);
            if (r.Uart.IndexOf("Linux version 3.3.8", StringComparison.Ordinal) < 0)
                throw new Exception("kernel banner missing from UART");
            if (r.Cmdline.IndexOf("rd_start=0x82000000", StringComparison.Ordinal) < 0)
                throw new Exception("rd_start missing from cmdline: " + r.Cmdline);
            if (r.Uart.IndexOf("Trying to unpack rootfs image as initramfs", StringComparison.Ordinal) < 0)
                throw new Exception("kernel did not unpack initramfs: " + r.Uart);
            if (r.Uart.IndexOf("rootfs image is not initramfs", StringComparison.Ordinal) >= 0)
                throw new Exception("kernel rejected initramfs image");
            if (r.Uart.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) < 0)
                throw new Exception("userspace /init banner missing from UART: " + r.Uart);
            if (r.Uart.IndexOf("Linux (none) 3.3.8", StringComparison.Ordinal) < 0)
                throw new Exception("uname -a missing from UART");
            if (r.Uart.IndexOf("imagename:PX013AN", StringComparison.Ordinal) < 0)
                throw new Exception("/version.txt missing from UART");
            if (r.Uart.IndexOf("/ #", StringComparison.Ordinal) < 0)
                throw new Exception("busybox sh prompt missing from UART");
            if (!r.SawUserspace)
                throw new Exception("SawUserspace not set");
            return "steps=" + r.Steps + " initramfs=" + r.SawInitramfs + " userspace=" + r.SawUserspace + " " + r.StopReason;
        }

        static string TestInitrdFbPatch(TextWriter w)
        {
            string path = RdkVBootSession.FindPx013Initrd();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return "skipped (no initrd)";
            byte[] raw = LinuxImage.LoadFile(path);
            byte[] patched = RdkInitrdCpioPatch.InjectFbMemTest(raw, out string note);
            string text = System.Text.Encoding.ASCII.GetString(patched);
            if (text.IndexOf("PX013_FB_OK", StringComparison.Ordinal) < 0)
                throw new Exception("patched init missing marker");
            if (text.IndexOf("bin/fbmemtest", StringComparison.Ordinal) < 0)
                throw new Exception("patched cpio missing fbmemtest");
            string seek = "seek=" + RdkFbUartScript.MemDdSeekBlocks;
            if (text.IndexOf(seek, StringComparison.Ordinal) < 0)
                throw new Exception("patched fbmemtest missing " + seek);
            return note + " delta=" + (patched.Length - raw.Length);
        }

        static string TestRdkFramebufferDevice(TextWriter w)
        {
            RdkFramebuffer.ResetLive();
            var wrap = new RdkRamWithFramebuffer(0, 0x20000000);
            var fb = wrap.Framebuffer;
            fb.SetCounting(true);
            wrap.Write32(fb.Phys, 0x11223344);
            if (!fb.GuestVideoWrote) throw new Exception("write tracking");
            if (!fb.IsLikelyNonBlank()) throw new Exception("expected non-blank sample");
            var mmio = new Bcm7xxxMmio(_ => { }, 0x10000000, 0x00800000) { FramebufferPhys = fb.Phys };
            if (mmio.Read32(0x5A0000) != fb.Phys) throw new Exception("GFD probe base");
            if (mmio.Read32(0x5A0004) != (uint)fb.Width) throw new Exception("GFD probe width");
            return "writes=" + fb.WriteBytes + " probe=ok";
        }

        static string TestPx013Framebuffer(TextWriter w)
        {
            string flag = Environment.GetEnvironmentVariable("RDK_PX013_FB_TEST") ?? "";
            if (flag != "1" && !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
                return "skipped (set RDK_PX013_FB_TEST=1 with RDK_PX013_INITRD)";

            string initrd = RdkVBootSession.FindPx013Initrd();
            if (string.IsNullOrEmpty(initrd) || !File.Exists(initrd))
                return "skipped (no initrd)";
            string kern = RdkVBootSession.FindPx013Kernel();
            if (string.IsNullOrEmpty(kern))
                throw new Exception("kernel missing for fb test");

            string png = Environment.GetEnvironmentVariable("RDK_PX013_FB_OUT") ?? Path.Combine(Path.GetTempPath(), "px013-fb-test.png");
            byte[] initrdBlob = LinuxImage.LoadFile(initrd);
            initrdBlob = RdkInitrdCpioPatch.InjectFbMemTest(initrdBlob, out _);
            var opt = new RdkVBootOptions
            {
                MaxSteps = RdkVBootSession.InitrdMaxSteps,
                WallSeconds = 900,
                Initrd = initrdBlob,
                Cmdline = "maxcpus=1 console=ttyS0,115200 rdinit=/init",
                FbCountFromBoot = true,
                FbOut = png
            };
            var log = new StringBuilder();
            var r = RdkVBootSession.RunFile(kern, opt, s => log.AppendLine(s));
            w.WriteLine("px013-fb steps=" + r.Steps);
            w.WriteLine("px013-fb stop=" + r.StopReason);
            w.WriteLine("px013-fb guest=" + r.GuestVideoWrote + " bytes=" + r.FbWriteBytes + " path=" + r.FbFramePath);
            bool fbMarker = r.Uart.IndexOf("PX013_FB_DONE", StringComparison.Ordinal) >= 0
                || r.Uart.IndexOf("PX013_FB_OK", StringComparison.Ordinal) >= 0;
            const long minBytes = 262_144;
            if (!r.GuestVideoWrote || r.FbWriteBytes < minBytes)
                throw new Exception("guest did not write framebuffer RAM bytes=" + r.FbWriteBytes);
            if (r.FbNote.IndexOf("nonblack-samples=0", StringComparison.Ordinal) >= 0)
                throw new Exception("framebuffer image blank");
            if (!fbMarker)
                w.WriteLine("px013-fb note: UART marker missing (dd seek=" + RdkFbUartScript.MemDdSeekBlocks + " writes=" + r.FbWriteBytes + ")");
            if (!r.FbFramePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                && !r.FbFramePath.EndsWith(".ppm", StringComparison.OrdinalIgnoreCase))
                throw new Exception("frame not saved: " + r.FbFramePath);
            if (!File.Exists(r.FbFramePath) && !File.Exists(Path.ChangeExtension(r.FbFramePath, ".ppm")))
                throw new Exception("frame file missing: " + r.FbFramePath);
            RdkFramebuffer.ResetLive();
            return "writes=" + r.FbWriteBytes + " png=" + r.FbFramePath;
        }
    }
}
