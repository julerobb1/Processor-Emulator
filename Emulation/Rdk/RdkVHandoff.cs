using System;
using System.Text;
using ProcessorEmulator.Emulation;

namespace ProcessorEmulator.Emulation.Rdk
{
    public sealed class RdkVBootOptions
    {
        public int MaxSteps = RdkVBootSession.DefaultMaxSteps;
        public string Cmdline = RdkVHandoff.DefaultCmdline;
        public byte[]? Initrd;
        public uint InitrdPhys = RdkVHandoff.DefaultInitrdPhys;
        public bool EarlyVectors = true;
        public int WallSeconds = 180;
        /// <summary>Bytes fed to ttyS0 RX after the / # prompt (append newline if missing).</summary>
        public string? UartIn;
        /// <summary>Non-blocking Console stdin into ttyS0 after / # (ignored when stdin is redirected).</summary>
        public bool UartInteractive;
        /// <summary>After / #, feed a busybox dd that writes urandom into <see cref="RdkFramebuffer.DefaultPhys"/> via /dev/mem.</summary>
        public bool FbMemTest;
        /// <summary>Count guest framebuffer writes from boot (initrd /bin/fbmemtest path).</summary>
        public bool FbCountFromBoot;
        /// <summary>Patch initrd with <see cref="SplashBgra"/> and run /bin/fbsplash at /init.</summary>
        public bool FbGuestSplash;
        /// <summary>Decoded 1280x720 BGRA splash (host-prepared; guest copies into bmem via /dev/mem).</summary>
        public byte[]? SplashBgra;
        /// <summary>PNG snapshot path when the guest framebuffer has writes (optional).</summary>
        public string? FbOut;
        /// <summary>Host GUI / Stop button — checked periodically during the run loop.</summary>
        public Func<bool>? ShouldStop;
        /// <summary>Path to PX013AN squashfs rootfs (runtime only).</summary>
        public string? RootfsPath;
        /// <summary>Attach NAND backing and boot from mtdblock root (no initrd unless <see cref="Initrd"/> set).</summary>
        public bool RootfsBoot;
    }

    // HOST-ASSISTED PX013AN (Linux 3.3.8-2.2 BMIPS) boot-arg / vector / initrd
    // placement. The kernel reads piggy cmdline at VA 0x80827804 and copies it
    // to arcs_cmdline (0x80825628, COMMAND_LINE_SIZE=0x1000). CFE_EPTSEAL is
    // not set: there is no CFE entry to call. Early vectors below 0x80001000
    // are not in the dump; a timer-ack + ERET stub is installed there until
    // trap_init overwrites it.
    public static class RdkVHandoff
    {
        public const string DefaultCmdline = "maxcpus=1 console=ttyS0,115200";
        public const uint PiggyVa = 0x80827804;
        public const uint ArcsCmdlineVa = 0x80825628;
        public const uint CmdlineCap = 0x200;
        // 32 MB: after the ~8.5 MB kernel dump, before bmem reserved at 64 MB.
        public const uint DefaultInitrdPhys = 0x02000000;
        public const uint EarlyHandlerVa = 0x80000300;

        public static string ComposeCmdline(string? user, byte[]? initrd, uint initrdPhys)
        {
            string cmd = string.IsNullOrWhiteSpace(user) ? DefaultCmdline : user.Trim();
            // Carl wanted maxcpus=2 in here. We emulate one core, so it stays at 1.
            if (cmd.IndexOf("maxcpus=", StringComparison.Ordinal) < 0)
                cmd = "maxcpus=1 " + cmd;
            if (cmd.IndexOf("console=", StringComparison.Ordinal) < 0)
                cmd = cmd + " console=ttyS0,115200";
            if (initrd != null && initrd.Length > 0)
            {
                uint va = 0x80000000u | (initrdPhys & 0x1FFFFFFFu);
                if (cmd.IndexOf("rdinit=", StringComparison.Ordinal) < 0)
                    cmd += " rdinit=/init";
                if (cmd.IndexOf("rd_start=", StringComparison.Ordinal) < 0)
                    cmd += " rd_start=0x" + va.ToString("X") + " rd_size=" + initrd.Length;
            }
            if (cmd.Length >= CmdlineCap)
                cmd = cmd.Substring(0, (int)CmdlineCap - 1);
            return cmd;
        }

        public static void WritePiggy(RamDevice ram, string cmdline)
        {
            byte[] raw = Encoding.ASCII.GetBytes(cmdline);
            var buf = new byte[raw.Length + 1];
            Buffer.BlockCopy(raw, 0, buf, 0, raw.Length);
            WriteVa(ram, PiggyVa, buf);
            WriteVa(ram, ArcsCmdlineVa, buf);
        }

        public static void WriteInitrd(RamDevice ram, byte[] initrd, uint phys)
        {
            if (initrd == null || initrd.Length == 0) return;
            if (phys + (uint)initrd.Length > ram.Size)
                throw new ArgumentException("initrd does not fit at phys 0x" + phys.ToString("X8"));
            ram.LoadData(phys, initrd);
        }

        // MIPS32 LE: j EarlyHandlerVa / nop at BEV=0 vectors, then a CP0
        // timer-ack + ERET body. trap_init memcpy of except_vec* replaces the
        // jumps; the body sits at 0x80000300 (dump starts at 0x80001000).
        public static void InstallEarlyVectors(RamDevice ram)
        {
            // Q: why did you do this?
            // A: I have no clue. you'd have to ask past me.
            uint j = 0x08000000u | ((EarlyHandlerVa >> 2) & 0x03FFFFFFu);
            WriteVecWord(ram, 0x000, j);
            WriteVecWord(ram, 0x004, 0);
            WriteVecWord(ram, 0x180, j);
            WriteVecWord(ram, 0x184, 0);
            WriteVecWord(ram, 0x200, j);
            WriteVecWord(ram, 0x204, 0);
            WriteVecWord(ram, 0x380, j);
            WriteVecWord(ram, 0x384, 0);

            uint p = EarlyHandlerVa & 0x1FFFFFFFu;
            // mfc0 k0, Cause
            ram.Write32(p + 0x00, 0x401A6800u);
            // andi k1, k0, 0x7C
            ram.Write32(p + 0x04, 0x335B007Cu);
            // bne k1, zero, +6 -> non-int eret at handler+0x24
            ram.Write32(p + 0x08, 0x17600006u);
            ram.Write32(p + 0x0C, 0);
            // mfc0 k0, Count
            ram.Write32(p + 0x10, 0x401A4800u);
            // addiu k0, k0, 0x2710
            ram.Write32(p + 0x14, 0x275A2710u);
            // mtc0 k0, Compare (acks IP7)
            ram.Write32(p + 0x18, 0x409A5800u);
            // eret
            ram.Write32(p + 0x1C, 0x42000018u);
            ram.Write32(p + 0x20, 0);
            // non-int: eret
            ram.Write32(p + 0x24, 0x42000018u);
            ram.Write32(p + 0x28, 0);
        }

        public static bool IsEmptyVectorPc(uint pc) =>
            pc == 0x80000000u || pc == 0x80000180u || pc == 0x80000200u || pc == 0x80000380u;

        static void WriteVecWord(RamDevice ram, uint phys, uint le) => ram.Write32(phys, le);

        static void WriteVa(RamDevice ram, uint va, byte[] data)
        {
            uint phys = va & 0x1FFFFFFFu;
            ram.LoadData(phys, data);
        }
    }
}
