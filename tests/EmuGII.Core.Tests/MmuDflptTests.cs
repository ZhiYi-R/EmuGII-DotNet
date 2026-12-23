using EmuGII.Core.Cpu;
using EmuGII.Core.Memory;
using Xunit;

namespace EmuGII.Core.Tests;

public sealed class MmuDflptTests
{
    [Fact]
    public void Dflpt_Pte2048PreservesFixedBits_AndUnboundWriteFaults()
    {
        using var bus = new MemoryBus();
        var dflpt = bus.Dflpt;

        // Default PTE 2048 = 0x8000_0C12
        Assert.Equal(0x8000_0C12u, dflpt.ReadEntry(0x800u * 4u));

        // ExistOS mmu.cpp writes 0 first then ORs domain/AP; fixed bits must survive.
        Assert.True(dflpt.TryWriteEntry(0x800u * 4u, 0u));
        Assert.Equal(0x8000_0012u, dflpt.ReadEntry(0x800u * 4u));

        // Write AP=1 (Priv RW, User None), Domain=0
        Assert.True(dflpt.TryWriteEntry(0x800u * 4u, 0x8000_0412u));
        Assert.Equal(0x8000_0412u, dflpt.ReadEntry(0x800u * 4u));

        // Segment 0x20 is initially unbound (reset binds slots 0..7 to segs 0..7)
        Assert.Equal(0u, dflpt.ReadEntry(0x20u * 4u));
        Assert.False(dflpt.TryWriteEntry(0x20u * 4u, 0x1234_5678u));

        // Bind slot 1 to seg 0x20 -> write now succeeds
        dflpt.SetMpteLoc(1, 0x20u);
        Assert.True(dflpt.TryWriteEntry(0x20u * 4u, 0x0001_0013u));
        Assert.Equal(0x0001_0013u, dflpt.ReadEntry(0x20u * 4u));
    }

    [Fact]
    public void FineTinyPage1KiB_PermissionsAndBaseRestoredDataAbort()
    {
        using var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);

        // Set up ExistOS-style DFLPT at 0x800C_0000:
        //   seg 0 (0x0000_0000): 1 MiB Section -> phys 0x0000_0000, Domain 1, AP=2 (Sys RW, Usr RO)
        //   seg 0x20 (0x0200_0000): Fine L1 -> L2 table at phys 0x0001_0000 (4 KiB aligned), Domain 2
        //     tiny page 0 (0x0200_0000..0x0200_03FF) -> phys 0x0002_0000, AP=2 (Sys RW, Usr RO)
        //     tiny page 1 (0x0200_0400..0x0200_07FF) -> phys 0x0002_0400, AP=3 (Sys RW, Usr RW)
        //     tiny page 2 (0x0200_0800..0x0200_0BFF) -> unmapped (0)
        bus.Dflpt.SetMpteLoc(0, 0u);
        bus.Dflpt.SetMpteLoc(1, 0x20u);

        Assert.True(bus.TryWritePhys32(0x800C_0000u, 0x0000_0000u | (2u << 10) | (1u << 5) | (1u << 4) | 2u));
        Assert.True(bus.TryWritePhys32(0x800C_0000u + 0x20u * 4u, 0x0001_0000u | (2u << 5) | (1u << 4) | 3u)); // Fine L1

        // L2 tiny pages at 0x0001_0000
        bus.TryWritePhys32(0x0001_0000u + 0u, 0x0002_0000u | (2u << 4) | 3u); // Tiny RO for user
        bus.TryWritePhys32(0x0001_0000u + 4u, 0x0002_0400u | (3u << 4) | 3u); // Tiny RW for user
        bus.TryWritePhys32(0x0001_0000u + 8u, 0u);                           // Unmapped

        // Seed data in physical tiny pages
        bus.TryWritePhys32(0x0002_0000u, 0xCAFE_BABEu);
        bus.TryWritePhys32(0x0002_0400u, 0xDEAD_BEEFu);

        // Configure CP15: TTBR=0x800C_0000, DACR=Client for domains 0..3 (0x55), enable MMU + R=1
        cpu.Mmu.WriteCp15(2, 0, 0, 0x800C_0000u);
        cpu.Mmu.WriteCp15(3, 0, 0, 0x0000_0055u);
        cpu.Mmu.WriteCp15(1, 0, 0, 0x0005_0279u); // M=1, R=1

        // User code at 0x0000_0100:
        //   LDR R1, [R0], #4     (R0 = 0x0200_0000 -> succeeds, R1=0xCAFEBABE, R0=0x0200_0004)
        //   STR R1, [R2], #4     (R2 = 0x0200_0400 -> succeeds, R2=0x0200_0404)
        //   STR R1, [R3], #4     (R3 = 0x0200_0000 -> RO fault! DFSR=0x2F, FAR=0x0200_0000, R3 MUST stay 0x0200_0000!)
        bus.TryWritePhys32(0x100u, 0xE490_1004u); // LDR R1, [R0], #4
        bus.TryWritePhys32(0x104u, 0xE482_1004u); // STR R1, [R2], #4
        bus.TryWritePhys32(0x108u, 0xE483_1004u); // STR R1, [R3], #4

        // Data Abort vector at 0x10: NOP loop
        bus.TryWritePhys32(0x10u, 0xE1A0_0000u);

        cpu.Cpsr = (uint)ArmMode.User;
        cpu.SetReg(0, 0x0200_0000u);
        cpu.SetReg(2, 0x0200_0400u);
        cpu.SetReg(3, 0x0200_0000u);
        cpu.Pc = 0x100u;

        cpu.RunSteps(3);

        Assert.Equal(ArmMode.Abort, cpu.Mode);
        Assert.Equal(0x10u, cpu.Pc);
        Assert.Equal(0x108u + 8u, cpu.GetReg(14)); // LR_abt = faulted_insn + 8
        Assert.Equal(0x0200_0000u, cpu.Mmu.Far);
        Assert.Equal((2u << 4) | ArmFsr.PagePermission, cpu.Mmu.Dfsr); // Domain 2, Page Permission Fault (0xF)
        Assert.Equal(0xCAFE_BABEu, cpu.GetReg(1));
        Assert.Equal(0x0200_0004u, cpu.GetReg(0));
        Assert.Equal(0x0200_0404u, cpu.GetReg(2));
        // Base-restored abort: R3 MUST NOT have been post-incremented!
        Assert.Equal(0x0200_0000u, cpu.GetReg(3));
        bus.TryReadPhys32(0x0002_0400u, out uint written);
        Assert.Equal(0xCAFE_BABEu, written);

        // Verify unmapped tiny page triggers Page Translation Fault (0x7)
        cpu.Cpsr = (uint)ArmMode.User;
        cpu.SetReg(4, 0x0200_0800u);
        bus.TryWritePhys32(0x120u, 0xE594_5000u); // LDR R5, [R4]
        cpu.Pc = 0x120u;
        cpu.Step();

        Assert.Equal(ArmMode.Abort, cpu.Mode);
        Assert.Equal(0x0200_0800u, cpu.Mmu.Far);
        Assert.Equal((2u << 4) | ArmFsr.PageTranslation, cpu.Mmu.Dfsr);
    }
}
