using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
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
        public bool GuestVideoWrote;
        public long FbWriteBytes;
        public string FbFramePath = "";
        public string FbNote = "";
        public bool SawSquashfsRoot;
        public string RootfsMilestone = "";
    }

    // PX013AN (Pace Xi3, BCM7435 BMIPS) real kernel dump boot.
    // Hog/PX022AN Pace-Pimg images go through PaceHogSession.
    public static class RdkVBootSession
    {
        static int _stopRequested;

        public static void RequestStop() => Interlocked.Exchange(ref _stopRequested, 1);

        public static void ClearStopRequest() => Interlocked.Exchange(ref _stopRequested, 0);

        static bool HostStopRequested(RdkVBootOptions opt) =>
            Volatile.Read(ref _stopRequested) != 0 || opt.ShouldStop != null && opt.ShouldStop();

        public const uint HostPrid = 0x00025A11; // HOST-ASSISTED BMIPS5000
        public const uint KernelEntry = 0x806608C0;
        public const uint RawTrampoline = 0x80001400;
        public const int DefaultMaxSteps = 2_000_000;
        public const int InitrdMaxSteps = 800_000_000;

        public static string FindPx013Kernel() => RdkPx013Assets.FindPx013Kernel();

        public static string FindPx013Initrd() => RdkPx013Assets.FindPx013Initrd();

        public static string FindPx013Rootfs() => RdkPx013Assets.FindPx013Rootfs();

        /// <summary>Last gated rootfs run: CMD_START writes observed on BCHP_NAND (diagnostic).</summary>
        public static int LastRootfsNandCmdCount;

        /// <summary>Last gated rootfs run: FLASH_DMA_CTRL runs at BCHP 0x0041D000 (diagnostic).</summary>
        public static int LastRootfsFlashDmaRuns;

        /// <summary>Last gated rootfs run: maximum CMD_ADDRESS byte offset (diagnostic).</summary>
        public static long LastRootfsMaxCmdByteOffset;

        /// <summary>Last gated rootfs run: highest flash linear offset copied via flash-DMA.</summary>
        public static long LastRootfsMaxFlashDmaByteOffset;

        /// <summary>Last gated rootfs run: NAND FC/DMA touched the rootfs partition window.</summary>
        public static bool LastRootfsTouchedRegion;

        /// <summary>Last gated rootfs run: flash linear address of the most recent DMA descriptor.</summary>
        public static long LastRootfsLastDmaFlashAddr;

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
            ClearStopRequest();
            RdkFramebuffer.ResetLive();
            var ident = LinuxImage.Identify(data);
            byte[]? initrdBlob = opt.Initrd;
            if (initrdBlob != null && initrdBlob.Length > 0)
            {
                if (opt.FbGuestSplash && opt.SplashBgra != null)
                {
                    initrdBlob = RdkInitrdCpioPatch.InjectFbSplash(initrdBlob, opt.SplashBgra, out string splashNote);
                    opt.FbCountFromBoot = true;
                    log("initrd splash patch: " + splashNote + " bytes=" + initrdBlob.Length);
                }
                else if (opt.FbCountFromBoot && !opt.FbMemTest)
                {
                    initrdBlob = RdkInitrdCpioPatch.InjectFbMemTest(initrdBlob, out string memNote);
                    log("initrd fbmemtest patch: " + memNote);
                }
            }
            if (opt.RootfsBoot && !opt.FbGuestSplash && !opt.FbMemTest && !opt.FbCountFromBoot)
                initrdBlob = opt.Initrd;
            if (opt.RootfsBoot)
                opt.Cmdline = RdkPx013Rootfs.ComposeCmdline(opt.Cmdline);
            if (opt.FbGuestSplash || opt.FbCountFromBoot || opt.FbMemTest)
                opt.Cmdline = RdkPx013Cmdline.ForFramebufferGuest(opt.Cmdline);
            string cmdline = RdkVHandoff.ComposeCmdline(opt.Cmdline, initrdBlob, opt.InitrdPhys);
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
                InitrdLength = initrdBlob != null ? initrdBlob.Length : 0,
                HostAssisted = "piggy/arcs_cmdline at VA 0x80827804/0x80825628; PRId BMIPS5000 0x00025A11; SUN_TOP_CTRL chipid BCM7435 B0; UPG UART LSR=0x60 IIR=0x01; sticky MMIO 0x10000000; Config0/1/2; early BEV=0 vectors at 0x80000000/180/200 -> timer-ack ERET stub (dump starts at 0x80001000). CFE_EPTSEAL not set (no CFE entry)."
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
            CP0.HonorPageMask = true;
            MipsBus.NoCeHooks = true;
            var cp0 = new CP0();
            var bus = new MipsBus(cp0) { IsBigEndian = false, Px013RootfsBootAssist = opt.RootfsBoot };
            // 512MB at phys 0 matches this kernel's "Memory: 287652k/524288k".
            // 256-512MB is DRAM (bmem took 64-256MB). UART/chip-id are an
            // overlay so they do not steal that range. Independent DRAM at
            // 0x20000000 so the kernel's DRAM0 wraparound probe does not fire.
            // User PTEs still use PFNs at +512MB; MipsBus folds those back
            // onto DRAM0 (kseg0 memcpy already wrote the pages at phys 0).
            var ramWrap = new RdkRamWithFramebuffer(0, 0x20000000);
            var ram = ramWrap.Inner;
            var fbDev = ramWrap.Framebuffer;
            bus.AddDevice(ramWrap);
            bus.AddDevice(new RamDevice(0x20000000, 0x20000000));
            bus.AddDevice(new RamDevice(0x90000000, 0x20000000));
            fbDev.Clear();
            if (opt.FbCountFromBoot)
                fbDev.SetCounting(true);
            log("framebuffer BGRA32 " + fbDev.Width + "x" + fbDev.Height + " phys 0x" + fbDev.Phys.ToString("X8") +
                " kseg0 0x" + (0x80000000u | fbDev.Phys).ToString("X8"));
            var mmio = new Bcm7xxxMmio(log, 0x10000000, 0x00800000)
            {
                LogCap = 200,
                FramebufferPhys = fbDev.Phys,
                TraceEbiRegs = opt.RootfsBoot && string.Equals(
                    Environment.GetEnvironmentVariable("RDK_PX013_EBI_TRACE"), "1", StringComparison.Ordinal)
            };
            RdkBrcmStbNand? rootfsNand = null;
            RdkBrcmStbNandFlashDma? rootfsFlashDma = null;
            if (opt.RootfsBoot)
            {
                string rootfsPath = opt.RootfsPath ?? FindPx013Rootfs();
                if (string.IsNullOrEmpty(rootfsPath) || !File.Exists(rootfsPath))
                {
                    report.StopReason = "rootfs image not found (set RDK_PX013_ROOTFS)";
                    return report;
                }
                // Linux late_initcall scans BCHP at 0x0041A800 (EBI) and 0x0041C818 (CS_NAND_SELECT).
                // The same blocks appear to the guest as MMIO+0x41A800 under 0x10000000; delegate there.
                // HIF_INTR2 (0x0041B000) raises NAND_CTLRDY on BRCM_IRQ_HIF (25) when commands complete.
                var ebi = new RdkBcm7435Ebi();
                var hifIntr2 = new RdkBcm7435HifIntr2(
                    irq => mmio.PulseLinuxIrq(irq),
                    linuxIrq: 25,
                    irqLevelChanged: () => mmio.ReconcileLinuxIrq(),
                    clearLinuxHwIrq: irq => mmio.ClearLinuxHwIrq(irq));
                bus.AddOverlayDevice(ebi);
                bus.AddOverlayDevice(hifIntr2);
                byte[] nandImg = RdkBrcmStbNand.LoadFlashImage(rootfsPath);
                var nand = new RdkBrcmStbNand(nandImg, start: RdkBrcmStbNand.DefaultStart, hifIntr2);
                nand.SetIrqLine(25);
                var nandDma = new RdkBrcmStbNandFlashDma(nand, bus, hifIntr2, ram);
                bus.AddOverlayDevice(nand);
                bus.AddOverlayDevice(nandDma);
                mmio.EbiWindow = ebi;
                mmio.HifIntr2 = hifIntr2;
                mmio.StbNand = nand;
                mmio.StbNandDma = nandDma;
                nand.AttachFlashDma(nandDma);
                rootfsNand = nand;
                rootfsFlashDma = nandDma;
                log("NAND rootfs backing " + rootfsPath + " flash=" + nandImg.Length + " bytes");
            }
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

            // HOST-ASSISTED piggy/arcs_cmdline. This kernel copies 0x80827804 into
            // arcs_cmdline even when CFE_EPTSEAL is unset (printk still says
            // "No CFE vars or piggy cmdline" if ARCS argc is 0).
            RdkVHandoff.WritePiggy(ram, cmdline);
            log("HOST-ASSISTED piggy cmdline: " + cmdline);

            if (initrdBlob != null && initrdBlob.Length > 0)
            {
                RdkVHandoff.WriteInitrd(ram, initrdBlob, opt.InitrdPhys);
                log("HOST-ASSISTED initrd " + initrdBlob.Length + " bytes phys 0x" + opt.InitrdPhys.ToString("X8") +
                    " va 0x" + (0x80000000u | (opt.InitrdPhys & 0x1FFFFFFFu)).ToString("X8"));
            }

            if (opt.EarlyVectors)
            {
                RdkVHandoff.InstallEarlyVectors(ram);
                log("HOST-ASSISTED early vectors 0x80000000/180/200/380 -> 0x80000300 timer-ack ERET");
            }

            // HOST-ASSISTED zero board-info (CFE a2). Same contract as PaceHogSession.
            const uint boardPhys = 0x09F00000;
            ram.LoadData(boardPhys, new byte[4096]);

            mmio.Regs[0x404000] = 0x74350010u;
            mmio.Regs[0x404004] = 0x74350010u;

            // Config3.ULRI: Linux 3.3 BMIPS uses rdhwr $29 for TLS when this is set.
            CP0.SelRegs[16 * 8 + 3] = 0x00002000u;

            var cpu = new MipsCpuEmulator(bus, cp0);
            for (int r = 1; r < 32; r++) cpu.SetRegister(r, 0);
            uint entry = ident.EntryVa != 0 ? ident.EntryVa : RawTrampoline;
            cpu.SetRegister(MipsCpuEmulator.Register.PC, entry);
            cpu.SetRegister(6, 0x80000000u + boardPhys); // a2
            cp0.Status = 0x10000000; // CU0, BEV=0
            cp0.PRId = HostPrid;
            cp0.WriteRegister(16, (cp0.ReadRegister(16) & ~0x7u) | 0x80000083u);
            CP0.SelRegs[16 * 8 + 1] = 0xBEA95480u;
            CP0.SelRegs[16 * 8 + 2] = 0x00000463u;
            ulong t0 = 0;
            mmio.Ticks27 = () => t0 + cp0.Ticks * 27UL / 202UL;
            string? uartScript = opt.UartIn;
            if (opt.FbMemTest)
            {
                string fbCmd = RdkFbUartScript.DefaultMemFill;
                uartScript = string.IsNullOrEmpty(uartScript) ? fbCmd : uartScript + "\n" + fbCmd;
            }
            RdkUartInput? hostUart = null;
            bool deferUartScript = !string.IsNullOrEmpty(uartScript) && !opt.UartInteractive;
            if (opt.UartInteractive)
                hostUart = new RdkUartInput(mmio, uartScript, true);
            long uartScriptPromptAt = -1;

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
            try
            {
                while (steps < opt.MaxSteps)
                {
                    int stepN = batch;
                    // Single-step only once userspace is already running, so
                    // kernel_execve / ELF load after "Freeing unused" stays batched.
                    if (report.FirstUser.Length > 0 && userTrace.Count < 40)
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
                        if (uartAll.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) >= 0)
                            report.SawUserspace = true;
                        if (uartStopAfter < 0)
                        {
                            if (uartAll.IndexOf("Kernel panic", StringComparison.Ordinal) >= 0
                                && (!opt.FbMemTest || hostUart != null && hostUart.IsArmed && fbDev.WriteBytes >= 35_000))
                            { why = "kernel panic (UART)"; uartStopAfter = steps + 20_000; }
                            else if ((opt.FbMemTest || opt.FbCountFromBoot)
                                     && (uartAll.IndexOf("PX013_FB_DONE", StringComparison.Ordinal) >= 0
                                         || uartAll.IndexOf("PX013_FB_SPLASH_DONE", StringComparison.Ordinal) >= 0
                                         || uartAll.IndexOf("PX013_FB_OK", StringComparison.Ordinal) >= 0))
                            { why = opt.FbGuestSplash ? "framebuffer splash done (UART)" : "framebuffer memtest done (UART)"; uartStopAfter = steps + 2_000_000; }
                            else if (opt.FbMemTest && hostUart != null && hostUart.IsArmed
                                     && fbDev.GuestVideoWrote && fbDev.WriteBytes >= 35_000)
                            { why = "framebuffer guest write (UART)"; uartStopAfter = steps + 2_000_000; }
                            else if (!string.IsNullOrEmpty(opt.UartIn)
                                     && uartAll.IndexOf("RX_WORKS", StringComparison.Ordinal) >= 0
                                     && uartAll.IndexOf("mips", StringComparison.OrdinalIgnoreCase) >= 0)
                            { why = "uart RX script done (UART)"; uartStopAfter = steps + 5_000_000; }
                            else if (uartAll.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) >= 0
                                     && !opt.FbMemTest && !opt.FbCountFromBoot)
                            {
                                why = hostUart == null
                                    ? "userspace /init reached (UART)"
                                    : "userspace /init reached uart script (UART)";
                                uartStopAfter = steps + 50_000_000;
                            }
                            else if ((opt.FbMemTest || opt.FbCountFromBoot) && !opt.FbGuestSplash
                                     && uartAll.IndexOf("PX013AN RDK-V USERSPACE", StringComparison.Ordinal) >= 0)
                            {
                                why = opt.FbMemTest ? "fb memtest userspace window (UART)" : "fb initrd memtest window (UART)";
                                uartStopAfter = steps + 120_000_000;
                            }
                            else if (uartAll.IndexOf("No init found", StringComparison.Ordinal) >= 0)
                            { why = "No init found (UART)"; uartStopAfter = steps + 20_000; }
                            else if (uartAll.IndexOf("VFS: Cannot open root device", StringComparison.Ordinal) >= 0)
                            { why = "VFS: Cannot open root device (UART)"; uartStopAfter = steps + 20_000; }
                            else if (opt.Initrd == null && uartAll.IndexOf("Freeing unused kernel memory", StringComparison.Ordinal) >= 0)
                            { why = "Freeing unused kernel memory (UART)"; uartStopAfter = steps + 500_000; }
                            else if (uartAll.IndexOf("No filesystem could mount root", StringComparison.Ordinal) >= 0)
                            { why = "No filesystem could mount root (UART)"; uartStopAfter = steps + 20_000; }
                            else if (opt.RootfsBoot
                                     && uartAll.IndexOf("VFS: Mounted root (squashfs", StringComparison.Ordinal) >= 0)
                            {
                                report.SawSquashfsRoot = true;
                                report.RootfsMilestone = "VFS squashfs root mounted";
                                why = "squashfs root mounted (UART)";
                                uartStopAfter = steps + 120_000_000;
                            }
                            else if (opt.RootfsBoot
                                     && uartAll.IndexOf("VFS: Cannot open root device", StringComparison.Ordinal) >= 0)
                            {
                                int idx = uartAll.IndexOf("VFS: Cannot open root device", StringComparison.Ordinal);
                                int lineEnd = uartAll.IndexOf('\n', idx);
                                report.RootfsMilestone = lineEnd > idx
                                    ? uartAll.Substring(idx, Math.Min(120, lineEnd - idx)).Trim()
                                    : "VFS cannot open root device";
                                why = "VFS: Cannot open root device (UART)";
                                uartStopAfter = steps + 30_000_000;
                            }
                            else if (opt.RootfsBoot
                                     && uartAll.IndexOf("Kernel panic - not syncing: VFS", StringComparison.Ordinal) >= 0)
                            {
                                report.RootfsMilestone = "kernel VFS panic";
                                why = "kernel VFS panic (UART)";
                                uartStopAfter = steps + 10_000_000;
                            }
                            else if (opt.RootfsBoot
                                     && uartAll.IndexOf("Creating ", StringComparison.Ordinal) >= 0
                                     && uartAll.IndexOf("MTD partitions", StringComparison.Ordinal) >= 0)
                            {
                                report.RootfsMilestone = "MTD partitions created";
                                uartStopAfter = steps + 300_000_000L;
                            }
                        }
                    }
                    if (uartStopAfter >= 0 && steps >= uartStopAfter)
                        break;

                    if (deferUartScript && hostUart == null && !string.IsNullOrEmpty(uartScript))
                    {
                        string uartNow = mmio.UartOut.ToString();
                        if (RdkUartInput.SawShellPromptLine(uartNow))
                        {
                            if (uartScriptPromptAt < 0)
                                uartScriptPromptAt = steps;
                            if (steps - uartScriptPromptAt >= RdkUartInput.PromptSettleSteps)
                            {
                                hostUart = new RdkUartInput(mmio, uartScript, false);
                                hostUart.ForceArm(steps);
                                deferUartScript = false;
                            }
                        }
                    }
                    if (hostUart != null)
                    {
                        if (!hostUart.IsArmed)
                            hostUart.ArmAtPrompt(mmio.UartOut.ToString(), steps);
                        hostUart.Pump(steps);
                    }

                    if ((cp0.Status & 2) != 0)
                    {
                        uint vec = cpu.ProgramCounter;
                        uint w0 = 0;
                        try { w0 = ram.Read32(vec & 0x1FFFFFFF); } catch { }
                        bool emptyVec = w0 == 0 && RdkVHandoff.IsEmptyVectorPc(vec);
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
                    int irqCap = opt.RootfsBoot ? 25_000_000
                        : opt.FbMemTest && hostUart != null && hostUart.IsArmed ? 2_500_000 : 250_000;
                    if (excHist.TryGetValue(0, out int irqN) && irqN > irqCap)
                    {
                        why = "irq-storm c0=" + irqN;
                        break;
                    }
                    if (sw.Elapsed.TotalSeconds > wallCap)
                    {
                        why = "wall-time cap " + wallCap + "s";
                        break;
                    }
                    if (HostStopRequested(opt))
                    {
                        why = "host stop";
                        break;
                    }
                }
            }
            finally
            {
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
            if (report.Uart.IndexOf("VFS: Mounted root (squashfs", StringComparison.Ordinal) >= 0)
                report.SawSquashfsRoot = true;
            LastRootfsNandCmdCount = rootfsNand?.CmdStartCount ?? 0;
            LastRootfsFlashDmaRuns = rootfsFlashDma?.CtrlRunCount ?? 0;
            LastRootfsMaxCmdByteOffset = rootfsNand?.MaxCmdByteOffset ?? 0;
            LastRootfsMaxFlashDmaByteOffset = rootfsFlashDma?.MaxFlashDmaByteOffset ?? 0;
            LastRootfsTouchedRegion = rootfsNand?.TouchedRootfsRegion ?? false;
            LastRootfsLastDmaFlashAddr = rootfsFlashDma?.LastFlashAddr ?? 0;
            report.StopReason = why + $" steps={steps} start=0x{report.StartPc:X8} end=0x{report.EndPc:X8} assists={earlyVecAssists} syscalls={syscallCount} tlb={tlbExcCount} ri={riCount} userexc={userExc} userpc=0x{lastUserPc:X8} Status=0x{cp0.Status:X8} Cause=0x{cp0.Cause:X8} EPC=0x{cp0.EPC:X8} BadVA=0x{cp0.BadVAddr:X8}";
            log(report.StopReason);
            if (report.FirstUser.Length > 0) log("first-user " + report.FirstUser);
            if (report.UserMap.Length > 0) log("user-map " + report.UserMap);
            if (report.UserTrace.Length > 0) log("user-trace " + report.UserTrace);
            if (report.ExcHist.Length > 0) log("exc-hist " + report.ExcHist);
            if (report.SyscallLog.Length > 0) log("syscalls " + report.SyscallLog);
            if (report.Uart.Length > 0) log("UART-ALL<<" + report.Uart.Replace("\r", "") + ">>");
            report.IrqMmio = mmio.DumpIrqMmio();
            if (report.IrqMmio.Length > 0) log("irq-mmio" + report.IrqMmio);
            report.GuestVideoWrote = fbDev.GuestVideoWrote;
            report.FbWriteBytes = fbDev.WriteBytes;
            fbDev.RaiseFrameReady();
            if (fbDev.GuestVideoWrote)
            {
                report.FbNote = "nonblack-samples=" + fbDev.CountNonBlackPixels();
                if (!string.IsNullOrEmpty(opt.FbOut) || opt.FbMemTest || opt.FbGuestSplash)
                {
                    string path = fbDev.TrySavePng(opt.FbOut);
                    if (path.StartsWith("save-failed:", StringComparison.Ordinal))
                        report.FbNote += " " + path;
                    else
                    {
                        report.FbFramePath = path;
                        log("fb-png " + path + " writes=" + fbDev.WriteBytes + " " + report.FbNote);
                    }
                }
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
                if (a == "--fb-test" || a == "--fb-mem-test") { opt.FbMemTest = true; continue; }
                if (a == "--fb-out" && i + 1 < args.Length) { opt.FbOut = args[++i]; opt.FbMemTest = true; continue; }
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
