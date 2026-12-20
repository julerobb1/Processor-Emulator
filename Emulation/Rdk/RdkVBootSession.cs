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
    }

    // PX013AN (Pace Xi3, BCM7435 BMIPS) real kernel dump boot.
    // Hog/PX022AN Pace-Pimg images go through PaceHogSession.
    //
    // Carl: CFE_EPTSEAL is a wax stamp. I brought sealing wax. And a chicken.
    // The chicken is the notary.
    // Me: CFE_EPTSEAL is 0x43464531. There is no CFE entry. The chicken is
    // not licensed in this county. We write piggy/arcs_cmdline and Linux
    // copies it. Put the chicken down.
    // Carl: *does not put the chicken down*
    // The chicken: *is not a bootloader*
    public static class RdkVBootSession
    {
        public const uint HostPrid = 0x00025A11; // HOST-ASSISTED BMIPS5000
        public const uint KernelEntry = 0x806608C0;
        public const uint RawTrampoline = 0x80001400;
        public const int DefaultMaxSteps = 2_000_000;

        public static string FindPx013Kernel()
        {
            string? env = Environment.GetEnvironmentVariable("RDK_PX013_KERNEL");
            var cand = new System.Collections.Generic.List<string>();
            if (!string.IsNullOrEmpty(env)) cand.Add(env);
            cand.Add(Path.Combine("testdata", "px013-kernel.bin"));
            cand.Add(Path.Combine("testdata", "px013-kernel.bin.gz"));
            cand.Add("/tmp/px013-kernel.bin");
            string root = AppDomain.CurrentDomain.BaseDirectory;
            cand.Add(Path.Combine(root, "testdata", "px013-kernel.bin"));
            cand.Add(Path.Combine(root, "testdata", "px013-kernel.bin.gz"));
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
            string cmdline = RdkVHandoff.ComposeCmdline(opt.Cmdline, opt.Initrd, opt.InitrdPhys);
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
            var bus = new MipsBus(cp0) { IsBigEndian = false };
            var ram = new RamDevice(0, 0x10000000);
            bus.AddDevice(ram);
            bus.AddDevice(new RamDevice(0x20000000, 0x10000000));
            bus.AddDevice(new RamDevice(0x90000000, 0x20000000));
            var mmio = new Bcm7xxxMmio(log) { LogCap = 200 };
            bus.AddDevice(mmio);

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

            if (opt.Initrd != null && opt.Initrd.Length > 0)
            {
                RdkVHandoff.WriteInitrd(ram, opt.Initrd, opt.InitrdPhys);
                log("HOST-ASSISTED initrd " + opt.Initrd.Length + " bytes phys 0x" + opt.InitrdPhys.ToString("X8") +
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

            report.StartPc = cpu.ProgramCounter;
            var pcHist = new Dictionary<uint, long>();
            var pcSamples = new System.Collections.Generic.List<uint>();
            string why = "max-steps";
            string firstExc = "";
            int uartSeen = 0;
            int earlyVecAssists = 0;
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
            };
            try
            {
                while (steps < opt.MaxSteps)
                {
                    try { cpu.Step(batch); }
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
                    steps += batch;
                    uint pc = cpu.ProgramCounter;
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
                        if (uartStopAfter < 0)
                        {
                            if (uartAll.IndexOf("Kernel panic", StringComparison.Ordinal) >= 0)
                            { why = "kernel panic (UART)"; uartStopAfter = steps + 20_000; }
                            else if (uartAll.IndexOf("VFS: Cannot open root device", StringComparison.Ordinal) >= 0)
                            { why = "VFS: Cannot open root device (UART)"; uartStopAfter = steps + 20_000; }
                            else if (uartAll.IndexOf("Freeing unused kernel memory", StringComparison.Ordinal) >= 0)
                            { why = "Freeing unused kernel memory (UART)"; uartStopAfter = steps + 20_000; }
                            else if (uartAll.IndexOf("No filesystem could mount root", StringComparison.Ordinal) >= 0)
                            { why = "No filesystem could mount root (UART)"; uartStopAfter = steps + 20_000; }
                        }
                    }
                    if (uartStopAfter >= 0 && steps >= uartStopAfter)
                        break;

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
                            // Carl booked a kazoo orchestra into the empty vector so
                            // every IRQ would be a polka. The union rate for kazoos
                            // is one BogoMIPS per toot. We ack Compare and eret.
                            // The kazoos can wait in the parking garage.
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
                    if (sw.Elapsed.TotalSeconds > wallCap)
                    {
                        why = "wall-time cap " + wallCap + "s";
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
            report.StopReason = why + $" steps={steps} start=0x{report.StartPc:X8} end=0x{report.EndPc:X8} assists={earlyVecAssists}";
            log(report.StopReason);
            if (report.Uart.Length > 0) log("UART-ALL<<" + report.Uart.Replace("\r", "") + ">>");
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
            if (!string.IsNullOrEmpty(initrdPath))
            {
                if (!File.Exists(initrdPath)) throw new FileNotFoundException("initrd not found", initrdPath);
                opt.Initrd = LinuxImage.LoadFile(initrdPath);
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
