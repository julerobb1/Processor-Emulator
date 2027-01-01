using System;
using ProcessorEmulator.Core;
using ProcessorEmulator.Emulation;

namespace ProcessorEmulator.Emulation.Rdk
{
    // Tiny MIPS32r2 / BMIPS ISA checks used by Linux 3.3 userspace (syscall,
    // rdhwr TLS, ext/ins, EI/DI, ERET to KUSEG, user-mode kseg AdEL). No firmware.
    public static class Mips32LinuxIsa
    {
        static uint R(uint fn, uint rs, uint rt, uint rd, uint sh = 0) =>
            (rs << 21) | (rt << 16) | (rd << 11) | (sh << 6) | fn;
        static uint I(uint op, uint rs, uint rt, uint imm) =>
            (op << 26) | (rs << 21) | (rt << 16) | (imm & 0xFFFFu);
        static uint Cop0Rs(uint rs, uint rt, uint rd, uint fn = 0, uint extra = 0) =>
            (0x10u << 26) | (rs << 21) | (rt << 16) | (rd << 11) | extra | fn;

        public static string RunAll()
        {
            string a = TestSyscallException();
            string b = TestRdhwrExtIns();
            string c = TestEiDiEretUserTlb();
            string d = TestUserKsegAdel();
            string e = TestRotr();
            string f = TestBgezalLink();
            string g = TestLdSoStart();
            string h = TestRamAlias();
            string i = TestUserPfnFold();
            return a + "; " + b + "; " + c + "; " + d + "; " + e + "; " + f + "; " + g + "; " + h + "; " + i;
        }

        static (MipsCpuEmulator cpu, CP0 cp0, RamDevice ram) Make(uint ramSize = 0x200000)
        {
            MipsCpuEmulator.Mips32Ext = true;
            CP0.HonorPageMask = true;
            MipsBus.NoCeHooks = true;
            CP0.SelRegs.Clear();
            var cp0 = new CP0();
            var bus = new MipsBus(cp0) { IsBigEndian = false };
            var ram = new RamDevice(0, ramSize);
            bus.AddDevice(ram);
            var cpu = new MipsCpuEmulator(bus, cp0);
            for (int r = 1; r < 32; r++) cpu.SetRegister(r, 0);
            cp0.Status = 0x10000000; // CU0, kernel, BEV=0
            return (cpu, cp0, ram);
        }

        static void Put(RamDevice ram, uint va, params uint[] words)
        {
            uint phys = va & 0x1FFFFFFFu;
            for (int i = 0; i < words.Length; i++)
                ram.Write32(phys + (uint)(i * 4), words[i]);
        }

        static string TestSyscallException()
        {
            var (cpu, cp0, ram) = Make();
            uint pc = 0x80001000;
            Put(ram, pc, 0x0000000Cu, 0x00000000u); // syscall; nop
            cpu.SetRegister(MipsCpuEmulator.Register.PC, pc);
            cpu.SetRegister(2, 4000); // Linux __NR_exit-ish
            uint got = 0, epc = 0;
            MipsCpuEmulator.ExcHook = (code, e, bad) => { if (got == 0) { got = code; epc = e; } };
            try { cpu.Step(1); }
            finally { MipsCpuEmulator.ExcHook = null; }
            if (got != 8) throw new Exception("syscall ExcCode=" + got);
            if (epc != pc) throw new Exception("syscall EPC=0x" + epc.ToString("X8"));
            if (cpu.ProgramCounter != 0x80000180u)
                throw new Exception("syscall vector pc=0x" + cpu.ProgramCounter.ToString("X8"));
            if ((cp0.Status & 2) == 0) throw new Exception("syscall did not set EXL");
            return "syscall->8";
        }

        static string TestRdhwrExtIns()
        {
            var (cpu, cp0, ram) = Make();
            CP0.SelRegs[4 * 8 + 2] = 0xAABBCCDDu; // UserLocal
            cp0.WriteRegister(7, 1u << 29); // HWREna UserLocal
            cpu.SetRegister(5, 0xF00FF00Fu); // a1
            cpu.SetRegister(6, 0x12u);       // a2
            uint pc = 0x80001000;
            // ext a0, a1, 8, 16  => bits 8..23 of a1 = 0x0FF0
            uint ext = (0x1Fu << 26) | (5 << 21) | (4 << 16) | (15 << 11) | (8 << 6) | 0x00;
            // ins a0, a2, 0, 8   => low 8 of a0 become 0x12
            uint ins = (0x1Fu << 26) | (6 << 21) | (4 << 16) | (7 << 11) | (0 << 6) | 0x04;
            // rdhwr v1, $29
            uint rdh = (0x1Fu << 26) | (0 << 21) | (3 << 16) | (29 << 11) | 0x3B;
            // seb t0, a1 (rd=a1=5, rt=t0=8, shamt=16)
            uint seb = (0x1Fu << 26) | (8 << 16) | (5 << 11) | (16 << 6) | 0x20;
            Put(ram, pc, ext, ins, rdh, seb, 0);
            cpu.SetRegister(MipsCpuEmulator.Register.PC, pc);
            cpu.Step(4);
            uint a0 = cpu.GetRegister(4);
            if (a0 != 0x00000F12)
                throw new Exception("ext/ins a0=0x" + a0.ToString("X8"));
            uint v1 = cpu.GetRegister(3);
            if (v1 != 0xAABBCCDDu)
                throw new Exception("rdhwr UserLocal=0x" + v1.ToString("X8"));
            uint t0 = cpu.GetRegister(8);
            if (t0 != 0x0000000Fu)
                throw new Exception("seb t0=0x" + t0.ToString("X8"));
            return "rdhwr+ext/ins+seb";
        }

        static string TestEiDiEretUserTlb()
        {
            var (cpu, cp0, ram) = Make();
            // Map KUSEG 0x00020000 -> phys 0x00020000, 4K, D+V+G
            uint user = 0x00020000;
            cp0.EntryHi = user;
            cp0.EntryLo0 = (0x20u << 6) | 7u; // PFN 0x20 = phys 0x20000, DVG
            cp0.EntryLo1 = 0;
            cp0.WriteRegister(0, 0); // Index
            cp0.WriteRegister(5, 0); // PageMask 4K
            cp0.WriteTLBEntryIndexed();

            Put(ram, user, 0x0000000Cu, 0x00000000u); // syscall; nop
            // Kernel vector: b .
            Put(ram, 0x80000180, 0x1000FFFFu, 0);

            // EI then DI: 0x41606020 / 0x41606000 (rt=0, rd=12)
            uint ei = Cop0Rs(0x0B, 0, 12, 0, 1u << 5);
            uint di = Cop0Rs(0x0B, 0, 12, 0, 0);
            uint pc = 0x80001000;
            Put(ram, pc, ei, di);
            cpu.SetRegister(MipsCpuEmulator.Register.PC, pc);
            cpu.Step(1);
            if ((cp0.Status & 1) == 0) throw new Exception("EI did not set IE");
            cpu.Step(1);
            if ((cp0.Status & 1) != 0) throw new Exception("DI did not clear IE");

            // ERET to user: KSU=user, EXL=1, then eret
            cp0.EPC = user;
            cp0.Status = 0x10000010u | 2u; // CU0 + KSU=user + EXL
            Put(ram, 0x80001020, 0x42000018u, 0); // eret; nop
            cpu.SetRegister(MipsCpuEmulator.Register.PC, 0x80001020);
            cpu.Step(1);
            if (cpu.ProgramCounter != user)
                throw new Exception("ERET user pc=0x" + cpu.ProgramCounter.ToString("X8"));
            if (!cp0.IsUserMode) throw new Exception("ERET left kernel Status=0x" + cp0.Status.ToString("X8"));

            uint got = 0, epc = 0;
            MipsCpuEmulator.ExcHook = (code, e, bad) => { if (got == 0) { got = code; epc = e; } };
            try { cpu.Step(4); }
            finally { MipsCpuEmulator.ExcHook = null; }
            if (got != 8) throw new Exception("user syscall ExcCode=" + got);
            if (epc != user) throw new Exception("user syscall EPC=0x" + epc.ToString("X8"));
            if (cpu.ProgramCounter != 0x80000180u)
                throw new Exception("user syscall vector=0x" + cpu.ProgramCounter.ToString("X8"));
            return "ei/di/eret-user-syscall";
        }

        static string TestUserKsegAdel()
        {
            var (cpu, cp0, ram) = Make();
            uint user = 0x00020000;
            cp0.EntryHi = user;
            cp0.EntryLo0 = (0x20u << 6) | 7u;
            cp0.EntryLo1 = 0;
            cp0.WriteRegister(0, 0);
            cp0.WriteRegister(5, 0);
            cp0.WriteTLBEntryIndexed();
            // lw t0, 0($zero)  — $zero is kseg? 0x00000000 is kuseg page 0, unmapped.
            // Use lui t0, 0x8000; lw t1, 0(t0)  to hit kseg0 from user.
            Put(ram, user,
                I(0x0F, 0, 8, 0x8000), // lui t0, 0x8000
                I(0x23, 8, 9, 0),      // lw t1, 0(t0)
                0);
            Put(ram, 0x80000180, 0x1000FFFFu, 0);
            cp0.EPC = user;
            cp0.Status = 0x10000010u | 2u;
            Put(ram, 0x80001020, 0x42000018u, 0);
            cpu.SetRegister(MipsCpuEmulator.Register.PC, 0x80001020);
            cpu.Step(1);
            uint got = 0, bad = 0;
            MipsCpuEmulator.ExcHook = (code, e, b) => { if (got == 0) { got = code; bad = b; } };
            try { cpu.Step(8); }
            finally { MipsCpuEmulator.ExcHook = null; }
            if (got != 4) throw new Exception("user kseg AdEL code=" + got);
            if (bad != 0x80000000u) throw new Exception("user kseg BadVA=0x" + bad.ToString("X8"));
            return "user-kseg-AdEL";
        }

        static string TestRotr()
        {
            var (cpu, cp0, ram) = Make();
            cpu.SetRegister(5, 0x12345678); // a1
            cpu.SetRegister(6, 8);          // a2
            uint pc = 0x80001000;
            // rotr a0, a1, 8  : SPECIAL rs=1 rt=5 rd=4 sa=8 funct=2
            uint rotr = R(0x02, 1, 5, 4, 8);
            // rotrv t0, a1, a2 : SPECIAL rs=6 rt=5 rd=8 sa=1 funct=6
            uint rotrv = R(0x06, 6, 5, 8, 1);
            Put(ram, pc, rotr, rotrv, 0);
            cpu.SetRegister(MipsCpuEmulator.Register.PC, pc);
            cpu.Step(2);
            uint a0 = cpu.GetRegister(4);
            uint t0 = cpu.GetRegister(8);
            if (a0 != 0x78123456) throw new Exception("rotr a0=0x" + a0.ToString("X8"));
            if (t0 != 0x78123456) throw new Exception("rotrv t0=0x" + t0.ToString("X8"));
            return "rotr";
        }

        static string TestBgezalLink()
        {
            var (cpu, cp0, ram) = Make();
            uint pc = 0x80000C04;
            // bgezal $zero, +1 ; nop ; ori v0, zero, 0xA5A5
            uint bal = I(0x01, 0, 0x11, 1);
            Put(ram, pc, bal, 0, I(0x0D, 0, 2, 0xA5A5));
            cpu.SetRegister(MipsCpuEmulator.Register.PC, pc);
            cpu.Step(3);
            uint ra = cpu.GetRegister(31);
            if (ra != pc + 8) throw new Exception("bgezal ra=0x" + ra.ToString("X8") + " expected 0x" + (pc + 8).ToString("X8"));
            if (cpu.GetRegister(2) != 0xA5A5) throw new Exception("did not land after bal delay");
            return "bgezal-link";
        }

        // glibc 2.24 ld.so _start (o32 PIC): bgezal gp setup, GOT[1]=0x80000000
        // so the following bltzal is taken, then jalr t9 lands at _dl_start.
        static string TestLdSoStart()
        {
            var (cpu, cp0, ram) = Make(0x400000);
            const uint bias = 0x80000000u;
            const uint start = bias + 0xC00u;
            const uint dlStart = bias + 0x15F8u;
            const uint got1 = bias + 0x30014u;
            ram.Write32(got1 & 0x1FFFFFFFu, 0x80000000u);
            Put(ram, start,
                0x03E0C825u, // move t9, ra
                0x04110001u, // bgezal $zero, +1
                0x00000000u, // nop
                0x3C1C0003u, // lui gp, 3
                0x279C73F4u, // addiu gp, gp, 0x73F4
                0x039FE021u, // addu gp, gp, ra
                0x0320F825u, // move ra, t9
                0x8F848018u, // lw a0, -32744(gp)  (GOT[2], unused here)
                0xAF848010u, // sw a0, -32752(gp)
                0x03A02025u, // move a0, sp
                0x27BDFFF0u, // addiu sp, -16
                0x8F88801Cu, // lw t0, -32740(gp)  GOT[1]
                0x25080C3Cu, // addiu t0, 0xC3C
                0x05100001u, // bltzal t0, +1
                0x00000000u, // nop
                0x03E84023u, // subu t0, ra, t0
                0x8F99801Cu, // lw t9, -32740(gp)
                0x273915F8u, // addiu t9, 0x15F8
                0x0328C821u, // addu t9, t9, t0
                0x0320F809u, // jalr t9
                0x00000000u  // nop
            );
            Put(ram, dlStart, 0x0000000Cu, 0); // syscall at _dl_start
            cpu.SetRegister(29, 0x80010000); // sp
            cpu.SetRegister(MipsCpuEmulator.Register.PC, start);
            uint got = 0, epc = 0;
            MipsCpuEmulator.ExcHook = (code, e, bad) => { if (got == 0) { got = code; epc = e; } };
            try { cpu.Step(32); }
            finally { MipsCpuEmulator.ExcHook = null; }
            if (got != 8)
                throw new Exception("ld.so _start syscall ExcCode=" + got + " pc=0x" + cpu.ProgramCounter.ToString("X8"));
            if (epc != dlStart)
                throw new Exception("ld.so _start jalr epc=0x" + epc.ToString("X8") + " gp=0x" + cpu.GetRegister(28).ToString("X8") + " t9=0x" + cpu.GetRegister(25).ToString("X8"));
            uint gp = cpu.GetRegister(28);
            if (gp != bias + 0x38000u)
                throw new Exception("ld.so _start gp=0x" + gp.ToString("X8"));
            return "ldso-start";
        }

        static string TestRamAlias()
        {
            var ram = new RamDevice(0, 0x200000);
            ram.Write32(0xC00, 0x03E0C825u);
            var alias = new AliasedRamDevice(ram, 0x20000000, 0x200000);
            if (alias.Read32(0xC00) != 0x03E0C825u)
                throw new Exception("alias read");
            alias.Write32(0xC04, 0x04110001u);
            if (ram.Read32(0xC04) != 0x04110001u)
                throw new Exception("alias write");
            return "ram-alias";
        }

        // User PTE PFN at +512MB must fetch the DRAM0 page the kernel memcpy'd.
        static string TestUserPfnFold()
        {
            var (cpu, cp0, ram) = Make(0x200000);
            uint user = 0x00000C00;
            ram.Write32(0xC00, I(0x0D, 0, 25, 0xA5A5)); // ori t9, zero, 0xA5A5
            cp0.EntryHi = user;
            cp0.EntryLo0 = (0x20000u << 6) | 7u; // phys 0x20000000 + 0xC00 -> fold to 0xC00
            cp0.EntryLo1 = 0;
            cp0.WriteRegister(0, 0);
            cp0.WriteRegister(5, 0);
            cp0.WriteTLBEntryIndexed();
            Put(ram, 0x80000180, 0x1000FFFFu, 0);
            cp0.EPC = user;
            cp0.Status = 0x10000010u | 2u;
            Put(ram, 0x80001020, 0x42000018u, 0);
            cpu.SetRegister(MipsCpuEmulator.Register.PC, 0x80001020);
            cpu.Step(2); // eret + ori t9
            if (cpu.GetRegister(25) != 0xA5A5)
                throw new Exception("folded fetch t9=0x" + cpu.GetRegister(25).ToString("X8"));
            return "pfn-fold";
        }
    }
}
