using EmuGII.Core.Cpu;
using EmuGII.Core.Memory;
using Xunit;

namespace EmuGII.Core.Tests;

public sealed class Arm926CpuTests
{
    private static (MemoryBus Bus, Arm926Cpu Cpu) CreateSystem()
    {
        var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);
        return (bus, cpu);
    }

    private static void WriteArm(MemoryBus bus, uint addr, params uint[] insns)
    {
        for (uint i = 0; i < insns.Length; i++)
        {
            bus.TryWritePhys32(addr + i * 4u, insns[i]);
        }
    }

    private static void WriteThumb(MemoryBus bus, uint addr, params ushort[] insns)
    {
        for (uint i = 0; i < insns.Length; i++)
        {
            bus.TryWritePhys16(addr + i * 2u, insns[i]);
        }
    }

    [Fact]
    public void DataProc_AddSubCarryOverflow_AndClz()
    {
        using var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);

        WriteArm(bus, 0x100,
            0xE3A00001u, // MOV R0, #1
            0xE3E01000u, // MVN R1, #0         (0xFFFF_FFFF)
            0xE0902001u, // ADDS R2, R0, R1    -> 0, Z=1, C=1, V=0
            0xE16F3F10u, // CLZ R3, R0         -> 31
            0xE3A04000u, // MOV R4, #0
            0xE16F5F14u  // CLZ R5, R4         -> 32
        );
        cpu.Pc = 0x100;
        cpu.RunSteps(6);

        Assert.Equal(0u, cpu.GetReg(2));
        Assert.True((cpu.Cpsr & CpsrBits.Z) != 0);
        Assert.True((cpu.Cpsr & CpsrBits.C) != 0);
        Assert.True((cpu.Cpsr & CpsrBits.V) == 0);
        Assert.Equal(31u, cpu.GetReg(3));
        Assert.Equal(32u, cpu.GetReg(5));
    }

    [Fact]
    public void MultiplyLong_AndDspSaturating()
    {
        using var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);

        cpu.SetReg(0, 0x8000_0000u); // -2147483648
        cpu.SetReg(1, 0xFFFF_FFFEu); // -2
        cpu.SetReg(4, 0x7FFF_FFFFu); // INT_MAX
        cpu.SetReg(5, 1u);

        WriteArm(bus, 0x100,
            0xE0C32190u, // SMULL R2(lo), R3(hi), R0, R1 -> (-2^31)*(-2) = +2^32 (hi=1, lo=0)
            0xE1056054u  // QADD R6, R4, R5 -> saturates to 0x7FFF_FFFF, Q=1
        );
        cpu.Pc = 0x100;
        cpu.RunSteps(2);

        Assert.Equal(0u, cpu.GetReg(2));
        Assert.Equal(1u, cpu.GetReg(3));
        Assert.Equal(0x7FFF_FFFFu, cpu.GetReg(6));
        Assert.True((cpu.Cpsr & CpsrBits.Q) != 0);
    }

    [Fact]
    public void LoadStore_HalfwordDoubleword_AndUnalignedRotate()
    {
        using var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);

        bus.TryWritePhys32(0x4000, 0x1122_3344u);
        bus.TryWritePhys32(0x4004, 0x5566_7788u);
        cpu.SetReg(0, 0x4000u);
        cpu.SetReg(1, 0x4001u); // unaligned +1

        WriteArm(bus, 0x100,
            0xE1C020D0u, // LDRD R2, R3, [R0]
            0xE5914000u, // LDR R4, [R1] -> ROR(0x11223344, 8) = 0x44112233
            0xE1D050B2u  // LDRH R5, [R0, #2] -> 0x1122
        );
        cpu.Pc = 0x100;
        cpu.RunSteps(3);

        Assert.Equal(0x1122_3344u, cpu.GetReg(2));
        Assert.Equal(0x5566_7788u, cpu.GetReg(3));
        Assert.Equal(0x4411_2233u, cpu.GetReg(4));
        Assert.Equal(0x1122u, cpu.GetReg(5));
    }

    [Fact]
    public void UserBanked_StmAndLdm_ContextSwitchSequence()
    {
        // Verifies FreeRTOS SAVE_CONTEXT / portRESTORE_CONTEXT user-banked register save & restore.
        using var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);

        // Set User/Sys R13 & R14
        cpu.Cpsr = (uint)ArmMode.System | CpsrBits.I | CpsrBits.F;
        cpu.SetReg(0, 0xAAAA_0000u);
        cpu.SetReg(13, 0x0007_0000u);
        cpu.SetReg(14, 0x0000_1234u);

        // Enter IRQ mode with its own SP/LR
        cpu.Cpsr = (uint)ArmMode.Irq | CpsrBits.I | CpsrBits.F;
        cpu.SetReg(13, 0x0007_F800u);
        cpu.SetReg(14, 0x0000_5678u);

        // STMDB SP, {R0-R14}^ at 0x100 -> stores USR R0..R14 to [SP-60 .. SP-4]
        WriteArm(bus, 0x100, 0xE94D_7FFFu);
        cpu.Pc = 0x100;
        cpu.Step();

        bus.TryReadPhys32(0x0007_F800u - 60u, out uint savedR0);
        bus.TryReadPhys32(0x0007_F800u - 8u, out uint savedUsrSp);
        bus.TryReadPhys32(0x0007_F800u - 4u, out uint savedUsrLr);

        Assert.Equal(0xAAAA_0000u, savedR0);
        Assert.Equal(0x0007_0000u, savedUsrSp);
        Assert.Equal(0x0000_1234u, savedUsrLr);
        // IRQ SP/LR must remain untouched
        Assert.Equal(0x0007_F800u, cpu.GetReg(13));
        Assert.Equal(0x0000_5678u, cpu.GetReg(14));

        // Now modify memory and test LDMIA LR, {R0-R14}^ from IRQ mode
        bus.TryWritePhys32(0x0007_F800u - 8u, 0x0006_5555u);
        cpu.SetReg(14, 0x0007_F800u - 60u);
        WriteArm(bus, 0x104, 0xE8DE_7FFFu); // LDMIA LR, {R0-R14}^
        cpu.Step();

        cpu.Cpsr = (uint)ArmMode.System | CpsrBits.I | CpsrBits.F;
        Assert.Equal(0x0006_5555u, cpu.GetReg(13));
        Assert.Equal(0x0000_1234u, cpu.GetReg(14));
    }

    [Fact]
    public void ArmThumbInterworking_BxBlxSwiAndReturn()
    {
        using var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);

        // ARM code at 0x100: BX to Thumb at 0x201
        cpu.SetReg(0, 0x201u);
        WriteArm(bus, 0x100,
            0xE12F_FF10u // BX R0
        );

        // Thumb code at 0x200:
        //   MOV R1, #42       (0x212A)
        //   ADD R1, #8        (0x3108) -> 50
        //   SWI #0x7F         (0xDF7F)
        //   MOV R2, #99       (0x2263)
        WriteThumb(bus, 0x200, 0x212A, 0x3108, 0xDF7F, 0x2263);

        // SWI vector at 0x08 -> branch to 0x300
        WriteArm(bus, 0x08, 0xEA00_00BCu); // B 0x300 (offset = (0x300 - 0x10)/4 = 0xBC)
        // At 0x300 (SVC mode): verify Thumb SWI LR == 0x206, read SWI imm, return via MOVS PC, LR
        WriteArm(bus, 0x300,
            0xE1A0_300Eu, // MOV R3, LR (should be 0x206)
            0xE1B0_F00Eu  // MOVS PC, LR (restores Thumb mode & resumes at 0x206)
        );

        cpu.Pc = 0x100;
        cpu.RunSteps(8);

        Assert.True(cpu.IsThumb);
        Assert.Equal(50u, cpu.GetReg(1));
        Assert.Equal(0x206u, cpu.GetReg(3));
        Assert.Equal(99u, cpu.GetReg(2));
        Assert.Equal(0x208u, cpu.Pc);
    }

    [Fact]
    public void Cp15_TestAndCleanDcache_SetsZFlag_AndWfiHalts()
    {
        using var bus = new MemoryBus();
        var cpu = new Arm926Cpu(bus);

        WriteArm(bus, 0x100,
            0xEE17_FF7Eu, // MRC p15, 0, r15, c7, c14, 3 -> sets Z=1
            0x1AFF_FFFDu, // BNE 0x100 (should NOT branch!)
            0xEE07_0F90u  // MCR p15, 0, r0, c7, c0, 4 (WFI)
        );
        cpu.Pc = 0x100;
        cpu.RunSteps(3);

        Assert.True((cpu.Cpsr & CpsrBits.Z) != 0);
        Assert.True(cpu.Halted);
        Assert.Equal(0x10Cu, cpu.Pc);
    }
}
