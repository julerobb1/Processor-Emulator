using System;
using System.IO;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// PX013AN kernel+initrd boot for the main guest display window (live <see cref="RdkFramebuffer"/> blits).
    /// </summary>
    public static class RdkPx013GuiBoot
    {
        public static bool ShouldBoot(string? diskFolder)
        {
            string flag = Environment.GetEnvironmentVariable("RDK_PX013_GUI") ?? "";
            if (flag == "1" || string.Equals(flag, "true", StringComparison.OrdinalIgnoreCase))
                return ResolveKernel(diskFolder) != "";
            if (!string.IsNullOrWhiteSpace(diskFolder))
            {
                foreach (var name in new[] { "px013-kernel.bin.gz", "px013-kernel.bin" })
                {
                    if (File.Exists(Path.Combine(diskFolder.Trim(), name)))
                        return true;
                }
            }
            return false;
        }

        public static string ResolveKernel(string? diskFolder)
        {
            string fromEnv = RdkVBootSession.FindPx013Kernel();
            if (!string.IsNullOrEmpty(fromEnv))
                return fromEnv;
            if (string.IsNullOrWhiteSpace(diskFolder)) return "";
            string dir = diskFolder.Trim();
            foreach (var name in new[] { "px013-kernel.bin.gz", "px013-kernel.bin" })
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
            return "";
        }

        public static string ResolveInitrd(string? diskFolder)
        {
            string fromEnv = RdkVBootSession.FindPx013Initrd();
            if (!string.IsNullOrEmpty(fromEnv))
                return fromEnv;
            if (string.IsNullOrWhiteSpace(diskFolder)) return "";
            string dir = diskFolder.Trim();
            foreach (var name in new[] { "px013-initrd.cpio.gz", "px013-initrd.cpio" })
            {
                string p = Path.Combine(dir, name);
                if (File.Exists(p)) return p;
            }
            return "";
        }

        public static RdkBootReport Run(string? diskFolder, Action<string> log, Func<bool>? shouldStop = null)
        {
            string kern = ResolveKernel(diskFolder);
            if (string.IsNullOrEmpty(kern))
                throw new InvalidOperationException("PX013 kernel not found (RDK_PX013_KERNEL or px013-kernel.bin.gz in folder)");
            byte[]? initrd = null;
            string initrdPath = ResolveInitrd(diskFolder);
            if (!string.IsNullOrEmpty(initrdPath))
                initrd = LinuxImage.LoadFile(initrdPath);

            byte[]? splashBgra = null;
            string? splashJpeg = RdkSplashBgra.FindSplashJpeg(diskFolder);
            if (splashJpeg != null)
            {
                splashBgra = RdkSplashBgra.LoadBgraFromJpeg(splashJpeg);
                log("PX013 splash JPEG -> BGRA " + splashBgra.Length + " bytes from " + splashJpeg);
            }

            var opt = new RdkVBootOptions
            {
                MaxSteps = initrd != null ? RdkVBootSession.InitrdMaxSteps : RdkVBootSession.DefaultMaxSteps,
                WallSeconds = 7200,
                Initrd = initrd,
                Cmdline = initrd != null ? "maxcpus=1 console=ttyS0,115200 rdinit=/init" : null,
                ShouldStop = shouldStop,
                FbGuestSplash = splashBgra != null,
                SplashBgra = splashBgra,
                FbCountFromBoot = splashBgra != null
            };
            log("PX013 GUI boot kernel=" + kern + (initrd != null ? " initrd=" + initrdPath + " len=" + initrd.Length : " (no initrd)")
                + (splashBgra != null ? " splash=guest-fbsplash" : " splash=(none)"));
            return RdkVBootSession.RunFile(kern, opt, log);
        }
    }
}