using System;
using System.IO;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Host-side decode of the X1 splash JPEG into guest-ready BGRA32 (runtime paths only; never committed).
    /// </summary>
    public static class RdkSplashBgra
    {
        public static int BytesPerFrame => RdkFramebuffer.DefaultWidth * RdkFramebuffer.DefaultHeight * RdkFramebuffer.BytesPerPixel;

        public static string? FindSplashJpeg(string? diskFolder)
        {
            string? env = Environment.GetEnvironmentVariable("RDK_PX013_SPLASH");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env.Trim()))
                return env.Trim();
            string? besideKernel = RdkPx013Assets.FindFirstExisting("RDK_PX013_SPLASH",
                "dfb_splash.jpg", "px013-splash.jpg", "splash.jpg");
            if (!string.IsNullOrWhiteSpace(besideKernel))
                return besideKernel;
            if (!string.IsNullOrWhiteSpace(diskFolder))
            {
                string dir = diskFolder.Trim();
                foreach (var name in new[] { "dfb_splash.jpg", "px013-splash.jpg", "splash.jpg" })
                {
                    string p = Path.Combine(dir, name);
                    if (File.Exists(p)) return p;
                }
            }
            return null;
        }

        public static byte[] LoadBgraFromJpeg(string jpegPath)
        {
            if (string.IsNullOrWhiteSpace(jpegPath) || !File.Exists(jpegPath))
                throw new FileNotFoundException("splash JPEG not found", jpegPath);
            using var img = Image.Load<Rgba32>(jpegPath);
            img.Mutate(c =>
            {
                c.BackgroundColor(Color.Black);
                c.Resize(RdkFramebuffer.DefaultWidth, RdkFramebuffer.DefaultHeight);
            });
            var pixels = new byte[BytesPerFrame];
            img.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < accessor.Height; y++)
                {
                    Span<Rgba32> row = accessor.GetRowSpan(y);
                    int dst = y * RdkFramebuffer.DefaultWidth * 4;
                    for (int x = 0; x < row.Length; x++)
                    {
                        Rgba32 p = row[x];
                        pixels[dst + x * 4] = p.B;
                        pixels[dst + x * 4 + 1] = p.G;
                        pixels[dst + x * 4 + 2] = p.R;
                        pixels[dst + x * 4 + 3] = p.A;
                    }
                }
            });
            return pixels;
        }

        public static byte[]? TryLoadConfigured(string? diskFolder)
        {
            string? path = FindSplashJpeg(diskFolder);
            if (path == null) return null;
            return LoadBgraFromJpeg(path);
        }
    }
}