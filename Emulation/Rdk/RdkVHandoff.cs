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
        // HOST-ASSISTED: copy embedded DTB out of the kernel blob so bootargs can grow.
        public const uint ExternalDtbPhys = 0x09F00000;
        public const uint ExternalDtbMax = 128 * 1024;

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

        // Linux 4.1.51 BMIPS (pre-UHI bmips/setup.c): a0=0, a1=-1, a2=DTB physical
        // (see Documentation/arm/Booting). Patch embedded /chosen/bootargs in place.
        public const uint BmipsDtbBootA1 = 0xFFFFFFFFu;
        public static uint InstallExternalDtb(RamDevice ram, byte[] kernel, uint embedPhys, uint embedLen, string cmdline)
        {
            if (embedLen == 0 || embedPhys + embedLen > kernel.Length || embedLen > ExternalDtbMax)
                throw new ArgumentException("invalid embedded DTB");
            var dtb = new byte[embedLen + 1024];
            Buffer.BlockCopy(kernel, (int)embedPhys, dtb, 0, (int)embedLen);
            if (!TryPatchFdtBootargs(dtb, (int)embedLen, cmdline)
                && !TryPatchDtbBootargsSubstring(dtb, (int)embedLen, cmdline))
                throw new InvalidOperationException("embedded DTB missing /chosen bootargs");
            int newTotal = ReadBe32(dtb, 4);
            if (newTotal > dtb.Length) throw new InvalidOperationException("grown DTB oversized");
            if (ExternalDtbPhys + (uint)newTotal > ram.Size)
                throw new ArgumentException("external DTB does not fit");
            var outBlob = new byte[newTotal];
            Buffer.BlockCopy(dtb, 0, outBlob, 0, newTotal);
            ram.LoadData(ExternalDtbPhys, outBlob);
            return 0x80000000u + ExternalDtbPhys;
        }

        internal static bool TryPatchDtbBootargsSubstring(byte[] dtb, int embedLen, string cmdline)
        {
            byte[] seed = Encoding.ASCII.GetBytes("console=ttyS0,115200");
            int idx = LinuxImage.IndexOf(dtb, seed, 0);
            if (idx < 0 || idx >= embedLen) return false;
            byte[] raw = Encoding.ASCII.GetBytes(cmdline);
            int tail = embedLen - idx;
            if (raw.Length + 1 > tail) return false;
            for (int i = 0; i < raw.Length; i++) dtb[idx + i] = raw[i];
            dtb[idx + raw.Length] = 0;
            for (int i = raw.Length + 1; i < tail && dtb[idx + i] != 0; i++)
                dtb[idx + i] = 0;
            return true;
        }

        internal static bool TryPatchFdtBootargs(byte[] dtb, int embedLen, string cmdline)
        {
            if (embedLen < 40 || embedLen > dtb.Length) return false;
            if (ReadBe32(dtb, 0) != unchecked((int)0xD00DFEED)) return false;
            int offStruct = ReadBe32(dtb, 8);
            int offStrings = ReadBe32(dtb, 12);
            if (offStrings <= offStruct || offStrings > embedLen) return false;
            int structEnd = offStrings;
            byte[] raw = Encoding.ASCII.GetBytes(cmdline);
            if (raw.Length >= 512) raw = raw.AsSpan(0, 511).ToArray();
            int pos = 0;
            while (offStruct + pos + 12 <= structEnd)
            {
                int token = ReadBe32(dtb, offStruct + pos);
                if (token == 0x00000003)
                {
                    int len = ReadBe32(dtb, offStruct + pos + 4);
                    int nameOff = (int)ReadBe32(dtb, offStruct + pos + 8);
                    int valOff = offStruct + pos + 12;
                    string name = ReadCString(dtb, offStrings + nameOff);
                    int propEnd = valOff + ((len + 3) & ~3);
                    int nextPos = pos + 12 + ((len + 3) & ~3);
                    if (name != "bootargs")
                    {
                        pos = nextPos;
                        continue;
                    }
                    int newLen = Math.Max(len, raw.Length + 1);
                    int grow = newLen - len;
                    if (grow > 0)
                    {
                        int tail = embedLen - propEnd;
                        if (embedLen + grow > dtb.Length) return false;
                        Buffer.BlockCopy(dtb, propEnd, dtb, propEnd + grow, tail);
                        WriteBe32(dtb, 4, embedLen + grow);
                        WriteBe32(dtb, offStruct + pos + 4, newLen);
                        if (offStrings >= propEnd)
                            WriteBe32(dtb, 12, offStrings + grow);
                    }
                    for (int i = 0; i < raw.Length; i++)
                        dtb[valOff + i] = raw[i];
                    dtb[valOff + raw.Length] = 0;
                    for (int i = raw.Length + 1; i < newLen; i++)
                        dtb[valOff + i] = 0;
                    return true;
                }
                if (token == 0x00000001)
                {
                    pos += 4;
                    int end = Array.IndexOf(dtb, (byte)0, offStruct + pos);
                    if (end < 0) return false;
                    int nameLen = end - (offStruct + pos) + 1;
                    pos += nameLen;
                    pos = (pos + 3) & ~3;
                }
                else if (token == 0x00000002) pos += 4;
                else if (token == 0x00000004) pos += 4; // FDT_NOP
                else if (token == 0x00000009) break;
                else return false;
            }
            return false;
        }

        internal static bool TryPatchFdtInitrd(byte[] dtb, int embedLen, uint initrdPhys, int initrdLen)
        {
            if (initrdLen <= 0 || embedLen < 40) return false;
            if (ReadBe32(dtb, 0) != unchecked((int)0xD00DFEED)) return false;
            int offStruct = ReadBe32(dtb, 8);
            int offStrings = ReadBe32(dtb, 12);
            if (offStrings <= offStruct || offStrings > embedLen) return false;
            int structEnd = offStrings;
            int pos = 0;
            while (offStruct + pos + 12 <= structEnd)
            {
                int token = ReadBe32(dtb, offStruct + pos);
                if (token == 0x00000003)
                {
                    int len = ReadBe32(dtb, offStruct + pos + 4);
                    int nameOff = (int)ReadBe32(dtb, offStruct + pos + 8);
                    int valOff = offStruct + pos + 12;
                    string name = ReadCString(dtb, offStrings + nameOff);
                    int nextPos = pos + 12 + ((len + 3) & ~3);
                    if (name == "linux,initrd-start" && len >= 4)
                    {
                        WriteBe32(dtb, valOff, (int)initrdPhys);
                        return true;
                    }
                    if (name == "linux,initrd-end" && len >= 4)
                    {
                        WriteBe32(dtb, valOff, (int)(initrdPhys + (uint)initrdLen));
                    }
                    pos = nextPos;
                    continue;
                }
                if (token == 0x00000001)
                {
                    pos += 4;
                    int end = Array.IndexOf(dtb, (byte)0, offStruct + pos);
                    if (end < 0) return false;
                    pos += end - (offStruct + pos) + 1;
                    pos = (pos + 3) & ~3;
                }
                else if (token == 0x00000002) pos += 4;
                else if (token == 0x00000004) pos += 4;
                else if (token == 0x00000009) break;
                else return false;
            }
            return false;
        }

        static void WriteBe32(byte[] d, int o, int v)
        {
            d[o] = (byte)(v >> 24);
            d[o + 1] = (byte)(v >> 16);
            d[o + 2] = (byte)(v >> 8);
            d[o + 3] = (byte)v;
        }

        // libfdt fdt32_sum over the first 36 bytes (checksum field zeroed).
        public static void FdtFixHeaderChecksum(byte[] dtb)
        {
            if (dtb.Length < 40 || ReadBe32(dtb, 0) != unchecked((int)0xD00DFEED)) return;
            if (ReadBe32(dtb, 20) < 17) return;
            WriteBe32(dtb, 36, 0);
            uint sum = 0;
            for (int i = 0; i < 36; i += 4)
                sum += (uint)ReadBe32(dtb, i);
            WriteBe32(dtb, 36, (int)~sum);
        }

        static string ReadCString(byte[] d, int off)
        {
            if (off < 0 || off >= d.Length) return "";
            int end = off;
            while (end < d.Length && d[end] != 0) end++;
            return Encoding.ASCII.GetString(d, off, end - off);
        }

        static int ReadBe32(byte[] d, int o) => (d[o] << 24) | (d[o + 1] << 16) | (d[o + 2] << 8) | d[o + 3];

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
        // HOST-ASSISTED: jal 0x803AED1C at 0x80000040 is a tuned strcmp path that
        // expects firmware register state ($22/$23/$7). Skip it; beq $2,$0 -> 0x800000AC.
        // jalr $16 at 0x800000BC is a NULL CFE stub without real firmware; jump to the
        // BMIPS DT "CPU0 ready" block at 0x8000026C instead (then j 0x80137130).
        // BMIPS DT entry (head falls through here with a0/a1=memsize, gp+0x10=FDT).
        public const uint Px022HeadMainPathVa = 0x8000026Cu;
        public const uint Px022StartKernelVa = 0x80137130u;
        public const uint Px022KernelEntryVa = 0x8079D0B0u;
        public const uint Px022StartKernelSetupVa = 0x8078D124u; // lui $gp; j start_kernel @ 0x8095C744
        public const uint Px022FwSyncVa = 0x80925588u; // head lbu gate word (bit0)
        public const uint Px022FwReadyByteVa = 0x80A12038u; // second firmware-ready byte
        public const uint Px022EarlyExcVa = 0x80000FC0u;
        public const uint Px022TlbRefillVa = 0x80016110u; // in-image tlbwr refill (copied target for vec0)
        public const uint Px022CfeStubVa = 0x80000F80u;
        public const uint Px022BootParamsPhys = 0x09F10000u;
        // Pace PX022 + Linux 4.1 bmips plat_mem_setup: fw_arg0..3 (.bss) and CFE scratch at 0x80a12364.
        public const uint Px022FwArg0Phys = 0x093DFC8u;
        public const uint Px022FwScratchA3Phys = 0x0A12364u;

        /// <summary>
        /// PX022 vmlinux dump: many R_MIPS_CALL16 sites jal into GOT/rodata at ~0x807ac800. Install
        /// lw/jr trampolines at each hot slot (pointer at slot+0x10 or +0xa8).
        /// </summary>
        public static void InstallPx022GotTrampolines(RamDevice ram, byte[] kernel)
        {
            var slots = new System.Collections.Generic.HashSet<uint>();
            for (int o = 0; o + 4 <= kernel.Length; o += 4)
            {
                uint w = ReadLe32Kernel(kernel, 0x80000000u + (uint)o);
                if ((w >> 26) != 3) continue;
                uint t = ((w & 0x3FFFFFFu) << 2) | 0x80000000u;
                if (t >= 0x807AC800u && t <= 0x807AD000u)
                    slots.Add(t);
            }
            foreach (uint slot in slots)
            {
                uint ptrField = TryResolvePx022GotPointerField(kernel, slot);
                if (ptrField != 0)
                    WritePx022GotTrampolineAt(ram, slot, ptrField);
            }
        }

        static uint TryResolvePx022GotPointerField(byte[] k, uint slotVa)
        {
            foreach (uint off in new uint[] { 0x4, 0x10, 0xa8, 0x20, 0x30, 0x18, 0x28, 0x8, 0xc })
            {
                uint field = slotVa + off;
                uint target = ReadLe32Kernel(k, field);
                if (target < 0x80100000 || target >= 0x80A00000) continue;
                uint op = ReadLe32Kernel(k, target);
                int top = (int)(op >> 26);
                if (top is 0x0F or 0x23 or 0x27 or 0x09 or 0x0D or 0x03 or 0x2B or 0x04 or 0x05)
                    return field;
            }
            return 0;
        }

        static void WritePx022GotTrampolineAt(RamDevice ram, uint slotVa, uint ptrFieldVa)
        {
            uint p = slotVa & 0x1FFFFFFFu;
            uint hi = ptrFieldVa >> 16;
            uint lo = ptrFieldVa & 0xFFFFu;
            ram.Write32(p + 0, (0x0Fu << 26) | (1 << 21) | hi);
            ram.Write32(p + 4, (0x23u << 26) | (1 << 21) | (25 << 16) | lo);
            ram.Write32(p + 8, 0x03200008u);
            ram.Write32(p + 12, 0u);
        }

        static uint ReadLe32Kernel(byte[] k, uint va)
        {
            int o = (int)(va - 0x80000000u);
            if (o < 0 || o + 4 > k.Length) return 0;
            return (uint)(k[o] | (k[o + 1] << 8) | (k[o + 2] << 16) | (k[o + 3] << 24));
        }

        /// <summary>After boot, scan kernel DRAM for printk text (e.g. when UART MMIO was on the wrong port).</summary>
        public static string ScanPrintkLines(RamDevice ram, uint physStart = 0, uint physEnd = 0x10000000)
        {
            const int chunk = 65536;
            byte[][] needles =
            {
                Encoding.ASCII.GetBytes("mem=512M"),
                Encoding.ASCII.GetBytes("Calibrating delay loop"),
                Encoding.ASCII.GetBytes("Built 1 zonelists"),
                Encoding.ASCII.GetBytes("Kernel command line:"),
                Encoding.ASCII.GetBytes("Memory:"),
                Encoding.ASCII.GetBytes("Linux version 4.1.51"),
            };
            var hits = new System.Collections.Generic.List<string>();
            const uint rodataVersionPhys = 0x007A3050;
            for (uint p = physStart; p < physEnd && hits.Count < 6; p += (uint)chunk)
            {
                int len = (int)Math.Min(chunk, physEnd - p);
                if (p + (uint)len > ram.Size) break;
                byte[] buf = new byte[len];
                Buffer.BlockCopy(ram.Memory, (int)p, buf, 0, len);
                foreach (byte[] needle in needles)
                {
                    if (len < needle.Length) continue;
                    int idx = 0;
                    while (idx < buf.Length - needle.Length && hits.Count < 6)
                    {
                        int j = System.Array.IndexOf(buf, needle[0], idx);
                        if (j < 0 || j + needle.Length > buf.Length) break;
                        bool ok = true;
                        for (int i = 1; i < needle.Length; i++)
                            if (buf[j + i] != needle[i]) { ok = false; break; }
                        if (ok)
                        {
                            uint phys = p + (uint)j;
                            if (needle[0] == (byte)'L' && phys == rodataVersionPhys)
                            {
                                idx = j + 1;
                                continue;
                            }
                            int end = j;
                            while (end < buf.Length && buf[end] != 0 && buf[end] != 10) end++;
                            string line = Encoding.ASCII.GetString(buf, j, Math.Min(end - j, 240));
                            hits.Add("0x" + phys.ToString("X8") + ":" + line);
                        }
                        idx = j + 1;
                    }
                }
            }
            return hits.Count == 0 ? "" : string.Join(" | ", hits);
        }

        public static void WritePx022BmipsFwArgs(RamDevice ram, uint dtbPhys)
        {
            ram.Write32(Px022FwArg0Phys, 0);
            ram.Write32(Px022FwArg0Phys + 4, BmipsDtbBootA1);
            ram.Write32(Px022FwArg0Phys + 8, dtbPhys);
            ram.Write32(Px022FwArg0Phys + 12, 0);
            ram.Write32(Px022FwScratchA3Phys, 0);
            ram.Write32(Px022FwScratchA3Phys + 4, dtbPhys);
            ram.Write32(Px022FwScratchA3Phys + 8, BmipsDtbBootA1);
            ram.Write32(Px022FwScratchA3Phys + 12, 0);
        }

        public static void WritePx022FirmwareGates(RamDevice ram)
        {
            ram.Write32(Px022FwSyncVa & 0x1FFFFFFFu, 1);
            ram.Write8(Px022FwReadyByteVa & 0x1FFFFFFFu, 1);
            ram.Write8(0x0A12000u, 0); // clear @0x80a12000 -> jalr bypass; j @0xBC -> CPU0 block
        }

        public static void WritePx022BootParams(RamDevice ram, uint fdtKseg)
        {
            ram.LoadData(Px022BootParamsPhys, new byte[768]);
            ram.Write32(Px022BootParamsPhys, fdtKseg);
            ram.Write32(Px022BootParamsPhys + 0x10, fdtKseg);
        }

        public static void SeedPx022BootTlb(CP0 cp0)
        {
            for (int i = 0; i < 32; i++)
            {
                uint page = (uint)(i << 13);
                cp0.EntryHi = page;
                cp0.EntryLo0 = ((page >> 12) << 6) | 6u;
                cp0.EntryLo1 = (((page + 0x1000) >> 12) << 6) | 6u;
                cp0.WriteRegister(5, 0);
                cp0.WriteRegister(0, (uint)i);
                cp0.WriteTLBEntryIndexed();
            }
        }

        /// <summary>Zero BMIPS CFE stack frame head.S passes into 0x80137130.</summary>
        public static void SeedPx022FirmwareStack(RamDevice ram, uint spKseg)
        {
            uint phys = spKseg & 0x1FFFFFFFu;
            if (phys + 512 <= ram.Size)
                ram.LoadData(phys, new byte[512]);
        }

        public static void WritePx022CfeStub(RamDevice ram)
        {
            uint p = Px022CfeStubVa & 0x1FFFFFFFu;
            ram.Write32(p + 0, 0x03E00008u); // jr $31
            ram.Write32(p + 4, 0x00000000u);
        }

        public static void PatchPx022EarlyHead(RamDevice ram)
        {
            WriteVecWord(ram, 0x040, 0x1000001Au); // beq $zero,$zero,+26 -> 0x800000AC
            uint jMain = 0x08000000u | ((Px022HeadMainPathVa >> 2) & 0x03FFFFFFu);
            WriteVecWord(ram, 0x0BC, jMain);     // was jalr $16 -> 0x8000026C
            // Skip FW initcall setup jals into .init.text rodata; keep rest of head.S flow.
            WriteVecWord(ram, 0x1B0, 0u);
            WriteVecWord(ram, 0x1B4, 0u);
            WriteVecWord(ram, 0x214, 0u);
            WriteVecWord(ram, 0x218, 0u);
            // Skip BMIPS cache flush / FW-sync poll; land on firmware-ready lbu -> j 0x80137130.
            WriteVecWord(ram, 0x298, 0x10000009u); // beq $0,$0,+9 -> 0x800002C0 (lui+lbu gate)
            WriteVecWord(ram, 0x2BC, 0u);          // nop (was bne $2,$0 away from start path)
            // CPU0 path: preserve firmware args through strcmp bypass ($17=a1, $16=a2).
            WriteVecWord(ram, 0x270, 0x00C63021u); // addu $6,$6,$0
            WriteVecWord(ram, 0x280, 0x00B52025u); // or $17,$5,$0
            WriteVecWord(ram, 0x284, 0x00D63025u); // or $16,$6,$0
            WriteVecWord(ram, 0x2D8, 0x24040000u); // addiu $4,$0,0 (BMIPS DTB boot arg0)
            WriteVecWord(ram, 0x2DC, 0x00C08025u); // or $16,$6,$0 (a2 phys, not stale stack)
            WriteVecWord(ram, 0x2E0, 0x00A58025u); // or $17,$5,$0 (a1 = -1)
            uint jSk = 0x08000000u | ((Px022StartKernelSetupVa >> 2) & 0x03FFFFFFu);
            WriteVecWord(ram, 0x2E8, jSk); // skip blocking CFE wait → kernel DT entry
            InstallPx022IntVectors(ram);
            InstallPx022TlbRefillVector(ram);
            WritePx022CfeStub(ram);
        }

        static void InstallPx022TlbRefillVector(RamDevice ram)
        {
            uint j = 0x08000000u | ((Px022TlbRefillVa >> 2) & 0x03FFFFFFu);
            WriteVecWord(ram, 0x000, j);
            WriteVecWord(ram, 0x004, 0);
        }

        // INT/IRQ vectors at 0x180/200/380 -> timer ack; vec0 -> in-image tlb refill.
        static void InstallPx022IntVectors(RamDevice ram)
        {
            uint j = 0x08000000u | ((Px022EarlyExcVa >> 2) & 0x03FFFFFFu);
            WriteVecWord(ram, 0x180, j);
            WriteVecWord(ram, 0x184, 0);
            WriteVecWord(ram, 0x200, j);
            WriteVecWord(ram, 0x204, 0);
            WriteVecWord(ram, 0x380, j);
            WriteVecWord(ram, 0x384, 0);
            uint p = Px022EarlyExcVa & 0x1FFFFFFFu;
            ram.Write32(p + 0x00, 0x401A6800u);
            ram.Write32(p + 0x04, 0x335B007Cu);
            ram.Write32(p + 0x08, 0x17600006u);
            ram.Write32(p + 0x0C, 0);
            ram.Write32(p + 0x10, 0x401A4800u);
            ram.Write32(p + 0x14, 0x275A2710u);
            ram.Write32(p + 0x18, 0x409A5800u);
            ram.Write32(p + 0x1C, 0x42000018u);
            ram.Write32(p + 0x20, 0);
            ram.Write32(p + 0x24, 0x42000018u);
            ram.Write32(p + 0x28, 0);
        }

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

        public static bool IsPx022EarlyVectorPc(uint pc) =>
            pc == 0x80000180u || pc == 0x80000200u || pc == 0x80000380u;

        static void WriteVecWord(RamDevice ram, uint phys, uint le) => ram.Write32(phys, le);

        static void WriteVa(RamDevice ram, uint va, byte[] data)
        {
            uint phys = va & 0x1FFFFFFFu;
            ram.LoadData(phys, data);
        }
    }
}
