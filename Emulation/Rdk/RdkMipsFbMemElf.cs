using System;
using System.Collections.Generic;
using System.Text;

namespace ProcessorEmulator.Emulation.Rdk
{
    /// <summary>
    /// Minimal MIPS32 o32 static ELF programs for guest /dev/mem framebuffer fills (no busybox dd).
    /// </summary>
    public static class RdkMipsFbMemElf
    {
        public const uint LoadVa = 0x00400000;
        const int O_RDONLY = 0;
        const int O_RDWR = 2;
        const int SEEK_SET = 0;
        const int NrOpen = 4005;
        const int NrClose = 4006;
        const int NrRead = 4003;
        const int NrWrite = 4004;
        const int NrLseek = 4019;
        const int NrExit = 4001;
        const int BufSize = 8192;

        public static byte[] BuildFileToPhys(string guestSrcPath, uint physAddr) =>
            BuildCore(guestSrcPath.StartsWith("/") ? guestSrcPath : "/" + guestSrcPath, physAddr, 0);

        public static byte[] BuildUrandomToPhys(uint physAddr, uint byteCount) =>
            BuildCore("/dev/urandom", physAddr, byteCount);

        public static byte[] BuildSplashMarkerOnly()
        {
            var e = new Emitter();
            const string msg = "PX013_FB_SPLASH_DONE\n";
            int m = e.RoString(msg);
            e.Li(4, 1);
            e.LoadAddr(5, m);
            e.Li(6, msg.Length);
            e.Li(2, NrWrite);
            e.Syscall();
            e.Li(2, NrExit);
            e.Li(4, 0);
            e.Syscall();
            return e.Finalize();
        }

        static byte[] BuildCore(string guestSrc, uint physAddr, uint byteLimit)
        {
            var e = new Emitter();
            bool urandom = guestSrc == "/dev/urandom";
            string msg = urandom ? "PX013_FB_DONE\n" : "PX013_FB_SPLASH_DONE\n";
            int pathSrc = e.RoString(guestSrc);
            int pathMem = e.RoString("/dev/mem");
            int doneMsg = e.RoString(msg);

            e.Addiu(29, 29, -BufSize - 32);
            const int bufOff = 16;

            int failOpenA = -1;
            int failOpenB = -1;
            e.LoadAddr(4, pathSrc);
            e.Li(5, O_RDONLY);
            e.Li(6, 0);
            e.Li(2, NrOpen);
            e.Syscall();
            e.Move(16, 2);
            failOpenA = e.EmitBltz(2);

            e.LoadAddr(4, pathMem);
            e.Li(5, O_RDWR);
            e.Li(6, 0);
            e.Li(2, NrOpen);
            e.Syscall();
            e.Move(17, 2);
            failOpenB = e.EmitBltz(2);

            e.Move(4, 17);
            e.LoadPhys(5, physAddr);
            e.Li(6, SEEK_SET);
            e.Li(2, NrLseek);
            e.Syscall();

            int beqDone = -1;
            if (urandom && byteLimit > 0)
            {
                int blocks = (int)((byteLimit + BufSize - 1) / BufSize);
                e.Li(19, blocks);
            }

            int loop = e.Mark();
            if (urandom && byteLimit > 0)
                beqDone = e.EmitBeq(19, 0);
            e.Move(4, 16);
            e.Move(5, 29);
            e.Addiu(5, 5, bufOff);
            e.Li(6, BufSize);
            e.Li(2, NrRead);
            e.Syscall();
            int eofBranch = -1;
            if (!urandom || byteLimit == 0)
                eofBranch = e.EmitBlez(2);
            e.Move(18, 2);
            e.Move(4, 17);
            e.Move(5, 29);
            e.Addiu(5, 5, bufOff);
            e.Move(6, 18);
            e.Li(2, NrWrite);
            e.Syscall();
            if (urandom && byteLimit > 0)
                e.Addiu(19, 19, -1);
            e.J(loop);

            int afterLoop = e.Mark();
            if (beqDone >= 0)
                e.BindBranch(beqDone, afterLoop);
            if (eofBranch >= 0)
                e.BindBranch(eofBranch, afterLoop);

            e.Li(4, 1);
            e.LoadAddr(5, doneMsg);
            e.Li(6, msg.Length);
            e.Li(2, NrWrite);
            e.Syscall();

            e.Move(4, 16);
            e.Li(2, NrClose);
            e.Syscall();
            e.Move(4, 17);
            e.Li(2, NrClose);
            e.Syscall();
            e.Li(2, NrExit);
            e.Li(4, 0);
            e.Syscall();

            int failExit = e.Mark();
            e.Li(4, 1);
            e.Li(2, NrExit);
            e.Syscall();
            if (failOpenA >= 0)
                e.BindBranch(failOpenA, failExit);
            if (failOpenB >= 0)
                e.BindBranch(failOpenB, failExit);

            return e.Finalize();
        }

        sealed class Emitter
        {
            readonly List<uint> _ins = new();
            readonly List<byte> _ro = new();
            readonly List<(int idx, int target)> _jumpFix = new();

            public int Mark() => _ins.Count;

            public void BindBranch(int insnIdx, int targetIdx)
            {
                int rel = targetIdx - (insnIdx + 1);
                uint op = _ins[insnIdx] & 0xFFFF0000u;
                _ins[insnIdx] = op | ((uint)rel & 0xFFFF);
            }

            public int RoString(string s)
            {
                int off = _ro.Count;
                _ro.AddRange(Encoding.ASCII.GetBytes(s));
                _ro.Add(0);
                while ((_ro.Count & 3) != 0) _ro.Add(0);
                return off;
            }

            readonly List<(int luiIdx, int oriIdx, int reg, int roOff)> _addrFix = new();

            public void LoadAddr(int reg, int roOff)
            {
                int luiIdx = _ins.Count;
                _ins.Add(0x3c000000u | ((uint)reg << 16));
                int oriIdx = _ins.Count;
                _ins.Add(0x34000000u | ((uint)reg << 21) | ((uint)reg << 16));
                _addrFix.Add((luiIdx, oriIdx, reg, roOff));
            }

            public void LoadPhys(int reg, uint phys) => Li(reg, unchecked((int)phys));

            public void Li(int reg, int val)
            {
                ushort hi = (ushort)((val >> 16) & 0xFFFF);
                ushort lo = (ushort)(val & 0xFFFF);
                Lui(reg, hi);
                if (lo != 0) Ori(reg, reg, lo);
            }

            public void Addiu(int rt, int rs, int imm) =>
                _ins.Add(0x24000000u | ((uint)rs << 21) | ((uint)rt << 16) | (ushort)imm);

            public void Lui(int rt, ushort imm) =>
                _ins.Add(0x3c000000u | ((uint)rt << 16) | imm);

            public void Ori(int rt, int rs, ushort imm) =>
                _ins.Add(0x34000000u | ((uint)rs << 21) | ((uint)rt << 16) | imm);

            public void Move(int rd, int rs) => Addu(rd, rs, 0);

            public void Addu(int rd, int rs, int rt) =>
                _ins.Add(0x00000021u | ((uint)rs << 21) | ((uint)rt << 16) | ((uint)rd << 11));

            public void Syscall() => _ins.Add(0x0000000cu);

            public int EmitBeq(int rs, int rt)
            {
                int idx = _ins.Count;
                _ins.Add(0x10000000u | ((uint)rs << 21) | ((uint)rt << 16));
                _ins.Add(0); // branch delay slot
                return idx;
            }

            public int EmitBlez(int rs)
            {
                int idx = _ins.Count;
                _ins.Add(0x06000000u | ((uint)rs << 21));
                _ins.Add(0);
                return idx;
            }

            public int EmitBltz(int rs)
            {
                int idx = _ins.Count;
                _ins.Add(0x04000000u | ((uint)rs << 21));
                _ins.Add(0);
                return idx;
            }

            public void J(int targetInsn)
            {
                _jumpFix.Add((_ins.Count, targetInsn));
                _ins.Add(0);
            }

            public byte[] Finalize()
            {
                foreach (var (idx, target) in _jumpFix)
                    _ins[idx] = 0x08000000u | ((uint)target & 0x03FFFFFFu);
                int textBytes = _ins.Count * 4;
                foreach (var (luiIdx, oriIdx, reg, roOff) in _addrFix)
                {
                    uint abs = LoadVa + (uint)textBytes + (uint)roOff;
                    ushort hi = (ushort)((abs >> 16) & 0xFFFF);
                    ushort lo = (ushort)(abs & 0xFFFF);
                    _ins[luiIdx] = 0x3c000000u | ((uint)reg << 16) | hi;
                    _ins[oriIdx] = 0x34000000u | ((uint)reg << 21) | ((uint)reg << 16) | lo;
                }
                var text = new byte[textBytes];
                for (int i = 0; i < _ins.Count; i++)
                    WriteLe32(text, i * 4, _ins[i]);
                var ro = _ro.ToArray();
                int hdr = 52 + 32;
                var img = new byte[hdr + text.Length + ro.Length];
                WriteElfHeader(img, LoadVa, text.Length + ro.Length, hdr);
                Buffer.BlockCopy(text, 0, img, hdr, text.Length);
                Buffer.BlockCopy(ro, 0, img, hdr + text.Length, ro.Length);
                return img;
            }

            static void WriteLe32(byte[] b, int o, uint v)
            {
                b[o] = (byte)v;
                b[o + 1] = (byte)(v >> 8);
                b[o + 2] = (byte)(v >> 16);
                b[o + 3] = (byte)(v >> 24);
            }

            static void WriteElfHeader(byte[] img, uint loadVa, int filesz, int hdrSize)
            {
                img[0] = 0x7f;
                img[1] = (byte)'E';
                img[2] = (byte)'L';
                img[3] = (byte)'F';
                img[4] = 1;
                img[5] = 1;
                img[6] = 1;
                img[7] = 0;
                img[8] = 0;
                img[9] = 0;
                img[10] = 0;
                img[11] = 0;
                img[12] = 0;
                img[13] = 1;
                img[14] = 0;
                img[15] = 0;
                WriteLe16(img, 0x10, 2);
                WriteLe16(img, 0x12, 8);
                WriteLe32(img, 0x14, 1);
                WriteLe32(img, 0x18, loadVa);
                WriteLe32(img, 0x1c, 52);
                WriteLe32(img, 0x20, 0);
                WriteLe32(img, 0x24, 0x50001006u);
                WriteLe16(img, 0x28, 52);
                WriteLe16(img, 0x2a, 32);
                WriteLe16(img, 0x2c, 1);
                WriteLe16(img, 0x2e, 0);
                WriteLe16(img, 0x30, 0);
                WriteLe16(img, 0x32, 0);
                int ph = 52;
                WriteLe32(img, ph, 1);
                WriteLe32(img, ph + 4, (uint)hdrSize);
                WriteLe32(img, ph + 8, loadVa);
                WriteLe32(img, ph + 12, loadVa);
                WriteLe32(img, ph + 16, (uint)filesz);
                WriteLe32(img, ph + 20, (uint)filesz);
                WriteLe32(img, ph + 24, 7);
                WriteLe32(img, ph + 28, 0x10000);
            }

            static void WriteLe16(byte[] b, int o, ushort v)
            {
                b[o] = (byte)v;
                b[o + 1] = (byte)(v >> 8);
            }
        }
    }
}