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
                int steps = RdkVBootSession.DefaultMaxSteps;
                if (args.Length > 1) int.TryParse(args[1], out steps);
                string path = RdkVBootSession.FindPx013Kernel();
                Console.WriteLine("px013 " + path + " steps=" + steps);
                var r = RdkVBootSession.RunFile(path, steps, Console.WriteLine);
                Console.WriteLine("STOP " + r.StopReason);
                Console.WriteLine("UART<<" + r.Uart.Replace("\r", "") + ">>");
                Console.WriteLine("exc " + r.FirstExc);
                return 0;
            }
            Console.WriteLine("ProcessorEmulator RDK tests");
            return RdkSelfTest.Run(Console.Out);
        }
    }
}
