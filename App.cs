using ProcessorEmulator.Core;
using ProcessorEmulator.Emulation.Rdk;
using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;

namespace ProcessorEmulator
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            Win7VisualStyle.EnableHost();
            base.OnStartup(e);

            if (e.Args != null && e.Args.Length > 0 && e.Args[0] == "--test-uverse")
            {
                UverseEmulatorTest.RunTest().GetAwaiter().GetResult();
                Shutdown();
                return;
            }
            if (e.Args != null && e.Args.Length > 0 && e.Args[0] == "--rdk-selftest")
            {
                string slog = e.Args.Length >= 2 ? e.Args[1] : "rdk-selftest.log";
                using var sw = new System.IO.StreamWriter(slog, false) { AutoFlush = true };
                var tee = new ProcessorEmulator.Emulation.Rdk.TeeTextWriter(Console.Out, sw);
                int rc = RdkSelfTest.Run(tee);
                Shutdown(rc);
                return;
            }
            if (e.Args != null && e.Args.Length >= 2 && e.Args[0] == "--rdk-v-boot")
            {
                int steps = RdkVBootSession.DefaultMaxSteps;
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out steps);
                string log = e.Args.Length >= 4 ? e.Args[3]
                    : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(e.Args[1]) ?? ".", "rdk-v-boot.log");
                RdkVBootSession.RunCli(e.Args[1], steps, log);
                Shutdown();
                return;
            }
            if (e.Args != null && e.Args.Length >= 2 && e.Args[0] == "--rdk-b-parse")
            {
                string log = e.Args.Length >= 3 ? e.Args[2]
                    : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(e.Args[1]) ?? ".", "rdk-b-parse.log");
                int rc = RdkBBootSession.ParseCli(e.Args[1], log);
                Shutdown(rc);
                return;
            }
            if (e.Args != null && e.Args.Length >= 2 && e.Args[0] == "--rdk-b-boot")
            {
                int steps = RdkBBootSession.DefaultMaxSteps;
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out steps);
                string log = e.Args.Length >= 4 ? e.Args[3]
                    : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(e.Args[1]) ?? ".", "rdk-b-boot.log");
                RdkBBootSession.BootCli(e.Args[1], null, null, steps, log);
                Shutdown();
                return;
            }

            if (e.Args != null && e.Args.Length >= 2 && e.Args[0] == "--pace-kernel")
            {
                // PACE_KERNEL: --pace-kernel <snapdir from --pace-hog> [capSeconds=600] [log]
                int kcap = 600;
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out kcap);
                string klog = e.Args.Length >= 4 ? e.Args[3] : System.IO.Path.Combine(e.Args[1], "kernel-run.log");
                PaceHogSession.RunKernel(e.Args[1], kcap, klog);
                Shutdown();
                return;
            }
            if (e.Args != null && e.Args.Length >= 2 && e.Args[0] == "--pace-hog")
            {
                // PACE_HOG: --pace-hog <PX013 image> [capSeconds=600] [log]
                int hcap = 600;
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out hcap);
                string hlog = e.Args.Length >= 4 ? e.Args[3]
                    : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(e.Args[1]) ?? ".", "hog-run.log");
                PaceHogSession.Run(e.Args[1], hcap, hlog);
                Shutdown();
                return;
            }
            if (e.Args != null && e.Args.Length >= 2 && e.Args[0] == "--headless-boot")
            {
                // Headless Boot: --headless-boot <folder> [capSeconds]
                string hf = e.Args[1];
                int cap = 0; // 0 or omitted = no time limit
                if (e.Args.Length >= 3) int.TryParse(e.Args[2], out cap);
                BootLog.Open(hf);
                BootLog.Write("headless start folder=" + hf + " cap=" + cap + "s log=" + BootLog.FilePath);
                var hs = new MediaroomSession(BootLog.Write);
                var ht = new System.Threading.Thread(() =>
                {
                    try { hs.Run(hf); }
                    catch (Exception ex) { BootLog.Write("headless: " + ex.GetType().Name + ": " + ex.Message); }
                }) { IsBackground = true };
                ht.Start();
                if (!(cap > 0 ? ht.Join(TimeSpan.FromSeconds(cap)) : ht.Join(System.Threading.Timeout.Infinite)))
                {
                    BootLog.Write("headless cap reached; RequestStop");
                    hs.RequestStop();
                    ht.Join(TimeSpan.FromSeconds(10));
                }
                BootLog.Write("headless end steps=" + hs.Steps + " pc=0x" + hs.ProgramCounter.ToString("X8") + " hz=" + hs.Hertz + " GuestVideoWrote=" + hs.GuestVideoWrote + (string.IsNullOrEmpty(hs.MemsetNote) ? "" : " " + hs.MemsetNote));
                ProcessorEmulator.Emulation.ExtraRomBtv.WriteCaptureSummary();
                BootLog.UartFlush();
                Shutdown();
                return;
            }
            string feed = "";
            if (e.Args != null)
            {
                for (int i = 0; i < e.Args.Length; i++)
                {
                    if (!string.IsNullOrWhiteSpace(e.Args[i]) && e.Args[i][0] != '-')
                    {
                        feed = e.Args[i];
                        break;
                    }
                }
            }

            var host = new MediaroomHostForm();
            if (!string.IsNullOrEmpty(feed))
                host.DiskFolder = feed;
            System.Windows.Forms.Application.Run(host);
            Shutdown();
        }
    }
}
