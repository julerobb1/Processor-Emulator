using System;
using ProcessorEmulator.Emulation.Rdk;

namespace ProcessorEmulator.RdkTests
{
    static class Program
    {
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--px013")
            {
                var opt = new RdkVBootOptions { MaxSteps = RdkVBootSession.DefaultMaxSteps };
                string? initrdPath = null;
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "--initrd" && i + 1 < args.Length) { initrdPath = args[++i]; continue; }
                    if (args[i] == "--uart-in" && i + 1 < args.Length) { opt.UartIn = args[++i]; continue; }
                    if (args[i] == "--uart-interactive") { opt.UartInteractive = true; continue; }
                    if (args[i] == "--fb-test" || args[i] == "--fb-mem-test") { opt.FbMemTest = true; continue; }
                    if (args[i] == "--fb-out" && i + 1 < args.Length) { opt.FbOut = args[++i]; opt.FbMemTest = true; continue; }
                    if (args[i] == "--cmdline" && i + 1 < args.Length) { opt.Cmdline = args[++i]; continue; }
                    if (int.TryParse(args[i], out int st)) opt.MaxSteps = st;
                }
                if (string.IsNullOrEmpty(initrdPath))
                    initrdPath = RdkVBootSession.FindPx013Initrd();
                if (!string.IsNullOrEmpty(initrdPath))
                {
                    opt.Initrd = LinuxImage.LoadFile(initrdPath);
                    if (opt.MaxSteps == RdkVBootSession.DefaultMaxSteps)
                        opt.MaxSteps = RdkVBootSession.InitrdMaxSteps;
                    if (opt.WallSeconds < 600) opt.WallSeconds = 600;
                    if (string.IsNullOrEmpty(opt.Cmdline) || opt.Cmdline == RdkVHandoff.DefaultCmdline)
                        opt.Cmdline = RdkVHandoff.DefaultCmdline + " rdinit=/init";
                }
                string path = RdkVBootSession.FindPx013Kernel();
                Console.WriteLine("px013 " + path + " initrd=" + (initrdPath ?? "(none)") + " steps=" + opt.MaxSteps);
                var r = RdkVBootSession.RunFile(path, opt, Console.WriteLine);
                Console.WriteLine("STOP " + r.StopReason);
                Console.WriteLine("cmdline " + r.Cmdline);
                Console.WriteLine("UART<<" + r.Uart.Replace("\r", "") + ">>");
                Console.WriteLine("exc " + r.FirstExc);
                Console.WriteLine("saw-initramfs=" + r.SawInitramfs + " saw-userspace=" + r.SawUserspace + " syscalls=" + r.SyscallCount + " tlb=" + r.TlbExcCount + " ri=" + r.RiCount);
                if (r.FirstUser.Length > 0) Console.WriteLine("first-user " + r.FirstUser);
                if (r.UserMap.Length > 0) Console.WriteLine("user-map " + r.UserMap);
                if (r.UserTrace.Length > 0) Console.WriteLine("user-trace " + r.UserTrace);
                if (r.ExcHist.Length > 0) Console.WriteLine("exc-hist " + r.ExcHist);
                if (r.SyscallLog.Length > 0) Console.WriteLine("syscalls " + r.SyscallLog);
                if (r.IrqMmio.Length > 0) Console.WriteLine("irq-mmio" + r.IrqMmio);
                Console.WriteLine("guest-video=" + r.GuestVideoWrote + " fb-bytes=" + r.FbWriteBytes + " fb-png=" + r.FbFramePath);
                return 0;
            }
            if (args.Length > 0 && args[0] == "--isa")
            {
                Console.WriteLine(Mips32LinuxIsa.RunAll());
                return 0;
            }
            Console.WriteLine("ProcessorEmulator RDK tests");
            return RdkSelfTest.Run(Console.Out);
        }
    }
}
