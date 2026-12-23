using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using ProcessorEmulator.Emulation;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Tracks guest writes into a linear RAM framebuffer (BGRA32 LE). Pixels live in the
    /// main <see cref="RamDevice"/> window — not a second bus mapping.
    /// </summary>
    public sealed class RdkFramebuffer
    {
        // Broadcom bmem RESERVED base (kernel: 64 MB / 0x04000000); guest allocator does not use this range.
        public const uint DefaultPhys = 0x04000000;
        public const int DefaultWidth = 1280;
        public const int DefaultHeight = 720;
        public const int BytesPerPixel = 4;

        public uint Phys { get; }
        public uint Size { get; }
        public int Width { get; }
        public int Height { get; }
        public int Stride { get; }

        readonly RamDevice _ram;
        readonly uint _ramOff;
        long _writeBytes;
        long _tapBytes;
        long _lastFrameNotifyTap;
        bool _counting;
        const long FrameNotifyIntervalBytes = 128 * 1024;

        public bool GuestVideoWrote => _writeBytes > 0;
        public long WriteBytes => _writeBytes;

        public void Clear()
        {
            for (uint i = 0; i < Size; i++)
                _ram.Write8(_ramOff + i, 0);
            _writeBytes = 0;
        }

        public void ResetWriteCount() => _writeBytes = 0;

        public void SetCounting(bool on)
        {
            _counting = on;
            if (!on) _writeBytes = 0;
        }

        static RdkFramebuffer? _live;
        public static RdkFramebuffer? Live => _live;

        public static event Action<RdkFramebuffer?>? LiveChanged;

        public event Action<byte[], int, int, int>? FrameReady;

        public RdkFramebuffer(RamDevice ram, uint phys = DefaultPhys, int width = DefaultWidth, int height = DefaultHeight)
        {
            _ram = ram ?? throw new ArgumentNullException(nameof(ram));
            if (phys < ram.StartAddress || phys + width * height * BytesPerPixel > ram.StartAddress + ram.Size)
                throw new ArgumentException("framebuffer does not fit in RAM");
            Phys = phys;
            Width = width;
            Height = height;
            Stride = width * BytesPerPixel;
            Size = (uint)(Stride * height);
            _ramOff = phys - ram.StartAddress;
            _live = this;
            LiveChanged?.Invoke(this);
        }

        public static void ResetLive()
        {
            if (_live == null) return;
            _live = null;
            LiveChanged?.Invoke(null);
        }

        public void TapPhys(uint physAddr, int bytes)
        {
            if (bytes <= 0) return;
            if (physAddr < Phys || physAddr >= Phys + Size) return;
            if (_counting) _writeBytes += bytes;
            _tapBytes += bytes;
            if (_tapBytes - _lastFrameNotifyTap >= FrameNotifyIntervalBytes)
            {
                _lastFrameNotifyTap = _tapBytes;
                RaiseFrameReady();
            }
        }

        public void RaiseFrameReady()
        {
            var ev = FrameReady;
            if (ev == null) return;
            ev(CopyPixels(), Width, Height, Stride);
        }

        public byte[] CopyPixels()
        {
            var buf = new byte[Size];
            for (int i = 0; i < Size; i++)
                buf[i] = _ram.Read8(_ramOff + (uint)i);
            return buf;
        }

        public int CountNonBlackPixels(int maxSamples = 200_000)
        {
            int nonzero = 0;
            int totalPix = (int)(Size / 4);
            int step = Math.Max(1, totalPix / Math.Max(1, maxSamples)) * 4;
            for (uint i = 0; i < Size; i += (uint)step)
            {
                byte b = _ram.Read8(_ramOff + i);
                byte g = _ram.Read8(_ramOff + i + 1);
                byte r = _ram.Read8(_ramOff + i + 2);
                byte a = _ram.Read8(_ramOff + i + 3);
                if (b != 0 || g != 0 || r != 0 || a != 0)
                    nonzero++;
            }
            return nonzero;
        }

        public bool IsLikelyNonBlank() => GuestVideoWrote && CountNonBlackPixels() > 0;

        public string TrySavePng(string? dest)
        {
            if (Width <= 0 || Height <= 0) return "";
            byte[] pixels = CopyPixels();
            if (string.IsNullOrWhiteSpace(dest))
                dest = Path.Combine(Path.GetTempPath(), "px013-fb-frame.png");
            string ppm = TrySavePpm(Path.ChangeExtension(dest, ".ppm"), pixels);
            try
            {
                using (var bmp = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
                {
                    BitmapData data = bmp.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly,
                        PixelFormat.Format32bppArgb);
                    try
                    {
                        if (data.Stride == Stride)
                            Marshal.Copy(pixels, 0, data.Scan0, Stride * Height);
                        else
                        {
                            int row = Math.Min(Stride, Math.Abs(data.Stride));
                            for (int y = 0; y < Height; y++)
                                Marshal.Copy(pixels, y * Stride, data.Scan0 + y * data.Stride, row);
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(data);
                    }
                    string tmp = dest + ".tmp";
                    bmp.Save(tmp, ImageFormat.Png);
                    if (File.Exists(dest))
                        File.Delete(dest);
                    File.Move(tmp, dest);
                }
                RaiseFrameReady();
                return dest;
            }
            catch (Exception ex)
            {
                return string.IsNullOrEmpty(ppm) ? "save-failed:" + ex.GetType().Name + ":" + ex.Message : ppm;
            }
        }

        public string TrySavePpm(string path, byte[]? pixels = null)
        {
            if (Width <= 0 || Height <= 0) return "";
            try
            {
                pixels ??= CopyPixels();
                var sb = new System.Text.StringBuilder();
                sb.Append("P6\n").Append(Width).Append(' ').Append(Height).Append("\n255\n");
                byte[] hdr = System.Text.Encoding.ASCII.GetBytes(sb.ToString());
                using var fs = File.Create(path);
                fs.Write(hdr, 0, hdr.Length);
                for (int y = 0; y < Height; y++)
                {
                    int row = y * Stride;
                    for (int x = 0; x < Width; x++)
                    {
                        int i = row + x * 4;
                        fs.WriteByte(pixels[i + 2]);
                        fs.WriteByte(pixels[i + 1]);
                        fs.WriteByte(pixels[i]);
                    }
                }
                return path;
            }
            catch
            {
                return "";
            }
        }
    }

    // Wraps the primary DRAM <see cref="RamDevice"/> and notifies the framebuffer tracker on writes.
    public sealed class RdkRamWithFramebuffer : IBusDevice
    {
        public readonly RamDevice Inner;
        public readonly RdkFramebuffer Framebuffer;

        public uint StartAddress => Inner.StartAddress;
        public uint Size => Inner.Size;

        public RdkRamWithFramebuffer(uint start, uint size, RdkFramebuffer? fb = null)
        {
            Inner = new RamDevice(start, size);
            Framebuffer = fb ?? new RdkFramebuffer(Inner);
        }

        public uint Read32(uint offset) => Inner.Read32(offset);
        public byte Read8(uint offset) => Inner.Read8(offset);

        public void Write32(uint offset, uint value)
        {
            Inner.Write32(offset, value);
            Framebuffer.TapPhys(StartAddress + offset, 4);
        }

        public void Write8(uint offset, byte value)
        {
            Inner.Write8(offset, value);
            Framebuffer.TapPhys(StartAddress + offset, 1);
        }

        public void LoadData(uint offset, byte[] data) => Inner.LoadData(offset, data);
    }
}