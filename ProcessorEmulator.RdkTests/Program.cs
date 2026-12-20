using System;
using ProcessorEmulator.Emulation.Rdk;

namespace ProcessorEmulator.RdkTests
{
    static class Program
    {
        // Carl: can the selftest also check if Steve texted back.
        // No. Steve is a myth. The tests check SOBJ walls and a real PX013 dump.
        static int Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--px013")
            {
                var opt = new RdkVBootOptions { MaxSteps = RdkVBootSession.DefaultMaxSteps };
                for (int i = 1; i < args.Length; i++)
                {
                    if (args[i] == "--initrd" && i + 1 < args.Length) { opt.Initrd = LinuxImage.LoadFile(args[++i]); continue; }
                    if (args[i] == "--cmdline" && i + 1 < args.Length) { opt.Cmdline = args[++i]; continue; }
                    if (int.TryParse(args[i], out int st)) opt.MaxSteps = st;
                }
                string path = RdkVBootSession.FindPx013Kernel();
                Console.WriteLine("px013 " + path + " steps=" + opt.MaxSteps);
                var r = RdkVBootSession.RunFile(path, opt, Console.WriteLine);
                Console.WriteLine("STOP " + r.StopReason);
                Console.WriteLine("cmdline " + r.Cmdline);
                Console.WriteLine("UART<<" + r.Uart.Replace("\r", "") + ">>");
                Console.WriteLine("exc " + r.FirstExc);
                return 0;
            }
            Console.WriteLine("ProcessorEmulator RDK tests");
            return RdkSelfTest.Run(Console.Out);
        }
    }
}
