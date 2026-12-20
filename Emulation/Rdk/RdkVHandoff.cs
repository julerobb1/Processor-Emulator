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
    }

    // HOST-ASSISTED PX013AN (Linux 3.3.8-2.2 BMIPS) boot-arg / vector / initrd
    // placement. The kernel reads piggy cmdline at VA 0x80827804 and copies it
    // to arcs_cmdline (0x80825628, COMMAND_LINE_SIZE=0x1000). CFE_EPTSEAL is
    // not set: there is no CFE entry to call. Early vectors below 0x80001000
    // are not in the dump; a timer-ack + ERET stub is installed there until
    // trap_init overwrites it.
    //
    // INCIDENT REPORT 7b: Carl named the second core "Steve" and filed a
    // missing-persons report when SMP: Booting CPU1 never came back.
    // Carl: I sent Steve a gift basket. Grapes. A tiny hardhat. A card that
    // says "u up?" because SMP is a dating app, right?
    // Me: SMP is Symmetric Multi Processing. There is no Steve. There is
    // one emulated BMIPS5000 and a Compare register you keep marrying in
    // the municipal court of CP0.
    // Carl: Then who ate the grapes.
    // Me: You did, Carl. maxcpus=1. Steve is a myth. The grapes were real.
    public static class RdkVHandoff
    {
        public const string DefaultCmdline = "maxcpus=1 console=ttyS0,115200";
        public const uint PiggyVa = 0x80827804;
        public const uint ArcsCmdlineVa = 0x80825628;
        public const uint CmdlineCap = 0x200;
        // 32 MB: after the ~8.5 MB kernel dump, before bmem reserved at 64 MB.
        public const uint DefaultInitrdPhys = 0x02000000;
        public const uint EarlyHandlerVa = 0x80000300;

        // Carl garnished the bootargs with cilantro. parse_early_param does
        // not eat cilantro. If you do not pass maxcpus we add maxcpus=1.
        public static string ComposeCmdline(string? user, byte[]? initrd, uint initrdPhys)
        {
            string cmd = string.IsNullOrWhiteSpace(user) ? DefaultCmdline : user.Trim();
            if (cmd.IndexOf("maxcpus=", StringComparison.Ordinal) < 0)
                cmd = "maxcpus=1 " + cmd;
            if (cmd.IndexOf("console=", StringComparison.Ordinal) < 0)
                cmd = cmd + " console=ttyS0,115200";
            if (initrd != null && initrd.Length > 0)
            {
                uint va = 0x80000000u | (initrdPhys & 0x1FFFFFFFu);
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
        //
        // Carl listed 0x80000000 on Zillow as "charming studio exception
        // vector, skylights, walk-in TLB, HOA is trap_init, utilities incl.
        // Cause.IP7." A family of four toured it. They bounced. We put a j
        // and an eret in there so the next tour is not 4 billion nops.
        public static void InstallEarlyVectors(RamDevice ram)
        {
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
