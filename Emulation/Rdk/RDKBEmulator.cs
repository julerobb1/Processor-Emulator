using System;

namespace ProcessorEmulator.Emulation.Rdk
{
    // XB6/XB7 RDK-B. Parse the SOBJ. If it is ENCK, stop. Carl tried to
    // pay the wall in arcade tickets. The wall does not play Galaga.
    public sealed class RDKBEmulator : IChipsetEmulator
    {
        public string ChipsetName => "Broadcom BCM3390";
        public string Name => "RDK-B CGM4331/CGM4140";
        public RdkBBootReport? LastReport { get; private set; }
        byte[]? _image;

        public bool Initialize(string configPath)
        {
            if (!string.IsNullOrEmpty(configPath) && System.IO.File.Exists(configPath))
                _image = LinuxImage.LoadFile(configPath);
            return true;
        }

        public byte[] ReadRegister(long address) => BitConverter.GetBytes(0);
        public void WriteRegister(long address, byte[] data) { }
        public void LoadBinary(byte[] data) => _image = data;

        public RdkBBootReport Parse()
        {
            if (_image == null) throw new InvalidOperationException("no image");
            LastReport = RdkBBootSession.ParseOnly(_image, Name);
            return LastReport;
        }

        public RdkBBootReport BootCleartext(int maxSteps, Action<string>? log = null)
        {
            if (_image == null) throw new InvalidOperationException("no image");
            LastReport = RdkBBootSession.Boot(_image, Name, null, null, maxSteps, log);
            return LastReport;
        }
    }
}
