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
    }

    // PX013AN (Pace Xi3, BCM7435 BMIPS) real kernel dump boot.
    // Hog/PX022AN Pace-Pimg images go through PaceHogSession.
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
            cand.Add("/home/ubuntu/.cursor/projects/workspace/uploads/px013-kernel.bin_909a.gz");
            string root = AppDomain.CurrentDomain.BaseDirectory;
            cand.Add(Path.Combine(root, "testdata", "px013-kernel.bin"));
            cand.Add(Path.Combine(root, "testdata", "px013-kernel.bin.gz"));
            foreach (var p in cand)
                if (!string.IsNullOrEmpty(p) && File.Exists(p)) return p;
            return "";
        }

        public static RdkBootReport RunFile(string path, int maxSteps = DefaultMaxSteps, Action<string>? log = null)
        {
            byte[] data = LinuxImage.LoadFile(path);
            return Run(data, path, maxSteps, log);
        }

        public static RdkBootReport Run(byte[] data, string name, int maxSteps = DefaultMaxSteps, Action<string>? log = null)
        {
            log ??= (_ => { });
            var ident = LinuxImage.Identify(data);
            var report = new RdkBootReport
            {
                Image = name,
                Kind = ident.Kind.ToString(),
                Version = ident.Version,
                Note = ident.Note,
                LoadPhys = ident.LoadPhys,
                EntryVa = ident.EntryVa,
                HostAssisted = "CFE a0=a1=a3=0 a2=zero board-info @0x89F00000; PRId BMIPS5000 0x00025A11; SUN_TOP_CTRL chipid BCM7435 B0; UPG UART LSR=0x60; sticky MMIO 0x10000000; Config0/1/2. Dump has no Hog cmdline (empty bootargs). SMP will try CPU1; this session is one core."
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
            var sw = Stopwatch.StartNew();
            const int batch = 2000;
            long steps = 0;
            TextWriter? oldOut = Console.Out;
            Console.SetOut(TextWriter.Null);
            MipsCpuEmulator.ExcHook = (code, epc, bad) =>
            {
                if (firstExc.Length == 0)
                    firstExc = $"code={code} epc=0x{epc:X8} badva=0x{bad:X8}";
            };
            try
            {
                while (steps < maxSteps)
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
                        if (mmio.UartOut.ToString().IndexOf("Kernel panic", StringComparison.Ordinal) >= 0)
                        {
                            why = "kernel panic (UART)";
                            break;
                        }
                    }

                    if ((cp0.Status & 2) != 0)
                    {
                        uint vec = cpu.ProgramCounter;
                        uint w0 = 0;
                        try { w0 = ram.Read32(vec & 0x1FFFFFFF); } catch { }
                        if (w0 == 0 && (vec == 0x80000180 || vec == 0x80000000 || vec == 0x80000200))
                        {
                            why = $"exception with empty vector {firstExc} pc=0x{vec:X8} (dump starts at 0x80001000; vectors not in image)";
                            break;
                        }
                    }
                    if (sw.Elapsed.TotalSeconds > 60)
                    {
                        why = "wall-time cap 60s";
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
            report.StopReason = why + $" steps={steps} start=0x{report.StartPc:X8} end=0x{report.EndPc:X8}";
            log(report.StopReason);
            if (report.Uart.Length > 0) log("UART-ALL<<" + report.Uart.Replace("\r", "") + ">>");
            if (firstExc.Length > 0) log("first-exc " + firstExc);
            return report;
        }

        public static int RunCli(string image, int maxSteps, string logPath)
        {
            using var lw = new StreamWriter(logPath, false) { AutoFlush = true };
            void Log(string s) => lw.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");
            Log($"RDK-V boot image={image} maxSteps={maxSteps}");
            var r = RunFile(image, maxSteps, Log);
            Log($"kind={r.Kind} version={r.Version}");
            Log($"note={r.Note}");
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
