using System;
using System.IO;
using System.Text;
using ProcessorEmulator.Arm;

namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class RdkBBootReport
    {
        public string Image = "";
        public string Kind = "";
        public string Version = "";
        public string Note = "";
        public string StopReason = "";
        public long Steps;
        public uint StartPc;
        public uint EndPc;
        public ulong EndPc64;
        public string Uart = "";
        public string HostAssisted = "";
        public bool CiphertextWall;
        public string SobjSummary = "";
        public uint[] PcSamples = Array.Empty<uint>();
        public bool AArch64;
    }

    // Cleartext ARM RDK-B boot, or a honest stop on ENCK+TSMC.
    //
    // Carl tried to skip the wall by jumping to 0x8000 in roller skates.
    // The bytes at 0x8000 were still ciphertext. Ciphertext does not
    // execute, even if you are wearing pads. Especially if you are
    // wearing pads. Carl: what if I ask nicely in Thumb.
    // Me: Thumb is not a mood, Carl.
    public static class RdkBBootSession
    {
        public const int DefaultMaxSteps = 500_000;
        public const uint UartPhys = 0xF0406B00;
        public const uint DtbPhys = 0x08000000;
        public const uint InitrdPhys = 0x09000000;
        public const uint RamSize = 512 * 1024 * 1024;

        public static RdkBBootReport ParseOnly(byte[] data, string name)
        {
            var r = new RdkBBootReport { Image = name };
            var sobj = RdkBSobj.Parse(data, name);
            r.SobjSummary = sobj.Summary;
            r.CiphertextWall = sobj.CiphertextWall;
            r.Kind = sobj.Kind;
            if (sobj.CiphertextWall)
            {
                r.StopReason = "ENCK+TSMC ciphertext wall: " + sobj.WallReason;
                r.Note = sobj.CrossCheck;
            }
            else if (!sobj.FoundSobj)
            {
                var img = LinuxImage.Identify(data);
                r.Kind = img.Kind.ToString();
                r.Version = img.Version;
                r.Note = img.Note;
                r.StopReason = img.Kind == LinuxImageKind.Unknown
                    ? "not SOBJ and not a recognized cleartext kernel"
                    : "cleartext kernel identified; use boot path";
            }
            return r;
        }

        public static RdkBBootReport ParseFile(string path) => ParseOnly(LinuxImage.LoadFile(path), path);

        public static RdkBBootReport BootFile(string kernelPath, string? dtbPath, string? initrdPath, int maxSteps, Action<string>? log = null)
        {
            byte[] kern = LinuxImage.LoadFile(kernelPath);
            byte[]? dtb = dtbPath != null && File.Exists(dtbPath) ? File.ReadAllBytes(dtbPath) : null;
            byte[]? initrd = initrdPath != null && File.Exists(initrdPath) ? LinuxImage.LoadFile(initrdPath) : null;
            return Boot(kern, kernelPath, dtb, initrd, maxSteps, log);
        }

        public static RdkBBootReport Boot(byte[] kernel, string name, byte[]? dtb, byte[]? initrd, int maxSteps, Action<string>? log = null)
        {
            log ??= (_ => { });
            var ident = LinuxImage.Identify(kernel);
            var report = new RdkBBootReport
            {
                Image = name,
                Kind = ident.Kind.ToString(),
                Version = ident.Version,
                Note = ident.Note,
                HostAssisted = "DTB built if none supplied (chosen/bootargs, memory, ns16550 UART); UART LSR=0x60; GIC TYPER stub; CNTFRQ=27MHz; sticky MMIO"
            };

            var sobj = RdkBSobj.Parse(kernel, name);
            if (sobj.FoundSobj)
            {
                report.SobjSummary = sobj.Summary;
                report.CiphertextWall = sobj.CiphertextWall;
                if (sobj.CiphertextWall)
                {
                    report.StopReason = sobj.WallReason;
                    log(report.StopReason);
                    return report;
                }
            }

            if (ident.Kind == LinuxImageKind.Unknown && ident.Bytes.Length >= 4)
            {
                // raw A32/A64 test images: treat as A32 at 0x8000 unless ARM64 magic
                ident.Kind = LinuxImageKind.ArmZImage;
                ident.LoadPhys = 0x8000;
                ident.EntryPhys = 0x8000;
                ident.Arch = "arm";
                ident.Note = "raw ARM image (no zImage/ELF magic); HOST-ASSISTED load at 0x8000";
                report.Kind = ident.Kind.ToString();
                report.Note = ident.Note;
            }

            var bus = new ArmRam(RamSize, log);
            byte[] kbytes = ident.Bytes;
            uint load = ident.LoadPhys != 0 ? ident.LoadPhys : 0x8000;
            if (load + (uint)kbytes.Length > RamSize)
            {
                report.StopReason = "kernel does not fit in RAM";
                return report;
            }
            bus.Load(load, kbytes);

            byte[] fdt = dtb;
            if (fdt == null)
            {
                string args = "earlycon console=ttyS0,115200n8 mem=512M";
                fdt = ident.Arch == "arm64" || ident.Kind == LinuxImageKind.Arm64Image
                    ? FlattenedDeviceTree.BuildBcm3390(RamSize, UartPhys, args)
                    : FlattenedDeviceTree.BuildBcm7439(RamSize, UartPhys, args);
                log("HOST-ASSISTED DTB " + fdt.Length + " bytes at 0x" + DtbPhys.ToString("X8"));
            }
            if (DtbPhys + (uint)fdt.Length < RamSize)
                bus.Load(DtbPhys, fdt);

            if (initrd != null && InitrdPhys + (uint)initrd.Length < RamSize)
            {
                bus.Load(InitrdPhys, initrd);
                log($"initrd {initrd.Length} bytes at 0x{InitrdPhys:X8}");
            }

            var samples = new System.Collections.Generic.List<uint>();
            if (ident.Kind == LinuxImageKind.Arm64Image || ident.Arch == "arm64")
            {
                report.AArch64 = true;
                var cpu = new ArmV8Core(bus);
                cpu.Log += s => log(s);
                uint entry = ident.EntryPhys != 0 ? ident.EntryPhys : load;
                cpu.BootLinux(entry, DtbPhys);
                report.StartPc = entry;
                RunV8(cpu, bus, maxSteps, samples, report, log);
                return report;
            }

            var a32 = new ArmV7Core(bus);
            a32.Log += s => log(s);
            uint e32 = ident.EntryPhys != 0 ? ident.EntryPhys : load;
            a32.BootLinux(e32, DtbPhys);
            report.StartPc = e32;
            const int batch = 1024;
            long steps = 0;
            string why = "max-steps";
            while (steps < maxSteps && !a32.Stopped)
            {
                a32.Step(batch);
                steps = a32.Steps;
                samples.Add(a32.R[15]);
                bus.Cntpct = (ulong)a32.Steps;
                if (bus.UartOut.ToString().IndexOf("Kernel panic", StringComparison.Ordinal) >= 0)
                { why = "kernel panic (UART)"; break; }
            }
            if (a32.Stopped) why = a32.StopReason;
            report.Steps = a32.Steps;
            report.EndPc = a32.R[15];
            report.Uart = bus.UartOut.ToString();
            report.PcSamples = samples.ToArray();
            report.StopReason = why + $" steps={a32.Steps} start=0x{report.StartPc:X8} end=0x{report.EndPc:X8}";
            log(report.StopReason);
            return report;
        }

        static void RunV8(ArmV8Core cpu, ArmRam bus, int maxSteps, System.Collections.Generic.List<uint> samples, RdkBBootReport report, Action<string> log)
        {
            const int batch = 1024;
            string why = "max-steps";
            while (cpu.Steps < maxSteps && !cpu.Stopped)
            {
                cpu.Step(batch);
                samples.Add((uint)cpu.Pc);
                bus.Cntpct = (ulong)cpu.Steps;
                if (bus.UartOut.ToString().IndexOf("Kernel panic", StringComparison.Ordinal) >= 0)
                { why = "kernel panic (UART)"; break; }
            }
            if (cpu.Stopped) why = cpu.StopReason;
            report.Steps = cpu.Steps;
            report.EndPc64 = cpu.Pc;
            report.EndPc = (uint)cpu.Pc;
            report.Uart = bus.UartOut.ToString();
            report.PcSamples = samples.ToArray();
            report.StopReason = why + $" steps={cpu.Steps} start=0x{report.StartPc:X8} end=0x{cpu.Pc:X}";
            log(report.StopReason);
        }

        public static int ParseCli(string image, string logPath)
        {
            using var lw = new StreamWriter(logPath, false) { AutoFlush = true };
            var r = ParseFile(image);
            lw.WriteLine(r.SobjSummary);
            if (!string.IsNullOrEmpty(r.Note)) lw.WriteLine(r.Note);
            lw.WriteLine("STOP " + r.StopReason);
            return r.CiphertextWall ? 2 : 0;
        }

        public static int BootCli(string kernel, string? dtb, string? initrd, int maxSteps, string logPath)
        {
            using var lw = new StreamWriter(logPath, false) { AutoFlush = true };
            void Log(string s) => lw.WriteLine($"{DateTime.Now:HH:mm:ss} {s}");
            var r = BootFile(kernel, dtb, initrd, maxSteps, Log);
            Log("kind=" + r.Kind + " version=" + r.Version);
            Log("HOST-ASSISTED " + r.HostAssisted);
            Log("STOP " + r.StopReason);
            return 0;
        }

        // Tiny A32 program that writes 'H' to the HOST-ASSISTED UART at 0xF0406B00.
        // Fixture for the cleartext boot path, not firmware.
        public static byte[] MakeCleartextA32UartProbe()
        {
            return new byte[]
            {
                0x00, 0x2B, 0x06, 0xE3, // movw r2, #0x6B00
                0x40, 0x20, 0x4F, 0xE3, // movt r2, #0xF040
                0x48, 0x00, 0xA0, 0xE3, // mov r0, #0x48
                0x00, 0x00, 0x82, 0xE5, // str r0, [r2]
                0xFE, 0xFF, 0xFF, 0xEA  // b .
            };
        }
    }
}
