using System;
using System.Collections.Generic;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    // HOST-ASSISTED minimal FDT. Labeled as such: BOLT/CFE DTB is not in the KERN image.
    //
    // Carl wrote the device tree as a graphic novel. Issue 3: Gary the
    // sentient ethernet PHY discovers taxes. Issue 4: Gary files. We
    // did not ship Gary. This blob is chosen/bootargs/memory/uart.
    // This blob is a stub so Linux has chosen/bootargs/memory/uart, not BOLT.
    public static class FlattenedDeviceTree
    {
        const uint Magic = 0xD00DFEED;
        const uint BeginNode = 1, EndNode = 2, Prop = 3, End = 9;
        const int Version = 17;

        public static byte[] BuildBcm3390(uint ramSize, uint uartPhys, string bootargs)
        {
            var s = new FdtWriter();
            s.Begin("");
            s.PropU32("interrupt-parent", 1);
            s.PropString("model", "HOST-ASSISTED BCM3390 (RDK-B)");
            s.PropString("compatible", "brcm,bcm3390");
            s.Begin("chosen");
            s.PropString("bootargs", bootargs);
            s.End();
            s.Begin("memory@0");
            s.PropString("device_type", "memory");
            s.PropReg(0, ramSize);
            s.End();
            s.Begin("cpus");
            s.PropU32("#address-cells", 1);
            s.PropU32("#size-cells", 0);
            s.Begin("cpu@0");
            s.PropString("device_type", "cpu");
            s.PropString("compatible", "arm,cortex-a53");
            s.PropU32("reg", 0);
            s.End();
            s.End();
            s.Begin($"serial@{uartPhys:x}");
            s.PropString("compatible", "ns16550");
            s.PropReg(uartPhys, 0x100);
            s.PropU32("clock-frequency", 27000000);
            s.PropU32("reg-shift", 2);
            s.End();
            s.End();
            return s.Finish();
        }

        public static byte[] BuildBcm7439(uint ramSize, uint uartPhys, string bootargs)
        {
            var s = new FdtWriter();
            s.Begin("");
            s.PropString("model", "HOST-ASSISTED BCM7439B0 (RDK-V AX014AN)");
            s.PropString("compatible", "brcm,bcm7439b0");
            s.Begin("chosen");
            s.PropString("bootargs", bootargs);
            s.End();
            s.Begin("memory@0");
            s.PropString("device_type", "memory");
            s.PropReg(0, ramSize);
            s.End();
            s.Begin($"serial@{uartPhys:x}");
            s.PropString("compatible", "ns16550");
            s.PropReg(uartPhys, 0x100);
            s.PropU32("clock-frequency", 81000000);
            s.PropU32("reg-shift", 2);
            s.End();
            s.End();
            return s.Finish();
        }

        sealed class FdtWriter
        {
            readonly List<byte> _struct = new();
            readonly List<byte> _strings = new();
            readonly Dictionary<string, int> _soff = new();

            public void Begin(string name)
            {
                Be(_struct, BeginNode);
                var n = Encoding.ASCII.GetBytes(name);
                _struct.AddRange(n);
                _struct.Add(0);
                while ((_struct.Count & 3) != 0) _struct.Add(0);
            }
            public void End() => Be(_struct, EndNode);
            public void PropString(string name, string v)
            {
                var b = Encoding.ASCII.GetBytes(v);
                var p = new byte[b.Length + 1];
                Buffer.BlockCopy(b, 0, p, 0, b.Length);
                Prop(name, p);
            }
            public void PropU32(string name, uint v)
            {
                var p = new byte[4];
                p[0] = (byte)(v >> 24); p[1] = (byte)(v >> 16); p[2] = (byte)(v >> 8); p[3] = (byte)v;
                Prop(name, p);
            }
            public void PropReg(uint addr, uint size)
            {
                var p = new byte[8];
                p[0] = (byte)(addr >> 24); p[1] = (byte)(addr >> 16); p[2] = (byte)(addr >> 8); p[3] = (byte)addr;
                p[4] = (byte)(size >> 24); p[5] = (byte)(size >> 16); p[6] = (byte)(size >> 8); p[7] = (byte)size;
                Prop("reg", p);
            }
            void Prop(string name, byte[] val)
            {
                Be(_struct, FlattenedDeviceTree.Prop);
                Be(_struct, (uint)val.Length);
                Be(_struct, (uint)Str(name));
                _struct.AddRange(val);
                while ((_struct.Count & 3) != 0) _struct.Add(0);
            }
            int Str(string s)
            {
                if (_soff.TryGetValue(s, out int o)) return o;
                o = _strings.Count;
                _soff[s] = o;
                _strings.AddRange(Encoding.ASCII.GetBytes(s));
                _strings.Add(0);
                return o;
            }
            public byte[] Finish()
            {
                Be(_struct, FlattenedDeviceTree.End);
                const int hdr = 40;
                int offDt = hdr;
                int offStr = hdr + _struct.Count;
                int total = offStr + _strings.Count;
                var b = new byte[total];
                WriteBe(b, 0, Magic);
                WriteBe(b, 4, (uint)total);
                WriteBe(b, 8, (uint)offDt);
                WriteBe(b, 12, (uint)offStr);
                WriteBe(b, 16, 0x28); // mem rsvmap empty at end of header
                WriteBe(b, 20, Version);
                WriteBe(b, 24, 16);
                WriteBe(b, 28, 0);
                WriteBe(b, 32, (uint)_strings.Count);
                WriteBe(b, 36, (uint)_struct.Count);
                _struct.CopyTo(b, offDt);
                _strings.CopyTo(b, offStr);
                return b;
            }
            static void Be(List<byte> l, uint v)
            {
                l.Add((byte)(v >> 24)); l.Add((byte)(v >> 16)); l.Add((byte)(v >> 8)); l.Add((byte)v);
            }
            static void WriteBe(byte[] b, int o, uint v)
            {
                b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
            }
        }
    }
}
