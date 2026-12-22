using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using ProcessorEmulator.Core;

namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class RdkBootReport
    {
        public string Image = "";
        public string Kind = "";
        public string Version = "";
        public string Note = "";
        public uint LoadPhys;
        public uint EntryVa;
        public uint StartPc;
        public uint EndPc;
        public long Steps;
        public string StopReason = "";
        public string Uart = "";
        public string FirstExc = "";
        public uint[] PcSamples = Array.Empty<uint>();
        public bool HitUnimplemented;
        public string Unimplemented = "";
        public string HostAssisted = "";
        public string Cmdline = "";
        public uint InitrdPhys;
        public int InitrdLength;
        public int EarlyVecAssists;
        public int SyscallCount;
        public int TlbExcCount;
        public int RiCount;
        public bool SawInitramfs;
        public bool SawUserspace;
        public uint LastUserPc;
        public uint EndStatus;
        public uint EndCause;
        public uint EndEpc;
        public uint EndBadVa;
        public string SyscallLog = "";
        public string ExcHist = "";
        public string FirstUser = "";
        public string UserTrace = "";
        public string UserMap = "";
        public int UserExcCount;
        public string IrqMmio = "";
        /// <summary>printk lines found in RAM (independent of UART MMIO).</summary>
        public string PrintkRam = "";
    }

    // PX013AN (Pace Xi3, BCM7435 BMIPS) real kernel dump boot.
    // Hog/PX022AN Pace-Pimg images go through PaceHogSession.
    public static class RdkVBootSession
    {
        public const uint HostPrid = 0x00025A11; // HOST-ASSISTED BMIPS5000
        public const uint KernelEntry = 0x806608C0;
        public const uint RawTrampoline = 0x80001400;
        public const int DefaultMaxSteps = 2_000_000;
        public const int InitrdMaxSteps = 800_000_000;
        public const uint Px022DtbPhys = 0x00985380;
        // Linked _gp from vmlinux (lui/addiu $gp at VA 0x8078D124 -> 0x80910000).
        public const uint Px022Gp = 0x80910000;
        // Early head.S tuned strcmp/memcpy entry at 0x803AED1C reads the cmdline via $22.
        public const uint Px022FwCmdlinePhys = RdkVHandoff.ExternalDtbPhys;

        public static string FindPx013Kernel()
        {
            string? env = Environment.GetEnvironmentVariable("RDK_PX013_KERNEL");
            var cand = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(env)) cand.Add(env);
            cand.Add(Path.Combine("testdata", "px013-kernel.bin"));
            cand.Add(Path.Combine("testdata", "px013-kernel.bin.gz"));
            cand.Add("/tmp/px013-kernel.bin");
            cand.Add("/tmp/px013/px013-kernel.bin.gz");
            cand.Add("/home/ubuntu/.cursor/projects/workspace/uploads/px013-kernel.bin_909a.gz");
            cand.Add("/home/ubuntu/.cursor/projects/agent-repos-Processor-Emulator/uploads/px013-kernel.bin_7a0f.gz");
            string root = AppDomain.CurrentDomain.BaseDirectory;
            cand.Add(Path.Combine(root, "testdata", "px013-kernel.bin"));
            cand.Add(Path.Combine(root, "testdata", "px013-kernel.bin.gz"));
            foreach (var p in cand)
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            return "";
        }

        public static string FindPx013Initrd()
        {
            string? env = Environment.GetEnvironmentVariable("RDK_PX013_INITRD");
            var cand = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(env)) cand.Add(env);
            cand.Add(Path.Combine("testdata", "px013-initrd.cpio"));
            cand.Add(Path.Combine("testdata", "px013-initrd.cpio.gz"));
            cand.Add("/tmp/px013-initrd.cpio");
            cand.Add("/tmp/px013-initrd.cpio.gz");
            cand.Add("/tmp/px013/px013-initrd.cpio");
            cand.Add("/tmp/px013/px013-initrd.cpio.gz");
            cand.Add("/home/ubuntu/.cursor/projects/agent-repos-Processor-Emulator/uploads/px013-initrd.cpio_9f15.gz");
            string root = AppDomain.CurrentDomain.BaseDirectory;
            cand.Add(Path.Combine(root, "testdata", "px013-initrd.cpio"));
            cand.Add(Path.Combine(root, "testdata", "px013-initrd.cpio.gz"));
            foreach (var p in cand)
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            return "";
        }

        public static string FindPx022Kernel()
        {
            string? env = Environment.GetEnvironmentVariable("RDK_PX022_KERNEL");
            var cand = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(env)) cand.Add(env);
            cand.Add(Path.Combine("testdata", "px022-kernel.bin.gz"));
            cand.Add(Path.Combine("testdata", "px022-kernel.bin"));
            cand.Add("/cursor/stores/store-93c4f1ff-1637-4968-b2c6-0770e98208ac/rdk-px022/px022-kernel.bin.gz");
            string root = AppDomain.CurrentDomain.BaseDirectory;
            cand.Add(Path.Combine(root, "testdata", "px022-kernel.bin.gz"));
            foreach (var p in cand)
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            return "";
        }

        public static RdkBootReport RunFile(string path, int maxSteps = DefaultMaxSteps, Action<string>? log = null)
        {
            return RunFile(path, new RdkVBootOptions { MaxSteps = maxSteps }, log);
        }

        public static RdkBootReport RunFile(string path, RdkVBootOptions opt, Action<string>? log = null)
        {
            byte[] data = LinuxImage.LoadFile(path);
            return Run(data, path, opt, log);
        }

        public static RdkBootReport Run(byte[] data, string name, int maxSteps = DefaultMaxSteps, Action<string>? log = null)
        {
            return Run(data, name, new RdkVBootOptions { MaxSteps = maxSteps }, log);
        }

        public static RdkBootReport Run(byte[] data, string name, RdkVBootOptions opt, Action<string>? log = null)
        {
            log ??= (_ => { });
            opt ??= new RdkVBootOptions();
            var ident = LinuxImage.Identify(data);
            bool px022 = ident.MipsId == RdkMipsKernelId.Px022Linux451;
            bool earlyVec = opt.EarlyVectors && !px022;
            string cmdline = RdkVHandoff.ComposeCmdline(opt.Cmdline, opt.Initrd, opt.InitrdPhys);
            if (px022 && cmdline.IndexOf("earlycon=", StringComparison.Ordinal) < 0)
                cmdline += " earlycon=uart8250,mmio32,0x10406700";
            var report = new RdkBootReport
            {
                Image = name,
                Kind = ident.Kind.ToString(),
                Version = ident.Version,
                Note = ident.Note,
                LoadPhys = ident.LoadPhys,
                EntryVa = ident.EntryVa,
                Cmdline = cmdline,
                InitrdPhys = opt.Initrd != null ? opt.InitrdPhys : 0,
                InitrdLength = opt.Initrd != null ? opt.Initrd.Length : 0,
                HostAssisted = px022
                    ? "BMIPS DT a0=0 a1=-1 a2=DTB phys; fw_arg+0x80a12364 scratch; head j->0x8078D124; FW gates; _gp=0x80910000; DTB bootargs; PRId BMIPS5000; UART LSR=0x60."
                    : "piggy/arcs_cmdline at VA 0x80827804/0x80825628; PRId BMIPS5000 0x00025A11; SUN_TOP_CTRL chipid BCM7435 B0; UPG UART LSR=0x60 IIR=0x01; sticky MMIO 0x10000000; Config0/1/2; early BEV=0 vectors at 0x80000000/180/200 -> timer-ack ERET stub (dump starts at 0x80001000). CFE_EPTSEAL not set (no CFE entry)."
            };

            if (ident.Kind == LinuxImageKind.PaceHog)
            {
                report.StopReason = "Pace/Pimg Hog image: use --pace-hog (real Hog stub), not the extracted-kernel path";
                return report;
            }
            if (ident.Kind != LinuxImageKind.MipsRawKernel && ident.Kind != LinuxImageKind.Elf)
            {
                report.StopReason = "not a MIPS PX013 kernel dump/ELF: " + ident.Kind + " " + ident.Note;
                return report;
            }

            byte[] img = ident.Bytes;
            MipsCpuEmulator.Mips32Ext = true;
            CP0.HonorPageMask = !px022;
            MipsBus.NoCeHooks = true;
            var cp0 = new CP0();
            var bus = new MipsBus(cp0) { IsBigEndian = false };
            // 512MB at phys 0 matches this kernel's "Memory: 287652k/524288k".
            // 256-512MB is DRAM (bmem took 64-256MB). UART/chip-id are an
            // overlay so they do not steal that range. Independent DRAM at
            // 0x20000000 so the kernel's DRAM0 wraparound probe does not fire.
            // User PTEs still use PFNs at +512MB; MipsBus folds those back
            // onto DRAM0 (kseg0 memcpy already wrote the pages at phys 0).
            var ram = new RamDevice(0, 0x20000000);
            bus.AddDevice(ram);
            bus.AddDevice(new RamDevice(0x20000000, 0x20000000));
            bus.AddDevice(new RamDevice(0x90000000, 0x20000000));
            var mmio = new Bcm7xxxMmio(log, 0x10000000, 0x00800000) { LogCap = 200 };
            mmio.IrqLine = pending =>
            {
                cp0.SetExternalIrq(pending);
                // HOST-ASSISTED: this dump's L1 probe never unmasks IP2
                // (Status.IM stays 0x87 = SW0/SW1/timer). ttyS0 irq 67 is
                // a 16550 THRE line; without IM2 the FIFO stalls at 16 chars.
                if (pending) cp0.Status |= 1u << 10;
            };
            bus.AddOverlayDevice(mmio);

            if (ident.LoadPhys + (uint)img.Length > ram.Size)
            {
                report.StopReason = $"kernel {img.Length} bytes does not fit at phys 0x{ident.LoadPhys:X8}";
                return report;
            }
            ram.LoadData(ident.LoadPhys, img);
            if (px022)
                RdkVHandoff.InstallPx022GotTrampolines(ram, img);

            uint fwA2;
            uint px022DtbPhys = 0;
            if (px022)
            {
                uint dtbPhys = ident.EmbeddedDtbPhys != 0 ? ident.EmbeddedDtbPhys : Px022DtbPhys;
                uint dtbLen = ident.EmbeddedDtbLength != 0 ? ident.EmbeddedDtbLength : 25544;
                px022DtbPhys = dtbPhys;
                var dtbBuf = new byte[dtbLen + 1024];
                Buffer.BlockCopy(img, (int)dtbPhys, dtbBuf, 0, (int)dtbLen);
                string dtbCmd = cmdline;
                if (!RdkVHandoff.TryPatchFdtBootargs(dtbBuf, (int)dtbLen, dtbCmd)
                    && !RdkVHandoff.TryPatchDtbBootargsSubstring(dtbBuf, (int)dtbLen, dtbCmd))
                    throw new InvalidOperationException("embedded DTB bootargs patch failed");
                if (opt.Initrd != null && opt.Initrd.Length > 0)
                    RdkVHandoff.TryPatchFdtInitrd(dtbBuf, (int)dtbLen, opt.InitrdPhys, opt.Initrd.Length);
                RdkVHandoff.FdtFixHeaderChecksum(dtbBuf);
                int newTotal = (dtbBuf[4] << 24) | (dtbBuf[5] << 16) | (dtbBuf[6] << 8) | dtbBuf[7];
                if (newTotal < (int)dtbLen) newTotal = (int)dtbLen;
                var dtbOut = new byte[newTotal];
                Buffer.BlockCopy(dtbBuf, 0, dtbOut, 0, newTotal);
                ram.LoadData(dtbPhys, dtbOut);
                uint dtbKseg = 0x80000000u | dtbPhys;
                fwA2 = dtbKseg;
                RdkVHandoff.WritePx022BootParams(ram, dtbKseg);
                ram.Write32((Px022Gp & 0x1FFFFFFFu) + 0x10, dtbKseg);
                RdkVHandoff.WritePx022BmipsFwArgs(ram, dtbPhys);
                RdkVHandoff.WritePx022FirmwareGates(ram);
                log("HOST-ASSISTED BMIPS DT a0=0 a1=-1 a2_phys=0x" + dtbPhys.ToString("X8") + " va 0x"
                    + dtbKseg.ToString("X8") + " gp+0x10=FDT boot_params gates sync=1 bootargs: " + dtbCmd);
            }
            else
            {
                RdkVHandoff.WritePiggy(ram, cmdline);
                log("HOST-ASSISTED piggy cmdline: " + cmdline);
                fwA2 = 0x80000000u + 0x09F00000;
                ram.LoadData(0x09F00000, new byte[4096]);
            }

            if (opt.Initrd != null && opt.Initrd.Length > 0)
            {
                RdkVHandoff.WriteInitrd(ram, opt.Initrd, opt.InitrdPhys);
                log("HOST-ASSISTED initrd " + opt.Initrd.Length + " bytes phys 0x" + opt.InitrdPhys.ToString("X8") +
                    " va 0x" + (0x80000000u | (opt.InitrdPhys & 0x1FFFFFFFu)).ToString("X8"));
            }

            if (earlyVec)
            {
                RdkVHandoff.InstallEarlyVectors(ram);
                log("HOST-ASSISTED early vectors 0x80000000/180/200/380 -> 0x80000300 timer-ack ERET");
            }
            if (px022)
            {
                RdkVHandoff.PatchPx022EarlyHead(ram);
                RdkVHandoff.SeedPx022BootTlb(cp0);
                RdkVHandoff.SeedPx022FirmwareStack(ram, 0x80880000u);
                log("HOST-ASSISTED PX022 head patches; GOT trampolines ~0x807ac800; IRQ vec -> 0x80000FC0; boot TLB; ERET low-kseg fix");
            }

            mmio.Regs[0x404000] = 0x74350010u;
            mmio.Regs[0x404004] = 0x74350010u;

            // Config3.ULRI: Linux 3.3 BMIPS uses rdhwr $29 for TLS when this is set.
            CP0.SelRegs[16 * 8 + 3] = 0x00002000u;

            var cpu = new MipsCpuEmulator(bus, cp0);
            for (int r = 1; r < 32; r++) cpu.SetRegister(r, 0);
            uint entry = ident.EntryVa != 0 ? ident.EntryVa : RawTrampoline;
            if (px022)
            {
                uint earlySp = 0x80880000u;
                cpu.SetRegister(29, earlySp); // HOST-ASSISTED early stack in kseg0 DRAM
                cpu.SetRegister(28, Px022Gp); // HOST-ASSISTED $gp (CFE sets before kernel_entry)
            }
            cpu.SetRegister(MipsCpuEmulator.Register.PC, entry);
            if (px022)
            {
                cpu.SetRegister(4, 0); // a0 (BMIPS DTB boot)
                cpu.SetRegister(5, RdkVHandoff.BmipsDtbBootA1); // a1 = -1
                cpu.SetRegister(6, px022DtbPhys); // a2 = DTB physical
                cpu.SetRegister(7, 0); // a3
            }
            else
            {
                cpu.SetRegister(4, 0);
                cpu.SetRegister(5, 0);
                cpu.SetRegister(6, fwA2);
                cpu.SetRegister(7, 0);
            }
            cp0.Status = 0x10000000; // CU0, BEV=0
            cp0.PRId = HostPrid;
            cp0.WriteRegister(16, (cp0.ReadRegister(16) & ~0x7u) | 0x80000083u);
            CP0.SelRegs[16 * 8 + 1] = 0xBEA95480u;
            CP0.SelRegs[16 * 8 + 2] = 0x00000463u;
            ulong t0 = 0;
            mmio.Ticks27 = () => t0 + cp0.Ticks * 27UL / 202UL;
            RdkUartInput? hostUart = null;
            if (!string.IsNullOrEmpty(opt.UartIn) || opt.UartInteractive)
                hostUart = new RdkUartInput(mmio, opt.UartIn, opt.UartInteractive);

            report.StartPc = cpu.ProgramCounter;
            var pcHist = new Dictionary<uint, long>();
            var pcSamples = new System.Collections.Generic.List<uint>();
            string why = "max-steps";
            string firstExc = "";
            int uartSeen = 0;
            int earlyVecAssists = 0;
            int syscallCount = 0, tlbExcCount = 0, riCount = 0;
            uint lastUserPc = 0;
            var excHist = new Dictionary<uint, int>();
            var sysFirst = new List<string>();
            var sysLast = new List<string>();
            var userTrace = new List<string>();
            int userExc = 0;
            bool dumpedUserMap = false;
            string px022CopyDiag = "";
            bool px022LoggedJalCopy = false;
            long uartStopAfter = -1;
            var sw = Stopwatch.StartNew();
            const int batch = 2000;
            long steps = 0;
            int wallCap = opt.WallSeconds > 0 ? opt.WallSeconds : 180;
            TextWriter? oldOut = Console.Out;
            Console.SetOut(TextWriter.Null);
            MipsCpuEmulator.ExcHook = (code, epc, bad) =>
            {
                if (firstExc.Length == 0)
                    firstExc = $"code={code} epc=0x{epc:X8} badva=0x{bad:X8}";
                excHist.TryGetValue(code, out int en);
                excHist[code] = en + 1;
                if (epc < 0x80000000u)
                {
                    userExc++;
                    if (userTrace.Count < 48)
                        userTrace.Add($"exc c{code} epc=0x{epc:X8} bad=0x{bad:X8} t9=0x{cpu.GetRegister(25):X8} gp=0x{cpu.GetRegister(28):X8} ra=0x{cpu.GetRegister(31):X8}");
                }
                if (code == 8)
                {
                    syscallCount++;
                    string s = $"n={cpu.GetRegister(2)} a0=0x{cpu.GetRegister(4):X8} a1=0x{cpu.GetRegister(5):X8} a2=0x{cpu.GetRegister(6):X8} epc=0x{epc:X8}";
                    if (sysFirst.Count < 16) sysFirst.Add(s);
                    sysLast.Add(s);
                    if (sysLast.Count > 32) sysLast.RemoveAt(0);
                }
                else if (code == 1 || code == 2 || code == 3) tlbExcCount++;
                else if (code == 10) riCount++;
            };
            if (px022)
            {
                MipsBus.Px022IdentityTlbAssist = true;
                MipsBus.Px022EretLowKsegFix = true;
            }
            try
            {
                while (steps < opt.MaxSteps)
                {
                    int stepN = batch;
                    // Single-step userspace for PX013 ELF bring-up only; PX022 must stay batched
                    // or early bogus user TLB loops (e.g. EPC 0x3C000) consume the step budget.
                    if (!px022 && report.FirstUser.Length > 0 && userTrace.Count < 40)
                        stepN = 1;
                    try { cpu.Step(stepN); }
                    catch (AddressErrorException ex)
                    {
                        why = "unmapped " + ex.Message + $" pc=0x{cpu.ProgramCounter:X8}";
                        break;
                    }
                    catch (Exception ex)
                    {
                        why = $"host {ex.GetType().Name}: {ex.Message} pc=0x{cpu.ProgramCounter:X8}";
                        break;
                    }
                    steps += stepN;
                    uint pc = cpu.ProgramCounter;
                    if (px022 && !px022LoggedJalCopy && pc == 0x800356C8u)
                    {
                        px022LoggedJalCopy = true;
                        px022CopyDiag = "px022-jal-copy a0=0x" + cpu.GetRegister(4).ToString("X8")
                            + " a1=0x" + cpu.GetRegister(5).ToString("X8") + " a2=0x" + cpu.GetRegister(6).ToString("X8")
                            + " s2=0x" + cpu.GetRegister(18).ToString("X8") + " s3=0x" + cpu.GetRegister(19).ToString("X8")
                            + " s4=0x" + cpu.GetRegister(20).ToString("X8") + " steps=" + steps;
                    }
                    if (pc < 0x80000000u)
                    {
                        lastUserPc = pc;
                        if (report.FirstUser.Length == 0)
                        {
                            report.FirstUser = $"pc=0x{pc:X8} Status=0x{cp0.Status:X8} ra=0x{cpu.GetRegister(31):X8} t9=0x{cpu.GetRegister(25):X8} gp=0x{cpu.GetRegister(28):X8} sp=0x{cpu.GetRegister(29):X8} a0=0x{cpu.GetRegister(4):X8} v0=0x{cpu.GetRegister(2):X8}";
                            log("first-user " + report.FirstUser);
                        }
                        if (userTrace.Count < 40)
                            userTrace.Add($"pc=0x{pc:X8} gp=0x{cpu.GetRegister(28):X8} t9=0x{cpu.GetRegister(25):X8} ra=0x{cpu.GetRegister(31):X8} sp=0x{cpu.GetRegister(29):X8} a0=0x{cpu.GetRegister(4):X8}");
                        if (!dumpedUserMap && pc != 0x77DB0C00u)
                        {
                            dumpedUserMap = true;
                            var st = cp0.TryTranslate(0x77DB0C00u, out uint paddr);
                            uint word = 0, vec0 = 0, vec180 = 0;
                            uint wordOff = paddr >= 0x20000000u && paddr < 0x40000000u ? paddr - 0x20000000u : paddr;
                            try { word = ram.Read32(wordOff); } catch { }
                            try { vec0 = ram.Read32(0); vec180 = ram.Read32(0x180); } catch { }
                            string tlb = "";
                            if (cp0.TryPeekTlb(0x77DB0C00u, out int idx, out uint hi, out uint lo0, out uint lo1, out uint mask))
                                tlb = $" idx={idx} hi=0x{hi:X8} lo0=0x{lo0:X8} lo1=0x{lo1:X8} mask=0x{mask:X8}";
                            report.UserMap = $"va=0x77DB0C00 st={st} pa=0x{paddr:X8} word=0x{word:X8} (ld.so _start=0x03E0C825) vec0=0x{vec0:X8} vec180=0x{vec180:X8} EntryHi=0x{cp0.EntryHi:X8} Status=0x{cp0.Status:X8}{tlb}";
                        }
                    }
                    if (pcSamples.Count < 8 || (steps / batch) % 25 == 0)
                        pcSamples.Add(pc);
                    uint bucket = pc & ~0xFFu;
                    pcHist.TryGetValue(bucket, out long hn);
                    pcHist[bucket] = hn + 1;

                    if (mmio.UartOut.Length > uartSeen)
                    {
                        string add = mmio.UartOut.ToString(uartSeen, mmio.UartOut.Length - uartSeen);
                        uartSeen = mmio.UartOut.Length;
                        foreach (var line in add.Split('\n'))
                            if (line.Length > 0) log("UART| " + line.TrimEnd('\r'));
                        string uartAll = mmio.UartOut.ToString();
                        if (uartAll.IndexOf("Trying to unpack rootfs image as initramfs", StringComparison.Ordinal) >= 0)
                            report.SawInitramfs = true;
                        if (uartAll.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) >= 0
                            || (uartAll.IndexOf("BusyBox", StringComparison.Ordinal) >= 0
                                && uartAll.IndexOf("/ #", StringComparison.Ordinal) >= 0))
                            report.SawUserspace = true;
                        if (uartStopAfter < 0)
                        {
                            if (uartAll.IndexOf("Kernel panic", StringComparison.Ordinal) >= 0)
                            { why = "kernel panic (UART)"; uartStopAfter = steps + 20_000; }
                            else if (!string.IsNullOrEmpty(opt.UartIn)
                                     && uartAll.IndexOf("RX_WORKS", StringComparison.Ordinal) >= 0
                                     && uartAll.IndexOf("mips", StringComparison.OrdinalIgnoreCase) >= 0)
                            { why = "uart RX script done (UART)"; uartStopAfter = steps + 5_000_000; }
                            else if (uartAll.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) >= 0
                                     && hostUart == null)
                            { why = "userspace /init reached (UART)"; uartStopAfter = steps + 50_000_000; }
                            else if (uartAll.IndexOf("/ #", StringComparison.Ordinal) >= 0 && hostUart != null
                                     && (uartAll.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) >= 0
                                         || uartAll.IndexOf("BusyBox", StringComparison.Ordinal) >= 0))
                            { why = "userspace shell prompt (UART)"; uartStopAfter = steps + 120_000_000; }
                            else if (!string.IsNullOrEmpty(opt.UartIn)
                                     && uartAll.IndexOf("/ #", StringComparison.Ordinal) >= 0
                                     && uartAll.IndexOf("uname", StringComparison.OrdinalIgnoreCase) >= 0
                                     && uartAll.IndexOf("4.1.51", StringComparison.Ordinal) >= 0)
                            { why = "px022 uart-in script done (UART)"; uartStopAfter = steps + 5_000_000; }
                            else if (uartAll.IndexOf("No init found", StringComparison.Ordinal) >= 0)
                            { why = "No init found (UART)"; uartStopAfter = steps + 20_000; }
                            else if (uartAll.IndexOf("VFS: Cannot open root device", StringComparison.Ordinal) >= 0)
                            { why = "VFS: Cannot open root device (UART)"; uartStopAfter = steps + 20_000; }
                            else if (uartAll.IndexOf("Linux version 4.1.51", StringComparison.Ordinal) >= 0)
                            { why = "px022 kernel banner (UART)"; uartStopAfter = steps + 50_000_000; }
                            else if (opt.Initrd == null && uartAll.IndexOf("Freeing unused kernel memory", StringComparison.Ordinal) >= 0)
                            { why = "Freeing unused kernel memory (UART)"; uartStopAfter = steps + 500_000; }
                            else if (uartAll.IndexOf("No filesystem could mount root", StringComparison.Ordinal) >= 0)
                            { why = "No filesystem could mount root (UART)"; uartStopAfter = steps + 20_000; }
                        }
                    }
                    if (uartStopAfter >= 0 && steps >= uartStopAfter)
                        break;

                    if (hostUart != null)
                    {
                        hostUart.ArmAtPrompt(mmio.UartOut.ToString());
                        hostUart.Pump();
                    }

                    if ((cp0.Status & 2) != 0)
                    {
                        uint vec = cpu.ProgramCounter;
                        uint w0 = 0;
                        try { w0 = ram.Read32(vec & 0x1FFFFFFF); } catch { }
                        bool emptyVec = (w0 == 0 && RdkVHandoff.IsEmptyVectorPc(vec))
                            || (px022 && RdkVHandoff.IsPx022EarlyVectorPc(vec));
                        if (emptyVec)
                        {
                            // HOST-ASSISTED: dump has no vectors below 0x80001000.
                            // Ack CP0 timer and return so delay-loop / early IRQ
                            // does not sit on nops at the vector.
                            cp0.Compare = cp0.Count + 0x2710u;
                            cp0.Cause &= unchecked((uint)~(1 << 15));
                            cp0.Status &= unchecked((uint)~2);
                            cpu.SetRegister(MipsCpuEmulator.Register.PC, cp0.EPC);
                            earlyVecAssists++;
                            if (earlyVecAssists == 1)
                                log("HOST-ASSISTED empty-vector timer ack epc=0x" + cp0.EPC.ToString("X8"));
                            if (earlyVecAssists > 50_000)
                            {
                                why = $"empty-vector assist cap {firstExc} pc=0x{vec:X8} assists={earlyVecAssists}";
                                break;
                            }
                        }
                    }
                    if (excHist.TryGetValue(0, out int irqN) && irqN > 250_000)
                    {
                        why = "irq-storm c0=" + irqN;
                        break;
                    }
                    if (sw.Elapsed.TotalSeconds > wallCap)
                    {
                        why = "wall-time cap " + wallCap + "s";
                        break;
                    }
                }
            }
            finally
            {
                if (px022)
                {
                    MipsBus.Px022IdentityTlbAssist = false;
                    MipsBus.Px022EretLowKsegFix = false;
                }
                MipsCpuEmulator.ExcHook = null;
                Console.SetOut(oldOut);
            }

            report.Steps = steps;
            report.EndPc = cpu.ProgramCounter;
            report.Uart = mmio.UartOut.ToString();
            report.FirstExc = firstExc;
            report.PcSamples = pcSamples.ToArray();
            report.EarlyVecAssists = earlyVecAssists;
            report.SyscallCount = syscallCount;
            report.TlbExcCount = tlbExcCount;
            report.RiCount = riCount;
            report.LastUserPc = lastUserPc;
            report.UserExcCount = userExc;
            if (userTrace.Count > 0)
                report.UserTrace = string.Join(" | ", userTrace);
            report.EndStatus = cp0.Status;
            report.EndCause = cp0.Cause;
            report.EndEpc = cp0.EPC;
            report.EndBadVa = cp0.BadVAddr;
            if (sysFirst.Count > 0 || sysLast.Count > 0)
                report.SyscallLog = "first[" + string.Join(" | ", sysFirst) + "] last[" + string.Join(" | ", sysLast) + "]";
            if (excHist.Count > 0)
            {
                var eh = new StringBuilder();
                foreach (var kv in excHist)
                    eh.Append(" c").Append(kv.Key).Append('=').Append(kv.Value);
                report.ExcHist = eh.ToString().Trim();
            }
            if (report.Uart.IndexOf("Trying to unpack rootfs image as initramfs", StringComparison.Ordinal) >= 0)
                report.SawInitramfs = true;
            if (report.Uart.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) >= 0)
                report.SawUserspace = true;
            report.StopReason = why + $" steps={steps} start=0x{report.StartPc:X8} end=0x{report.EndPc:X8} assists={earlyVecAssists} syscalls={syscallCount} tlb={tlbExcCount} ri={riCount} userexc={userExc} userpc=0x{lastUserPc:X8} Status=0x{cp0.Status:X8} Cause=0x{cp0.Cause:X8} EPC=0x{cp0.EPC:X8} BadVA=0x{cp0.BadVAddr:X8}";
            log(report.StopReason);
            if (report.FirstUser.Length > 0) log("first-user " + report.FirstUser);
            if (report.UserMap.Length > 0) log("user-map " + report.UserMap);
            if (report.UserTrace.Length > 0) log("user-trace " + report.UserTrace);
            if (report.ExcHist.Length > 0) log("exc-hist " + report.ExcHist);
            if (px022CopyDiag.Length > 0) log(px022CopyDiag);
            if (report.SyscallLog.Length > 0) log("syscalls " + report.SyscallLog);
            if (report.Uart.Length > 0) log("UART-ALL<<" + report.Uart.Replace("\r", "") + ">>");
            report.IrqMmio = mmio.DumpIrqMmio();
            if (report.IrqMmio.Length > 0) log("irq-mmio" + report.IrqMmio);
            log(mmio.DumpUartWriteSummary());
            log(mmio.DumpTopWrites());
            if (px022)
            {
                report.PrintkRam = RdkVHandoff.ScanPrintkLines(ram);
                log("printk-ram " + (report.PrintkRam.Length > 0 ? report.PrintkRam : "(no Linux version string in DRAM)"));
            }
            if (firstExc.Length > 0) log("first-exc " + firstExc);
            return report;
        }

        public static int RunCli(string image, int maxSteps, string logPath) =>
            RunCli(new[] { image, maxSteps.ToString(), logPath });

        public static int RunCli(string[] args)
        {
            var opt = new RdkVBootOptions();
            string image = "";
            string logPath = "";
            string? initrdPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (a == "--initrd" && i + 1 < args.Length) { initrdPath = args[++i]; continue; }
                if (a == "--uart-in" && i + 1 < args.Length) { opt.UartIn = args[++i]; continue; }
                if (a == "--uart-interactive") { opt.UartInteractive = true; continue; }
                if (a == "--cmdline" && i + 1 < args.Length) { opt.Cmdline = args[++i]; continue; }
                if ((a == "--steps" || a == "--max-steps") && i + 1 < args.Length)
                { int.TryParse(args[++i], out opt.MaxSteps); continue; }
                if ((a == "--log" || a == "--logfile") && i + 1 < args.Length) { logPath = args[++i]; continue; }
                if (a.StartsWith("-", StringComparison.Ordinal)) continue;
                if (image.Length == 0) { image = a; continue; }
                if (int.TryParse(a, out int st) && opt.MaxSteps == DefaultMaxSteps) { opt.MaxSteps = st; continue; }
                if (logPath.Length == 0) logPath = a;
            }
            if (image.Length == 0) throw new ArgumentException("--rdk-v-boot needs an image path");
            if (logPath.Length == 0)
                logPath = Path.Combine(Path.GetDirectoryName(image) ?? ".", "rdk-v-boot.log");
            if (string.IsNullOrEmpty(initrdPath))
                initrdPath = FindPx013Initrd();
            if (!string.IsNullOrEmpty(initrdPath))
            {
                if (!File.Exists(initrdPath)) throw new FileNotFoundException("initrd not found", initrdPath);
                opt.Initrd = LinuxImage.LoadFile(initrdPath);
                if (opt.MaxSteps == DefaultMaxSteps) opt.MaxSteps = InitrdMaxSteps;
                if (opt.WallSeconds < 600) opt.WallSeconds = 600;
            }
            using var lw = new StreamWriter(logPath, false) { AutoFlush = true };
            void Log(string s) => lw.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");
            Log($"RDK-V boot image={image} maxSteps={opt.MaxSteps} initrd={initrdPath ?? "(none)"}");
            var r = RunFile(image, opt, Log);
            Log($"kind={r.Kind} version={r.Version}");
            Log($"note={r.Note}");
            Log($"cmdline={r.Cmdline}");
            Log($"HOST-ASSISTED {r.HostAssisted}");
            Log($"STOP {r.StopReason}");
            if (r.PcSamples.Length > 0)
            {
                var sb = new StringBuilder("pc-samples");
                foreach (var p in r.PcSamples) sb.Append(" 0x").Append(p.ToString("X8"));
                Log(sb.ToString());
            }
            return 0;
        }
    }
}
