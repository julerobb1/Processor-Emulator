using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    // Pace Xi3 / Arris XG1v4 RDK-V box. Carl tried to load a Hog image
    // by reciting it in iambic pentameter. That is still a Hog image.
    // Send him to PaceHogSession. This path is the extracted dump.
    public sealed class RDKVEmulator : IChipsetEmulator
    {
        readonly RDKVPlatformConfig _cfg;
        byte[]? _firmware;
        RdkBootReport? _last;

        public string ChipsetName => _cfg.Soc;
        public string Name => "RDK-V " + _cfg.DeviceModel;
        public RdkBootReport? LastReport => _last;

        public RDKVEmulator() : this(RDKVPlatformConfig.PaceXi3()) { }
        public RDKVEmulator(RDKVPlatformConfig cfg) { _cfg = cfg; }

        public bool Initialize(string configPath)
        {
            if (!string.IsNullOrEmpty(configPath) && System.IO.File.Exists(configPath))
                _firmware = LinuxImage.LoadFile(configPath);
            return true;
        }

        public byte[] ReadRegister(long address) => BitConverter.GetBytes(0);
        public void WriteRegister(long address, byte[] data) { }

        public void LoadBinary(byte[] data) => _firmware = data;

        public RdkBootReport RunBounded(int maxSteps, Action<string>? log = null)
        {
            if (_firmware == null) throw new InvalidOperationException("no firmware loaded");
            var ident = LinuxImage.Identify(_firmware);
            if (ident.Kind == LinuxImageKind.PaceHog)
            {
                _last = new RdkBootReport
                {
                    Kind = ident.Kind.ToString(),
                    Note = ident.Note,
                    StopReason = "Pace/Pimg Hog: call PaceHogSession.Run on the signed image"
                };
                return _last;
            }
            if (ident.Kind == LinuxImageKind.ArmZImage || ident.Kind == LinuxImageKind.Arm64Image)
            {
                var arm = RdkBBootSession.Boot(_firmware, _cfg.DeviceModel, null, null, maxSteps, log);
                _last = new RdkBootReport
                {
                    Kind = arm.Kind,
                    Version = arm.Version,
                    Note = arm.Note,
                    Steps = arm.Steps,
                    StartPc = arm.StartPc,
                    EndPc = arm.EndPc,
                    Uart = arm.Uart,
                    StopReason = arm.StopReason,
                    HostAssisted = arm.HostAssisted,
                    PcSamples = arm.PcSamples
                };
                return _last;
            }
            _last = RdkVBootSession.Run(_firmware, _cfg.DeviceModel, maxSteps, log);
            return _last;
        }
    }
}
