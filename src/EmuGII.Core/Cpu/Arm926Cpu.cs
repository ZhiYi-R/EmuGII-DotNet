using System.Numerics;
using System.Runtime.CompilerServices;
using EmuGII.Core.Memory;

namespace EmuGII.Core.Cpu;

/// <summary>
/// ARM926EJ-S (ARMv5TEJ + Thumb-1) CPU core with full mode banking,
/// base-restored Data Abort model, WFI halt support, and CP15/MMU integration.
/// </summary>
public sealed unsafe partial class Arm926Cpu
{
    private readonly MemoryBus _bus;
    public Cp15Mmu Mmu { get; }

    // Active registers R0..R15 (R15 holds CurrentInsnPc + 8 in ARM, + 4 in Thumb during execution)
    private readonly uint[] _r = new uint[16];

    // Banked registers
    private readonly uint[] _usrR8To14 = new uint[7]; // R8..R14 for USR/SYS
    private readonly uint[] _fiqR8To14 = new uint[7]; // R8..R14 for FIQ
    private uint _irqR13, _irqR14;
    private uint _svcR13, _svcR14;
    private uint _abtR13, _abtR14;
    private uint _undR13, _undR14;

    // Status registers
    private uint _cpsr;
    private uint _spsrFiq, _spsrIrq, _spsrSvc, _spsrAbt, _spsrUnd;

    // Execution state
    private uint _nextPc;
    private uint _currentInsnPc;

    public bool IrqLine { get; set; }
    public bool FiqLine { get; set; }
    public bool Halted { get; set; }
    public ulong InstructionsExecuted { get; private set; }
    public ulong IrqCount { get; private set; }
    public ulong SwiCount { get; private set; }
    public ulong DataAbortCount { get; private set; }
    public ulong PrefetchAbortCount { get; private set; }

    // Optional debug hooks (null in normal fast execution)
    public Func<uint, bool>? BreakpointCheck { get; set; }
    public Action<uint, uint>? OnUndefinedInstruction { get; set; }

    public uint Pc
    {
        get => _nextPc;
        set
        {
            _nextPc = IsThumb ? (value & ~1u) : (value & ~3u);
            _r[15] = _nextPc;
        }
    }

    public uint Cpsr
    {
        get => _cpsr;
        set => SetCpsr(value);
    }

    public ArmMode Mode => (ArmMode)(_cpsr & CpsrBits.ModeMask);
    public bool IsThumb => (_cpsr & CpsrBits.T) != 0;
    public bool IsPrivileged => Mode != ArmMode.User;
    public bool IrqDisabled => (_cpsr & CpsrBits.I) != 0;
    public bool FiqDisabled => (_cpsr & CpsrBits.F) != 0;

    public Arm926Cpu(MemoryBus bus)
    {
        _bus = bus;
        Mmu = new Cp15Mmu(bus);
        Mmu.OnWaitForInterrupt = () => Halted = true;
        Reset(highVectors: false);
    }

    public void Reset(bool highVectors = false, uint entryPc = 0u)
    {
        Array.Clear(_r);
        Array.Clear(_usrR8To14);
        Array.Clear(_fiqR8To14);
        _irqR13 = _irqR14 = 0;
        _svcR13 = _svcR14 = 0;
        _abtR13 = _abtR14 = 0;
        _undR13 = _undR14 = 0;
        _spsrFiq = _spsrIrq = _spsrSvc = _spsrAbt = _spsrUnd = 0;

        Mmu.Reset(highVectors);
        _cpsr = (uint)ArmMode.Supervisor | CpsrBits.I | CpsrBits.F;
        _nextPc = highVectors && entryPc == 0u ? 0xFFFF_0000u : entryPc;
        _r[15] = _nextPc;
        _currentInsnPc = _nextPc;
        Halted = false;
        IrqLine = false;
        FiqLine = false;
        InstructionsExecuted = 0;
        IrqCount = 0;
        SwiCount = 0;
        DataAbortCount = 0;
        PrefetchAbortCount = 0;
    }

    public uint GetReg(int index) => index == 15 ? _nextPc : _r[index & 15];

    public void SetReg(int index, uint value)
    {
        index &= 15;
        if (index == 15)
        {
            Pc = value;
        }
        else
        {
            _r[index] = value;
        }
    }

    public uint GetSpsr() => Mode switch
    {
        ArmMode.Fiq => _spsrFiq,
        ArmMode.Irq => _spsrIrq,
        ArmMode.Supervisor => _spsrSvc,
        ArmMode.Abort => _spsrAbt,
        ArmMode.Undefined => _spsrUnd,
        _ => _cpsr,
    };

    public void SetSpsr(uint value)
    {
        switch (Mode)
        {
            case ArmMode.Fiq: _spsrFiq = value; break;
            case ArmMode.Irq: _spsrIrq = value; break;
            case ArmMode.Supervisor: _spsrSvc = value; break;
            case ArmMode.Abort: _spsrAbt = value; break;
            case ArmMode.Undefined: _spsrUnd = value; break;
        }
    }

    public void SetCpsr(uint newCpsr)
    {
        var oldMode = Mode;
        var newMode = (ArmMode)(newCpsr & CpsrBits.ModeMask);
        if (oldMode != newMode)
        {
            SwitchBankedRegisters(oldMode, newMode);
        }
        _cpsr = newCpsr;
    }

    private void SwitchBankedRegisters(ArmMode oldMode, ArmMode newMode)
    {
        // Save outgoing bank
        switch (oldMode)
        {
            case ArmMode.User:
            case ArmMode.System:
                for (int i = 0; i < 7; i++) _usrR8To14[i] = _r[8 + i];
                break;
            case ArmMode.Fiq:
                for (int i = 0; i < 7; i++) _fiqR8To14[i] = _r[8 + i];
                break;
            case ArmMode.Irq:
                for (int i = 0; i < 5; i++) _usrR8To14[i] = _r[8 + i];
                _irqR13 = _r[13];
                _irqR14 = _r[14];
                break;
            case ArmMode.Supervisor:
                for (int i = 0; i < 5; i++) _usrR8To14[i] = _r[8 + i];
                _svcR13 = _r[13];
                _svcR14 = _r[14];
                break;
            case ArmMode.Abort:
                for (int i = 0; i < 5; i++) _usrR8To14[i] = _r[8 + i];
                _abtR13 = _r[13];
                _abtR14 = _r[14];
                break;
            case ArmMode.Undefined:
                for (int i = 0; i < 5; i++) _usrR8To14[i] = _r[8 + i];
                _undR13 = _r[13];
                _undR14 = _r[14];
                break;
        }

        // Restore incoming bank
        switch (newMode)
        {
            case ArmMode.User:
            case ArmMode.System:
                for (int i = 0; i < 7; i++) _r[8 + i] = _usrR8To14[i];
                break;
            case ArmMode.Fiq:
                for (int i = 0; i < 7; i++) _r[8 + i] = _fiqR8To14[i];
                break;
            case ArmMode.Irq:
                for (int i = 0; i < 5; i++) _r[8 + i] = _usrR8To14[i];
                _r[13] = _irqR13;
                _r[14] = _irqR14;
                break;
            case ArmMode.Supervisor:
                for (int i = 0; i < 5; i++) _r[8 + i] = _usrR8To14[i];
                _r[13] = _svcR13;
                _r[14] = _svcR14;
                break;
            case ArmMode.Abort:
                for (int i = 0; i < 5; i++) _r[8 + i] = _usrR8To14[i];
                _r[13] = _abtR13;
                _r[14] = _abtR14;
                break;
            case ArmMode.Undefined:
                for (int i = 0; i < 5; i++) _r[8 + i] = _usrR8To14[i];
                _r[13] = _undR13;
                _r[14] = _undR14;
                break;
        }
    }

    /// <summary>
    /// Reads a User/System-banked register (used by STM {regs}^).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ReadUserReg(int idx)
    {
        if (idx < 8 || idx == 15) return _r[idx];
        var mode = Mode;
        if (mode == ArmMode.User || mode == ArmMode.System) return _r[idx];
        if (idx < 13 && mode != ArmMode.Fiq) return _r[idx];
        return _usrR8To14[idx - 8];
    }

    /// <summary>
    /// Writes a User/System-banked register (used by LDM {regs}^ without PC).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteUserReg(int idx, uint value)
    {
        if (idx < 8)
        {
            _r[idx] = value;
            return;
        }
        var mode = Mode;
        if (mode == ArmMode.User || mode == ArmMode.System)
        {
            _r[idx] = value;
            return;
        }
        if (idx < 13 && mode != ArmMode.Fiq)
        {
            _r[idx] = value;
            return;
        }
        if (idx < 15)
        {
            _usrR8To14[idx - 8] = value;
        }
    }

    /// <summary>
    /// Executes a single instruction (or services a pending IRQ/FIQ).
    /// Returns false if halted (WFI) or stopped by breakpoint.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Step()
    {
        // Pending FIQ / IRQ wake WFI even when masked? On ARM926EJ-S, IRQ/FIQ wake WFI when unmasked
        // (and on STMP3770 CLKCTRL_CPU.INTERRUPT_WAIT wakes on any enabled ICOLL interrupt).
        if (FiqLine && !FiqDisabled)
        {
            Halted = false;
            RaiseException(ArmMode.Fiq, ArmVector.Fiq, _nextPc + 4u, disableFiq: true);
            return true;
        }
        if (IrqLine && !IrqDisabled)
        {
            Halted = false;
            IrqCount++;
            RaiseException(ArmMode.Irq, ArmVector.Irq, _nextPc + 4u, disableFiq: false);
            return true;
        }

        if (Halted)
        {
            return false;
        }

        if (BreakpointCheck is not null && BreakpointCheck(_nextPc))
        {
            return false;
        }

        _currentInsnPc = _nextPc;

        if (IsThumb)
        {
            if (!TryFetchThumb16(_currentInsnPc, out ushort insn))
            {
                return true; // Prefetch abort already raised
            }
            _r[15] = _currentInsnPc + 4u;
            _nextPc = _currentInsnPc + 2u;
            ExecuteThumb(insn);
        }
        else
        {
            if (!TryFetchArm32(_currentInsnPc, out uint insn))
            {
                return true; // Prefetch abort already raised
            }
            _r[15] = _currentInsnPc + 8u;
            _nextPc = _currentInsnPc + 4u;
            ExecuteArm(insn);
        }

        InstructionsExecuted++;
        return true;
    }

    public int RunSteps(int maxSteps)
    {
        int executed = 0;
        while (executed < maxSteps)
        {
            if (!Step()) break;
            executed++;
        }
        return executed;
    }

    private void RaiseException(ArmMode targetMode, uint vectorOffset, uint lrValue, bool disableFiq)
    {
        uint savedCpsr = _cpsr;
        var oldMode = Mode;
        if (oldMode != targetMode)
        {
            SwitchBankedRegisters(oldMode, targetMode);
        }
        _cpsr = (savedCpsr & ~(CpsrBits.ModeMask | CpsrBits.T))
                | (uint)targetMode
                | CpsrBits.I
                | (disableFiq ? CpsrBits.F : 0u);
        SetSpsr(savedCpsr);
        _r[14] = lrValue;
        _nextPc = Mmu.VectorBase + vectorOffset;
        _r[15] = _nextPc;
        Halted = false;
    }

    private void RaiseSwi()
    {
        SwiCount++;
        uint lr = IsThumb ? _currentInsnPc + 2u : _currentInsnPc + 4u;
        RaiseException(ArmMode.Supervisor, ArmVector.Swi, lr, disableFiq: false);
    }

    private void RaiseUndefined(uint insn)
    {
        OnUndefinedInstruction?.Invoke(_currentInsnPc, insn);
        uint lr = IsThumb ? _currentInsnPc + 2u : _currentInsnPc + 4u;
        RaiseException(ArmMode.Undefined, ArmVector.Undefined, lr, disableFiq: false);
    }

    private void RaisePrefetchAbort(uint vaddr, uint fsr)
    {
        PrefetchAbortCount++;
        Mmu.Ifsr = fsr;
        RaiseException(ArmMode.Abort, ArmVector.PrefetchAbort, vaddr + 4u, disableFiq: false);
    }

    private void RaiseDataAbort(uint vaddr, uint fsr)
    {
        DataAbortCount++;
        Mmu.Far = vaddr;
        Mmu.Dfsr = fsr;
        RaiseException(ArmMode.Abort, ArmVector.DataAbort, _currentInsnPc + 8u, disableFiq: false);
    }

    // ---- Virtual memory access helpers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFetchArm32(uint vaddr, out uint value)
    {
        uint aligned = vaddr & ~3u;
        if (!Mmu.Translate(aligned, isWrite: false, isExec: true, IsPrivileged, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaisePrefetchAbort(vaddr, fsr);
            value = 0u;
            return false;
        }
        if (hostPtr != null)
        {
            value = *(uint*)(hostPtr + (paddr & 0x3FFu));
            return true;
        }
        if (!_bus.TryReadPhys32(paddr, out value))
        {
            RaisePrefetchAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryFetchThumb16(uint vaddr, out ushort value)
    {
        uint aligned = vaddr & ~1u;
        if (!Mmu.Translate(aligned, isWrite: false, isExec: true, IsPrivileged, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaisePrefetchAbort(vaddr, fsr);
            value = 0;
            return false;
        }
        if (hostPtr != null)
        {
            value = *(ushort*)(hostPtr + (paddr & 0x3FFu));
            return true;
        }
        if (!_bus.TryReadPhys16(paddr, out value))
        {
            RaisePrefetchAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryRead32(uint vaddr, out uint value, bool forceUser = false, bool rotateUnaligned = true)
    {
        if (Mmu.AlignmentCheck && (vaddr & 3u) != 0)
        {
            RaiseDataAbort(vaddr, ArmFsr.Alignment);
            value = 0u;
            return false;
        }
        uint aligned = vaddr & ~3u;
        bool isPriv = !forceUser && IsPrivileged;
        if (!Mmu.Translate(aligned, isWrite: false, isExec: false, isPriv, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaiseDataAbort(vaddr, fsr);
            value = 0u;
            return false;
        }
        if (hostPtr != null)
        {
            value = *(uint*)(hostPtr + (paddr & 0x3FFu));
        }
        else if (!_bus.TryReadPhys32(paddr, out value))
        {
            RaiseDataAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        if (rotateUnaligned && (vaddr & 3u) != 0)
        {
            value = BitOperations.RotateRight(value, (int)((vaddr & 3u) * 8u));
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryWrite32(uint vaddr, uint value, bool forceUser = false)
    {
        if (Mmu.AlignmentCheck && (vaddr & 3u) != 0)
        {
            RaiseDataAbort(vaddr, ArmFsr.Alignment);
            return false;
        }
        uint aligned = vaddr & ~3u;
        bool isPriv = !forceUser && IsPrivileged;
        if (!Mmu.Translate(aligned, isWrite: true, isExec: false, isPriv, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaiseDataAbort(vaddr, fsr);
            return false;
        }
        if (hostPtr != null)
        {
            *(uint*)(hostPtr + (paddr & 0x3FFu)) = value;
            return true;
        }
        if (!_bus.TryWritePhys32(paddr, value))
        {
            RaiseDataAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryRead16(uint vaddr, out ushort value, bool forceUser = false)
    {
        if (Mmu.AlignmentCheck && (vaddr & 1u) != 0)
        {
            RaiseDataAbort(vaddr, ArmFsr.Alignment);
            value = 0;
            return false;
        }
        uint aligned = vaddr & ~1u;
        bool isPriv = !forceUser && IsPrivileged;
        if (!Mmu.Translate(aligned, isWrite: false, isExec: false, isPriv, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaiseDataAbort(vaddr, fsr);
            value = 0;
            return false;
        }
        if (hostPtr != null)
        {
            value = *(ushort*)(hostPtr + (paddr & 0x3FFu));
            return true;
        }
        if (!_bus.TryReadPhys16(paddr, out value))
        {
            RaiseDataAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryWrite16(uint vaddr, ushort value, bool forceUser = false)
    {
        if (Mmu.AlignmentCheck && (vaddr & 1u) != 0)
        {
            RaiseDataAbort(vaddr, ArmFsr.Alignment);
            return false;
        }
        uint aligned = vaddr & ~1u;
        bool isPriv = !forceUser && IsPrivileged;
        if (!Mmu.Translate(aligned, isWrite: true, isExec: false, isPriv, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaiseDataAbort(vaddr, fsr);
            return false;
        }
        if (hostPtr != null)
        {
            *(ushort*)(hostPtr + (paddr & 0x3FFu)) = value;
            return true;
        }
        if (!_bus.TryWritePhys16(paddr, value))
        {
            RaiseDataAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryRead8(uint vaddr, out byte value, bool forceUser = false)
    {
        bool isPriv = !forceUser && IsPrivileged;
        if (!Mmu.Translate(vaddr, isWrite: false, isExec: false, isPriv, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaiseDataAbort(vaddr, fsr);
            value = 0;
            return false;
        }
        if (hostPtr != null)
        {
            value = hostPtr[paddr & 0x3FFu];
            return true;
        }
        if (!_bus.TryReadPhys8(paddr, out value))
        {
            RaiseDataAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryWrite8(uint vaddr, byte value, bool forceUser = false)
    {
        bool isPriv = !forceUser && IsPrivileged;
        if (!Mmu.Translate(vaddr, isWrite: true, isExec: false, isPriv, out uint paddr, out byte* hostPtr, out uint fsr))
        {
            RaiseDataAbort(vaddr, fsr);
            return false;
        }
        if (hostPtr != null)
        {
            hostPtr[paddr & 0x3FFu] = value;
            return true;
        }
        if (!_bus.TryWritePhys8(paddr, value))
        {
            RaiseDataAbort(vaddr, ArmFsr.ExternalNonLinefetchSection);
            return false;
        }
        return true;
    }

    // ---- Flag helpers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CheckCond(uint cond)
    {
        if (cond == 0xEu) return true;
        uint flags = _cpsr >> 28; // N=bit3, Z=bit2, C=bit1, V=bit0
        bool n = (flags & 8u) != 0;
        bool z = (flags & 4u) != 0;
        bool c = (flags & 2u) != 0;
        bool v = (flags & 1u) != 0;
        return cond switch
        {
            0x0u => z,                // EQ
            0x1u => !z,               // NE
            0x2u => c,                // CS/HS
            0x3u => !c,               // CC/LO
            0x4u => n,                // MI
            0x5u => !n,               // PL
            0x6u => v,                // VS
            0x7u => !v,               // VC
            0x8u => c && !z,          // HI
            0x9u => !c || z,          // LS
            0xAu => n == v,           // GE
            0xBu => n != v,           // LT
            0xCu => !z && (n == v),   // GT
            0xDu => z || (n != v),    // LE
            _ => true,
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetNz(uint result)
    {
        uint f = _cpsr & ~(CpsrBits.N | CpsrBits.Z);
        if ((result & 0x8000_0000u) != 0) f |= CpsrBits.N;
        if (result == 0u) f |= CpsrBits.Z;
        _cpsr = f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetNzc(uint result, bool carry)
    {
        uint f = _cpsr & ~(CpsrBits.N | CpsrBits.Z | CpsrBits.C);
        if ((result & 0x8000_0000u) != 0) f |= CpsrBits.N;
        if (result == 0u) f |= CpsrBits.Z;
        if (carry) f |= CpsrBits.C;
        _cpsr = f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint AddWithFlags(uint a, uint b, bool setFlags)
    {
        ulong sum = (ulong)a + b;
        uint res = (uint)sum;
        if (setFlags)
        {
            bool carry = sum > 0xFFFF_FFFFul;
            bool overflow = ((~(a ^ b) & (a ^ res)) & 0x8000_0000u) != 0;
            SetNzcv(res, carry, overflow);
        }
        return res;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint AdcWithFlags(uint a, uint b, bool carryIn, bool setFlags)
    {
        ulong sum = (ulong)a + b + (carryIn ? 1ul : 0ul);
        uint res = (uint)sum;
        if (setFlags)
        {
            bool carry = sum > 0xFFFF_FFFFul;
            bool overflow = ((~(a ^ b) & (a ^ res)) & 0x8000_0000u) != 0;
            SetNzcv(res, carry, overflow);
        }
        return res;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint SubWithFlags(uint a, uint b, bool setFlags)
    {
        uint res = a - b;
        if (setFlags)
        {
            bool carry = a >= b; // NOT borrow
            bool overflow = (((a ^ b) & (a ^ res)) & 0x8000_0000u) != 0;
            SetNzcv(res, carry, overflow);
        }
        return res;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint SbcWithFlags(uint a, uint b, bool carryIn, bool setFlags)
    {
        ulong borrow = carryIn ? 0ul : 1ul;
        ulong diff = (ulong)a - b - borrow;
        uint res = (uint)diff;
        if (setFlags)
        {
            bool carry = (ulong)a >= (ulong)b + borrow;
            bool overflow = (((a ^ b) & (a ^ res)) & 0x8000_0000u) != 0;
            SetNzcv(res, carry, overflow);
        }
        return res;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetNzcv(uint res, bool c, bool v)
    {
        uint f = _cpsr & ~CpsrBits.NzcvMask;
        if ((res & 0x8000_0000u) != 0) f |= CpsrBits.N;
        if (res == 0u) f |= CpsrBits.Z;
        if (c) f |= CpsrBits.C;
        if (v) f |= CpsrBits.V;
        _cpsr = f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Saturate32(long val, out bool saturated)
    {
        if (val > int.MaxValue) { saturated = true; return int.MaxValue; }
        if (val < int.MinValue) { saturated = true; return int.MinValue; }
        saturated = false;
        return (int)val;
    }

    /// <summary>
    /// Writes to R15 (PC) in ARM mode with optional ARMv5 interworking (bit 0 -> Thumb).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BranchTo(uint addr, bool interwork)
    {
        if (interwork)
        {
            if ((addr & 1u) != 0)
            {
                _cpsr |= CpsrBits.T;
                _nextPc = addr & ~1u;
            }
            else
            {
                _cpsr &= ~CpsrBits.T;
                _nextPc = addr & ~3u;
            }
        }
        else
        {
            _nextPc = IsThumb ? (addr & ~1u) : (addr & ~3u);
        }
    }
}
