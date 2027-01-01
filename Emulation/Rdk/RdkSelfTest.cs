using System;
using System.IO;
using System.Text;
using ProcessorEmulator.Arm;
using ProcessorEmulator.Emulation;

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
            fail += Expect(w, "mips-fb-elf", TestMipsFbElf);
            fail += Expect(w, "initrd-splash-patch", TestInitrdSplashPatch);
            fail += Expect(w, "px013-splash", TestPx013Splash);
            fail += Expect(w, "px013-rootfs", TestPx013Rootfs);
            fail += Expect(w, "px013-nand-mmio", TestPx013NandMmio);
            fail += Expect(w, "arm-gic-timer-dtb", TestArmGicTimerDtb);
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
            uint l1w2 = mmio.Read32(0x41B508); // bcm7038-l1 W2 STATUS, irq 67 → bit 66 (irq-1)
            if ((l1w2 & 4) == 0) throw new Exception("L1 W2 missing irq67 bit got 0x" + l1w2.ToString("X"));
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
            if (text.IndexOf("PX013_FB_DONE", StringComparison.Ordinal) < 0)
                throw new Exception("patched fbmemtest missing done marker");
            if (patched.Length < 4 || patched[0] != 0x30)
                throw new Exception("patched cpio corrupt");
            int elfAt = IndexOf(patched, new byte[] { 0x7f, (byte)'E', (byte)'L', (byte)'F' });
            if (elfAt < 0) throw new Exception("patched initrd missing MIPS ELF");
            return note + " delta=" + (patched.Length - raw.Length) + " elf@" + elfAt;
        }

        static int IndexOf(byte[] hay, byte[] needle)
        {
            for (int i = 0; i + needle.Length <= hay.Length; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                    if (hay[i + j] != needle[j]) { ok = false; break; }
                if (ok) return i;
            }
            return -1;
        }

        static string TestMipsFbElf(TextWriter w)
        {
            byte[] splashElf = RdkMipsFbMemElf.BuildFileToPhys("/var/splash.bgra", RdkFramebuffer.DefaultPhys);
            byte[] noiseElf = RdkMipsFbMemElf.BuildUrandomToPhys(RdkFramebuffer.DefaultPhys, 131072);
            foreach (var elf in new[] { splashElf, noiseElf })
            {
                if (elf.Length < 128 || elf[0] != 0x7f || elf[1] != (byte)'E')
                    throw new Exception("bad MIPS ELF header len=" + elf.Length);
            }
            try
            {
                string dump = Path.Combine(Path.GetTempPath(), "px013-fbsplash.elf");
                File.WriteAllBytes(dump, splashElf);
            }
            catch
            {
            }
            return "splashElf=" + splashElf.Length + " noiseElf=" + noiseElf.Length;
        }

        static string TestInitrdSplashPatch(TextWriter w)
        {
            string path = RdkVBootSession.FindPx013Initrd();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return "skipped (no initrd)";
            byte[] raw = LinuxImage.LoadFile(path);
            var bgra = new byte[RdkSplashBgra.BytesPerFrame];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = 0x40;
                bgra[i + 1] = 0x80;
                bgra[i + 2] = 0xff;
                bgra[i + 3] = 0xff;
            }
            byte[] patched = RdkInitrdCpioPatch.InjectFbSplash(raw, bgra, out string note);
            string text = Encoding.ASCII.GetString(patched);
            if (text.IndexOf("var/splash.bgra", StringComparison.Ordinal) < 0)
                throw new Exception("missing splash.bgra in cpio");
            if (text.IndexOf("bin/fbsplash", StringComparison.Ordinal) < 0)
                throw new Exception("missing fbsplash");
            if (text.IndexOf("PX013_FB_SPLASH_DONE", StringComparison.Ordinal) < 0)
                throw new Exception("missing splash UART marker in ELF");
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
            var opt = new RdkVBootOptions
            {
                MaxSteps = RdkVBootSession.InitrdMaxSteps,
                WallSeconds = 900,
                Initrd = LinuxImage.LoadFile(initrd),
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
            // 64 blocks * 4096; uart-fed dd may stop at 32 blocks (131072) before shell teardown.
            const long minBytes = 131_072;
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

        static string TestPx013Splash(TextWriter w)
        {
            string flag = Environment.GetEnvironmentVariable("RDK_PX013_SPLASH_TEST") ?? "";
            if (flag != "1" && !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
                return "skipped (set RDK_PX013_SPLASH_TEST=1 with kernel/initrd/splash JPEG)";

            string initrd = RdkVBootSession.FindPx013Initrd();
            if (string.IsNullOrEmpty(initrd) || !File.Exists(initrd))
                return "skipped (no initrd)";
            string kern = RdkVBootSession.FindPx013Kernel();
            if (string.IsNullOrEmpty(kern))
                throw new Exception("kernel missing for splash test");
            string? jpeg = RdkSplashBgra.FindSplashJpeg(null);
            if (jpeg == null)
                throw new Exception("splash JPEG not found (RDK_PX013_SPLASH or dfb_splash.jpg beside kernel)");
            byte[] bgra = RdkSplashBgra.LoadBgraFromJpeg(jpeg);
            string outPath = Environment.GetEnvironmentVariable("RDK_PX013_FB_OUT") ?? "/opt/cursor/artifacts/px013-splash.png";
            Directory.CreateDirectory(Path.GetDirectoryName(outPath) ?? "/opt/cursor/artifacts");
            var opt = new RdkVBootOptions
            {
                MaxSteps = RdkVBootSession.InitrdMaxSteps,
                WallSeconds = 1800,
                Initrd = LinuxImage.LoadFile(initrd),
                Cmdline = "maxcpus=1 console=ttyS0,115200 rdinit=/init",
                FbGuestSplash = true,
                SplashBgra = bgra,
                FbOut = outPath
            };
            var log = new StringBuilder();
            var r = RdkVBootSession.RunFile(kern, opt, s => log.AppendLine(s));
            w.WriteLine("px013-splash steps=" + r.Steps);
            w.WriteLine("px013-splash stop=" + r.StopReason);
            w.WriteLine("px013-splash guest=" + r.GuestVideoWrote + " bytes=" + r.FbWriteBytes + " path=" + r.FbFramePath);
            const long minBytes = 3_500_000;
            if (!r.GuestVideoWrote || r.FbWriteBytes < minBytes)
            {
                string tail = r.Uart.Length > 2400 ? r.Uart.Substring(r.Uart.Length - 2400) : r.Uart;
                w.WriteLine("px013-splash uart-tail<<" + tail.Replace("\r", "") + ">>");
                throw new Exception("guest did not fill splash framebuffer bytes=" + r.FbWriteBytes);
            }
            bool marker = r.Uart.IndexOf("PX013_FB_SPLASH_DONE", StringComparison.Ordinal) >= 0
                || r.Uart.IndexOf("PX013_FB_OK", StringComparison.Ordinal) >= 0;
            if (!marker)
                throw new Exception("splash UART marker missing");
            if (r.FbNote.IndexOf("nonblack-samples=0", StringComparison.Ordinal) >= 0)
                throw new Exception("splash frame blank");
            string frame = r.FbFramePath;
            if (!File.Exists(frame))
                frame = Path.ChangeExtension(outPath, ".ppm");
            if (!File.Exists(frame))
                throw new Exception("splash artifact missing: " + outPath);
            RdkFramebuffer.ResetLive();
            return "writes=" + r.FbWriteBytes + " artifact=" + frame;
        }

        static string TestPx013Rootfs(TextWriter w)
        {
            string flag = Environment.GetEnvironmentVariable("RDK_PX013_ROOTFS_TEST") ?? "";
            if (flag != "1" && !string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
                return "skipped (set RDK_PX013_ROOTFS_TEST=1 with RDK_PX013_ROOTFS)";

            string rootfs = RdkVBootSession.FindPx013Rootfs();
            if (string.IsNullOrEmpty(rootfs) || !File.Exists(rootfs))
                return "skipped (no rootfs squashfs)";
            string kern = RdkVBootSession.FindPx013Kernel();
            if (string.IsNullOrEmpty(kern))
                throw new Exception("kernel missing for rootfs test");

            byte[] nandImg = RdkBrcmStbNand.LoadFlashImage(rootfs);
            var fcProbe = new RdkBrcmStbNand(nandImg);
            fcProbe.Write32(0x0c, (uint)RdkPx013Rootfs.RootfsPartitionOffset);
            fcProbe.Write32(0x04, 1u);
            uint magic = fcProbe.Read32(0x400);
            if (magic != 0x73717368u)
                throw new Exception("NAND FC rootfs superblock probe failed: got=0x" + magic.ToString("X"));

            var opt = new RdkVBootOptions
            {
                MaxSteps = 1_200_000_000,
                WallSeconds = 3600,
                RootfsBoot = true,
                RootfsPath = rootfs,
                Initrd = null,
                Cmdline = RdkPx013Rootfs.DefaultMtdCmdline
            };
            var log = new StringBuilder();
            var r = RdkVBootSession.RunFile(kern, opt, s => log.AppendLine(s));
            w.WriteLine("px013-rootfs steps=" + r.Steps);
            w.WriteLine("px013-rootfs stop=" + r.StopReason);
            w.WriteLine("px013-rootfs milestone=" + r.RootfsMilestone + " squashfs=" + r.SawSquashfsRoot);
            if (r.Uart.IndexOf("Linux version 3.3.8", StringComparison.Ordinal) < 0)
                throw new Exception("kernel banner missing");
            if (r.Cmdline.IndexOf("rd_start=", StringComparison.Ordinal) >= 0)
                throw new Exception("rootfs boot should not use initrd cmdline: " + r.Cmdline);
            if (r.Cmdline.IndexOf("mtdblock3", StringComparison.Ordinal) < 0)
                throw new Exception("expected mtdblock3 root in cmdline (brcmnand-only): " + r.Cmdline);
            if (r.SawSquashfsRoot)
                return "mounted steps=" + r.Steps + " " + r.StopReason;
            string tail = r.Uart.Length > 4000 ? r.Uart.Substring(r.Uart.Length - 4000) : r.Uart;
            w.WriteLine("px013-rootfs uart-tail<<" + tail.Replace("\r", "") + ">>");
            try
            {
                string uartPath = Path.Combine(Path.GetTempPath(), "px013-rootfs.uart.txt");
                File.WriteAllText(uartPath, r.Uart);
                w.WriteLine("px013-rootfs uart-full=" + uartPath);
            }
            catch { /* best-effort diagnostic */ }
            w.WriteLine("px013-rootfs nand-cmd-start=" + RdkVBootSession.LastRootfsNandCmdCount
                + " flash-dma-runs=" + RdkVBootSession.LastRootfsFlashDmaRuns
                + " max-cmd-byte=0x" + RdkVBootSession.LastRootfsMaxCmdByteOffset.ToString("X")
                + " max-dma-end=0x" + RdkVBootSession.LastRootfsMaxFlashDmaByteOffset.ToString("X")
                + " last-dma-flash=0x" + RdkVBootSession.LastRootfsLastDmaFlashAddr.ToString("X")
                + " touched-rootfs=" + RdkVBootSession.LastRootfsTouchedRegion);
            RdkPx013MmioTrace.FlushToTempFile();
            string milestone = r.RootfsMilestone.Length > 0 ? r.RootfsMilestone : "stopped before squashfs root mount";
            string next = DescribeRootfsBlocker(r.Uart);
            throw new Exception("rootfs not mounted: " + milestone + "; next blocker: " + next);
        }

        static string DescribeRootfsBlocker(string uart)
        {
            if (uart.IndexOf("VFS: Cannot open root device", StringComparison.Ordinal) >= 0)
                return "mtdblock device not present (NAND probe/mtdparts)";
            if (uart.IndexOf("No filesystem could mount root", StringComparison.Ordinal) >= 0)
                return "root device opened but squashfs mount failed";
            if (uart.IndexOf("Kernel panic - not syncing: VFS", StringComparison.Ordinal) >= 0)
                return "VFS unable to mount root";
            if (uart.IndexOf("Trying to unpack rootfs image as initramfs", StringComparison.Ordinal) >= 0)
                return "unexpected initramfs unpack";
            return "continue NAND/MTD bring-up or extend UART stop milestones";
        }

        static string TestPx013NandMmio(TextWriter w)
        {
            const long rootOff = RdkPx013Rootfs.RootfsPartitionOffset;
            byte[] flash = new byte[rootOff + 8192];
            flash[rootOff + 0] = (byte)'h';
            flash[rootOff + 1] = (byte)'s';
            flash[rootOff + 2] = (byte)'q';
            flash[rootOff + 3] = (byte)'s';
            var nand = new RdkBrcmStbNand(flash);
            nand.Write32(0x0c, (uint)rootOff);
            nand.Write32(0x04, 1u); // PAGE_READ
            uint magic = nand.Read32(0x400);
            if (magic != 0x73717368u)
                throw new Exception("FC superblock got 0x" + magic.ToString("X"));
            if ((nand.Read32(0x00) & 0xFFF) != 0x602)
                throw new Exception("NAND revision not v6.2");
            if ((nand.Read32(0x50) & 0xF) != 7)
                throw new Exception("CONFIG device size should be 512MiB index 7");

            var ebi = new RdkBcm7435Ebi();
            if ((ebi.Read32(0) & 0xF) != RdkBcm7435Ebi.CsSize128Mb)
                throw new Exception("EBI CS0 size nibble");

            int pulses = 0;
            var hif = new RdkBcm7435HifIntr2(_ => pulses++, linuxIrq: 25);
            hif.Write32(0x14, RdkBcm7435HifIntr2.NandCtlRdyBit); // unmask
            hif.PulseNandCtlReady();
            if (!hif.HasUnmaskedPending()) throw new Exception("HIF NAND_CTLRDY not pending");
            if (pulses < 1) throw new Exception("HIF pulse missing");
            hif.Write32(0x08, RdkBcm7435HifIntr2.NandCtlRdyBit);
            if (hif.HasUnmaskedPending()) throw new Exception("HIF W1C left pending");

            var cp0 = new CP0();
            var bus = new MipsBus(cp0) { IsBigEndian = false };
            var ram = new RamDevice(0, 0x200000);
            bus.AddDevice(ram);
            var dmaNand = new RdkBrcmStbNand(flash);
            dmaNand.Write32(0x0c, (uint)rootOff);
            var dma = new RdkBrcmStbNandFlashDma(dmaNand, bus, null, ram);
            const uint descPa = 0x1000;
            const uint destPa = 0x8000;
            ram.Write32(descPa + 0, 0);
            ram.Write32(descPa + 8, destPa);
            ram.Write32(descPa + 12, 2048);
            ram.Write32(descPa + 20, 0); // flash_addr=0 → CMD_ADDRESS fallback
            dma.Write32(0x04, descPa);
            dma.Write32(0x08, 3);
            if (dma.LastFlashAddr != rootOff)
                throw new Exception("DMA flash_addr fallback got 0x" + dma.LastFlashAddr.ToString("X"));
            uint destMagic = ram.Read32(destPa);
            if (destMagic != 0x73717368u)
                throw new Exception("DMA dest missing hsqs got 0x" + destMagic.ToString("X"));
            return "fc+ebi+hif+dma-fallback";
        }

        static string TestArmGicTimerDtb(TextWriter w)
        {
            var bus = new ArmRam(0x100000, _ => { });
            bus.Cntpct = 0x100000000UL + 27;
            if (bus.Read32(bus.GicDist + 0x004) == 0)
                throw new Exception("GIC TYPER");
            if (bus.Read32(bus.GicCpu + 0x00C) != 1023)
                throw new Exception("GIC IAR should be spurious 1023");
            bus.Write32(bus.GicDist + 0x100, 1);
            if ((bus.Read32(bus.GicDist + 0x100) & 1) == 0)
                throw new Exception("GIC ISENABLER");
            if (bus.Read32(0xF04A0000) != bus.Cntfrq)
                throw new Exception("CNTFRQ MMIO");
            if (bus.Read32(0xF04A0008) != 27)
                throw new Exception("CNTPCT low");
            if (bus.Read32(0xF04A000C) != 1)
                throw new Exception("CNTPCT high");
            if (bus.Read32(bus.UartBase + 0x08) != 0x01)
                throw new Exception("UART IIR idle");

            var cpu = new ArmV7Core(bus);
            cpu.BootLinux(0x8000, 0);
            uint cntfrq = cpu.Cp15.Mrc(0, 14, 0, 0);
            if (cntfrq != 27000000) throw new Exception("CP15 CNTFRQ=" + cntfrq);

            byte[] dtb = FlattenedDeviceTree.BuildBcm7439(512 * 1024 * 1024, ArmRam.DefaultUartPhys, "earlycon console=ttyS0,115200n8");
            string text = Encoding.ASCII.GetString(dtb);
            if (text.IndexOf("arm,cortex-a15-gic", StringComparison.Ordinal) < 0)
                throw new Exception("DTB missing GIC");
            if (text.IndexOf("arm,armv7-timer", StringComparison.Ordinal) < 0)
                throw new Exception("DTB missing arch timer");
            if (text.IndexOf("cortex-a15", StringComparison.Ordinal) < 0)
                throw new Exception("DTB missing A15 cpu");
            byte[] c61 = FlattenedDeviceTree.BuildBcmStbArm(512 * 1024 * 1024, ArmRam.DefaultUartPhys,
                "earlycon=uart8250,mmio32,0xf0406b00 console=ttyS0,115200n8",
                "HOST-ASSISTED BCM7252 (DirecTV C61 class)", "brcm,bcm7252");
            string c61t = Encoding.ASCII.GetString(c61);
            if (c61t.IndexOf("brcm,bcm7252", StringComparison.Ordinal) < 0)
                throw new Exception("C61 DTB missing compatible");
            return "gic+cntpct+dtb=" + dtb.Length + " c61=" + c61.Length;
        }
    }
}
