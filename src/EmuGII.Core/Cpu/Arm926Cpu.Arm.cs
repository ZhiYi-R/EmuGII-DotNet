using System.Numerics;
using System.Runtime.CompilerServices;

namespace EmuGII.Core.Cpu;

public sealed unsafe partial class Arm926Cpu
{
    private void ExecuteArm(uint insn)
    {
        uint cond = insn >> 28;
        if (cond == 0xFu)
        {
            ExecuteArmUnconditional(insn);
            return;
        }
        if (!CheckCond(cond))
        {
            return;
        }

        uint op = (insn >> 25) & 0x7u;
        switch (op)
        {
            case 0b000:
                ExecuteArmGroup0(insn);
                break;

            case 0b001:
                if ((insn & 0x0FB0_0000u) == 0x0320_0000u)
                {
                    ExecuteArmMsrImm(insn);
                }
                else
                {
                    ExecuteArmDataProc(insn);
                }
                break;

            case 0b010:
                ExecuteArmSingleTransfer(insn, isRegOffset: false);
                break;

            case 0b011:
                if ((insn & 0x10u) != 0)
                {
                    RaiseUndefined(insn);
                }
                else
                {
                    ExecuteArmSingleTransfer(insn, isRegOffset: true);
                }
                break;

            case 0b100:
                ExecuteArmBlockTransfer(insn);
                break;

            case 0b101:
            {
                // B / BL
                int offset = (int)(insn << 8) >> 6; // sign-extend 24-bit and << 2
                if ((insn & (1u << 24)) != 0)
                {
                    _r[14] = _currentInsnPc + 4u;
                }
                _nextPc = (uint)(_r[15] + offset) & ~3u;
                break;
            }

            case 0b110:
                // Coprocessor load/store (LDC/STC) — not present on ARM926EJ-S without VFP
                RaiseUndefined(insn);
                break;

            case 0b111:
                if ((insn & (1u << 24)) != 0)
                {
                    RaiseSwi();
                }
                else
                {
                    ExecuteArmCoprocessor(insn);
                }
                break;
        }
    }

    private void ExecuteArmUnconditional(uint insn)
    {
        // BLX (immediate): 1111 101H imm24
        if ((insn & 0x0E00_0000u) == 0x0A00_0000u)
        {
            int offset = ((int)(insn << 8) >> 6) | (int)(((insn >> 24) & 1u) << 1);
            _r[14] = _currentInsnPc + 4u;
            _cpsr |= CpsrBits.T;
            _nextPc = (uint)(_r[15] + offset) & ~1u;
            return;
        }

        // PLD (Preload Data hint): 1111 01I1 U101 Rn 1111 offset12 -> NOP
        if ((insn & 0x0D70_F000u) == 0x0550_F000u)
        {
            return;
        }

        // Unconditional coprocessor / other: treat as NOP or UND
        if ((insn & 0x0F00_0000u) == 0x0E00_0000u)
        {
            ExecuteArmCoprocessor(insn);
            return;
        }

        RaiseUndefined(insn);
    }

    private void ExecuteArmGroup0(uint insn)
    {
        uint bits7to4 = (insn >> 4) & 0xFu;

        // Miscellaneous instructions (bits [27:23] == 00010, bit 20 == 0, bit 7 == 0 or special)
        if ((insn & 0x0F90_0000u) == 0x0100_0000u)
        {
            // Bit 7 == 0 and Bit 4 == 0 -> MRS / MSR (reg) / BX / BLX / CLZ / QADD / BKPT
            if ((insn & 0x80u) == 0)
            {
                switch (bits7to4)
                {
                    case 0b0000:
                        if ((insn & (1u << 21)) == 0)
                            ExecuteArmMrs(insn);
                        else
                            ExecuteArmMsrReg(insn);
                        return;

                    case 0b0001:
                        if ((insn & 0x0FF0_0000u) == 0x0120_0000u)
                        {
                            // BX Rm
                            BranchTo(_r[(int)(insn & 0xFu)], interwork: true);
                            return;
                        }
                        if ((insn & 0x0FF0_0000u) == 0x0160_0000u)
                        {
                            // CLZ Rd, Rm
                            uint rm = _r[(int)(insn & 0xFu)];
                            int rd = (int)((insn >> 12) & 0xFu);
                            _r[rd] = (uint)BitOperations.LeadingZeroCount(rm);
                            return;
                        }
                        break;

                    case 0b0011:
                        if ((insn & 0x0FF0_0000u) == 0x0120_0000u)
                        {
                            // BLX Rm
                            uint target = _r[(int)(insn & 0xFu)];
                            _r[14] = _currentInsnPc + 4u;
                            BranchTo(target, interwork: true);
                            return;
                        }
                        break;

                    case 0b0101:
                        // Saturating arithmetic: QADD, QSUB, QDADD, QDSUB
                        ExecuteArmSaturating(insn);
                        return;

                    case 0b0111:
                        // BKPT (cond == AL): treat as prefetch abort / debug trap
                        if ((insn & 0x0FF0_0000u) == 0x0120_0000u)
                        {
                            RaisePrefetchAbort(_currentInsnPc, 0x02u);
                            return;
                        }
                        break;
                }
            }
            else if ((insn & 0x10u) == 0)
            {
                // Enhanced DSP multiplies: SMLAxy, SMLAWy, SMULWy, SMLALxy, SMULxy
                ExecuteArmDspMultiply(insn);
                return;
            }
        }

        // Multiply / Swap / Extra Load-Store (bit 7 == 1 && bit 4 == 1)
        if ((bits7to4 & 0x9u) == 0x9u)
        {
            if (bits7to4 == 0b1001)
            {
                uint op24to20 = (insn >> 20) & 0x1Fu;
                if ((op24to20 & 0x1Cu) == 0x00u)
                {
                    ExecuteArmMultiply(insn);
                    return;
                }
                if ((op24to20 & 0x18u) == 0x08u)
                {
                    ExecuteArmMultiplyLong(insn);
                    return;
                }
                if ((op24to20 & 0x1Bu) == 0x10u)
                {
                    ExecuteArmSwap(insn);
                    return;
                }
                RaiseUndefined(insn);
                return;
            }

            // Extra load/store: LDRH/STRH/LDRSB/LDRSH/LDRD/STRD
            ExecuteArmExtraTransfer(insn);
            return;
        }

        // Standard Data Processing (register or register-shifted register)
        ExecuteArmDataProc(insn);
    }

    private void ExecuteArmDataProc(uint insn)
    {
        uint opcode = (insn >> 21) & 0xFu;
        bool s = (insn & (1u << 20)) != 0;
        int rnIdx = (int)((insn >> 16) & 0xFu);
        int rdIdx = (int)((insn >> 12) & 0xFu);

        uint op2;
        bool shifterCarry = (_cpsr & CpsrBits.C) != 0;
        bool regShift = false;

        if ((insn & (1u << 25)) != 0)
        {
            // Immediate rotated right by 2*rot
            uint imm = insn & 0xFFu;
            int rot = (int)(((insn >> 8) & 0xFu) * 2u);
            op2 = rot == 0 ? imm : BitOperations.RotateRight(imm, rot);
            if (rot != 0) shifterCarry = (op2 & 0x8000_0000u) != 0;
        }
        else
        {
            int rmIdx = (int)(insn & 0xFu);
            uint shiftType = (insn >> 5) & 0x3u;
            uint rmVal = _r[rmIdx];

            if ((insn & (1u << 4)) != 0)
            {
                // Shift by register Rs (PC reads as insn + 12 if Rm or Rn is R15)
                regShift = true;
                if (rmIdx == 15) rmVal = _currentInsnPc + 12u;
                int rsIdx = (int)((insn >> 8) & 0xFu);
                uint amount = _r[rsIdx] & 0xFFu;
                op2 = ShiftReg(rmVal, shiftType, amount, ref shifterCarry);
            }
            else
            {
                uint amount = (insn >> 7) & 0x1Fu;
                op2 = ShiftImm(rmVal, shiftType, amount, ref shifterCarry);
            }
        }

        uint rnVal = _r[rnIdx];
        if (regShift && rnIdx == 15) rnVal = _currentInsnPc + 12u;

        uint result = 0u;
        bool writeRd = true;
        bool isLogic = false;

        switch (opcode)
        {
            case 0x0: result = rnVal & op2; isLogic = true; break;                             // AND
            case 0x1: result = rnVal ^ op2; isLogic = true; break;                             // EOR
            case 0x2: result = SubWithFlags(rnVal, op2, s && rdIdx != 15); break;              // SUB
            case 0x3: result = SubWithFlags(op2, rnVal, s && rdIdx != 15); break;              // RSB
            case 0x4: result = AddWithFlags(rnVal, op2, s && rdIdx != 15); break;              // ADD
            case 0x5: result = AdcWithFlags(rnVal, op2, (_cpsr & CpsrBits.C) != 0, s && rdIdx != 15); break; // ADC
            case 0x6: result = SbcWithFlags(rnVal, op2, (_cpsr & CpsrBits.C) != 0, s && rdIdx != 15); break; // SBC
            case 0x7: result = SbcWithFlags(op2, rnVal, (_cpsr & CpsrBits.C) != 0, s && rdIdx != 15); break; // RSC
            case 0x8: result = rnVal & op2; writeRd = false; isLogic = true; break;            // TST
            case 0x9: result = rnVal ^ op2; writeRd = false; isLogic = true; break;            // TEQ
            case 0xA: SubWithFlags(rnVal, op2, true); writeRd = false; break;                  // CMP
            case 0xB: AddWithFlags(rnVal, op2, true); writeRd = false; break;                  // CMN
            case 0xC: result = rnVal | op2; isLogic = true; break;                             // ORR
            case 0xD: result = op2; isLogic = true; break;                                     // MOV
            case 0xE: result = rnVal & ~op2; isLogic = true; break;                            // BIC
            case 0xF: result = ~op2; isLogic = true; break;                                    // MVN
        }

        if (s && isLogic && rdIdx != 15)
        {
            SetNzc(result, shifterCarry);
        }

        if (writeRd)
        {
            if (rdIdx == 15)
            {
                if (s)
                {
                    // Exception return: CPSR = SPSR_<mode> (also restores T bit).
                    SetCpsr(GetSpsr());
                }
                BranchTo(result, interwork: false);
            }
            else
            {
                _r[rdIdx] = result;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ShiftImm(uint val, uint type, uint amount, ref bool carry)
    {
        switch (type)
        {
            case 0: // LSL
                if (amount == 0) return val;
                carry = ((val >> (int)(32 - amount)) & 1u) != 0;
                return val << (int)amount;
            case 1: // LSR (amount == 0 means 32)
                if (amount == 0)
                {
                    carry = (val & 0x8000_0000u) != 0;
                    return 0u;
                }
                carry = ((val >> (int)(amount - 1)) & 1u) != 0;
                return val >> (int)amount;
            case 2: // ASR (amount == 0 means 32)
                if (amount == 0)
                {
                    carry = (val & 0x8000_0000u) != 0;
                    return carry ? 0xFFFF_FFFFu : 0u;
                }
                carry = ((val >> (int)(amount - 1)) & 1u) != 0;
                return (uint)((int)val >> (int)amount);
            default: // ROR / RRX (amount == 0 means RRX)
                if (amount == 0)
                {
                    uint oldC = carry ? 0x8000_0000u : 0u;
                    carry = (val & 1u) != 0;
                    return oldC | (val >> 1);
                }
                uint res = BitOperations.RotateRight(val, (int)amount);
                carry = (res & 0x8000_0000u) != 0;
                return res;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ShiftReg(uint val, uint type, uint amount, ref bool carry)
    {
        if (amount == 0) return val;
        switch (type)
        {
            case 0: // LSL
                if (amount < 32)
                {
                    carry = ((val >> (int)(32 - amount)) & 1u) != 0;
                    return val << (int)amount;
                }
                if (amount == 32) { carry = (val & 1u) != 0; return 0u; }
                carry = false; return 0u;
            case 1: // LSR
                if (amount < 32)
                {
                    carry = ((val >> (int)(amount - 1)) & 1u) != 0;
                    return val >> (int)amount;
                }
                if (amount == 32) { carry = (val & 0x8000_0000u) != 0; return 0u; }
                carry = false; return 0u;
            case 2: // ASR
                if (amount < 32)
                {
                    carry = ((val >> (int)(amount - 1)) & 1u) != 0;
                    return (uint)((int)val >> (int)amount);
                }
                carry = (val & 0x8000_0000u) != 0;
                return carry ? 0xFFFF_FFFFu : 0u;
            default: // ROR
            {
                uint rot = amount & 31u;
                if (rot == 0)
                {
                    carry = (val & 0x8000_0000u) != 0;
                    return val;
                }
                uint res = BitOperations.RotateRight(val, (int)rot);
                carry = (res & 0x8000_0000u) != 0;
                return res;
            }
        }
    }

    private void ExecuteArmMrs(uint insn)
    {
        int rd = (int)((insn >> 12) & 0xFu);
        bool r = (insn & (1u << 22)) != 0;
        _r[rd] = r ? GetSpsr() : _cpsr;
    }

    private void ExecuteArmMsrReg(uint insn)
    {
        uint val = _r[(int)(insn & 0xFu)];
        ApplyMsr(insn, val);
    }

    private void ExecuteArmMsrImm(uint insn)
    {
        uint imm = insn & 0xFFu;
        int rot = (int)(((insn >> 8) & 0xFu) * 2u);
        uint val = rot == 0 ? imm : BitOperations.RotateRight(imm, rot);
        ApplyMsr(insn, val);
    }

    private void ApplyMsr(uint insn, uint val)
    {
        bool r = (insn & (1u << 22)) != 0;
        uint fieldMask = (insn >> 16) & 0xFu;
        uint byteMask = 0u;
        if ((fieldMask & 1u) != 0) byteMask |= 0x0000_00FFu;
        if ((fieldMask & 2u) != 0) byteMask |= 0x0000_FF00u;
        if ((fieldMask & 4u) != 0) byteMask |= 0x00FF_0000u;
        if ((fieldMask & 8u) != 0) byteMask |= 0xFF00_0000u;

        if (r)
        {
            SetSpsr((GetSpsr() & ~byteMask) | (val & byteMask));
        }
        else
        {
            if (!IsPrivileged)
            {
                byteMask &= 0xFF00_0000u; // User mode may only modify flags
            }
            // MSR never modifies the T bit directly in ARMv5
            byteMask &= ~CpsrBits.T;
            SetCpsr((_cpsr & ~byteMask) | (val & byteMask));
        }
    }

    private void ExecuteArmMultiply(uint insn)
    {
        bool acc = (insn & (1u << 21)) != 0;
        bool s = (insn & (1u << 20)) != 0;
        int rd = (int)((insn >> 16) & 0xFu);
        int rn = (int)((insn >> 12) & 0xFu);
        int rs = (int)((insn >> 8) & 0xFu);
        int rm = (int)(insn & 0xFu);

        uint res = _r[rm] * _r[rs];
        if (acc) res += _r[rn];
        _r[rd] = res;
        if (s) SetNz(res);
    }

    private void ExecuteArmMultiplyLong(uint insn)
    {
        bool signed = (insn & (1u << 22)) != 0;
        bool acc = (insn & (1u << 21)) != 0;
        bool s = (insn & (1u << 20)) != 0;
        int rdHi = (int)((insn >> 16) & 0xFu);
        int rdLo = (int)((insn >> 12) & 0xFu);
        int rs = (int)((insn >> 8) & 0xFu);
        int rm = (int)(insn & 0xFu);

        ulong res;
        if (signed)
        {
            long prod = (long)(int)_r[rm] * (long)(int)_r[rs];
            if (acc)
            {
                long existing = ((long)_r[rdHi] << 32) | _r[rdLo];
                prod += existing;
            }
            res = (ulong)prod;
        }
        else
        {
            res = (ulong)_r[rm] * _r[rs];
            if (acc)
            {
                res += ((ulong)_r[rdHi] << 32) | _r[rdLo];
            }
        }

        _r[rdLo] = (uint)res;
        _r[rdHi] = (uint)(res >> 32);
        if (s)
        {
            uint f = _cpsr & ~(CpsrBits.N | CpsrBits.Z);
            if ((res & 0x8000_0000_0000_0000ul) != 0) f |= CpsrBits.N;
            if (res == 0ul) f |= CpsrBits.Z;
            _cpsr = f;
        }
    }

    private void ExecuteArmSaturating(uint insn)
    {
        uint op = (insn >> 21) & 0x3u;
        int rn = (int)((insn >> 16) & 0xFu);
        int rd = (int)((insn >> 12) & 0xFu);
        int rm = (int)(insn & 0xFu);

        int a = (int)_r[rm];
        int b = (int)_r[rn];
        bool sat1 = false, sat2 = false;

        if (op >= 2u) // QDADD / QDSUB doubles Rn first with saturation
        {
            b = Saturate32((long)b * 2L, out sat1);
        }

        long combined = (op & 1u) == 0 ? (long)a + b : (long)a - b;
        _r[rd] = (uint)Saturate32(combined, out sat2);
        if (sat1 || sat2) _cpsr |= CpsrBits.Q;
    }

    private void ExecuteArmDspMultiply(uint insn)
    {
        uint op = (insn >> 21) & 0x3u;
        int rd = (int)((insn >> 16) & 0xFu);
        int rn = (int)((insn >> 12) & 0xFu);
        int rs = (int)((insn >> 8) & 0xFu);
        int rm = (int)(insn & 0xFu);
        bool x = (insn & (1u << 5)) != 0;
        bool y = (insn & (1u << 6)) != 0;

        int op1 = x ? (short)(_r[rm] >> 16) : (short)_r[rm];
        int op2 = y ? (short)(_r[rs] >> 16) : (short)_r[rs];

        switch (op)
        {
            case 0b00: // SMLAxy
            {
                long sum = (long)(op1 * op2) + (int)_r[rn];
                _r[rd] = (uint)sum;
                if (sum != (int)sum) _cpsr |= CpsrBits.Q;
                break;
            }
            case 0b01: // SMLAWy (x==0) or SMULWy (x==1)
            {
                long prod = ((long)(int)_r[rm] * op2) >> 16;
                if (!x)
                {
                    long sum = prod + (int)_r[rn];
                    _r[rd] = (uint)sum;
                    if (sum != (int)sum) _cpsr |= CpsrBits.Q;
                }
                else
                {
                    _r[rd] = (uint)prod;
                }
                break;
            }
            case 0b10: // SMLALxy
            {
                long acc = ((long)_r[rd] << 32) | _r[rn];
                acc += (long)(op1 * op2);
                _r[rn] = (uint)acc;
                _r[rd] = (uint)(acc >> 32);
                break;
            }
            case 0b11: // SMULxy
                _r[rd] = (uint)(op1 * op2);
                break;
        }
    }

    private void ExecuteArmSwap(uint insn)
    {
        bool isByte = (insn & (1u << 22)) != 0;
        int rn = (int)((insn >> 16) & 0xFu);
        int rd = (int)((insn >> 12) & 0xFu);
        int rm = (int)(insn & 0xFu);
        uint addr = _r[rn];

        if (isByte)
        {
            if (!TryRead8(addr, out byte oldVal)) return;
            if (!TryWrite8(addr, (byte)_r[rm])) return;
            _r[rd] = oldVal;
        }
        else
        {
            if (!TryRead32(addr, out uint oldVal)) return;
            if (!TryWrite32(addr, _r[rm])) return;
            _r[rd] = oldVal;
        }
    }

    private void ExecuteArmSingleTransfer(uint insn, bool isRegOffset)
    {
        bool p = (insn & (1u << 24)) != 0; // pre-index
        bool u = (insn & (1u << 23)) != 0; // up (+offset)
        bool b = (insn & (1u << 22)) != 0; // byte
        bool w = (insn & (1u << 21)) != 0; // writeback (or force user when P=0)
        bool l = (insn & (1u << 20)) != 0; // load
        int rn = (int)((insn >> 16) & 0xFu);
        int rd = (int)((insn >> 12) & 0xFu);

        bool forceUser = !p && w;
        bool writeback = !p || w;

        uint offset;
        if (!isRegOffset)
        {
            offset = insn & 0xFFFu;
        }
        else
        {
            uint rmVal = _r[(int)(insn & 0xFu)];
            uint shiftType = (insn >> 5) & 0x3u;
            uint shiftAmt = (insn >> 7) & 0x1Fu;
            bool dummyC = (_cpsr & CpsrBits.C) != 0;
            offset = ShiftImm(rmVal, shiftType, shiftAmt, ref dummyC);
        }

        uint baseAddr = _r[rn];
        uint indexed = u ? baseAddr + offset : baseAddr - offset;
        uint addr = p ? indexed : baseAddr;

        if (l)
        {
            uint loaded;
            if (b)
            {
                if (!TryRead8(addr, out byte bv, forceUser)) return; // base untouched on abort
                loaded = bv;
            }
            else
            {
                if (!TryRead32(addr, out loaded, forceUser)) return;
            }

            if (writeback && rn != rd)
            {
                _r[rn] = indexed;
            }

            if (rd == 15)
            {
                // ARMv5T: LDR PC interworks via bit 0
                BranchTo(loaded, interwork: true);
            }
            else
            {
                _r[rd] = loaded;
            }
        }
        else
        {
            uint val = _r[rd]; // R15 is insnAddr + 8 on ARM926EJ-S
            bool ok = b
                ? TryWrite8(addr, (byte)val, forceUser)
                : TryWrite32(addr, val, forceUser);
            if (!ok) return; // base untouched on abort

            if (writeback)
            {
                _r[rn] = indexed;
            }
        }
    }

    private void ExecuteArmExtraTransfer(uint insn)
    {
        bool p = (insn & (1u << 24)) != 0;
        bool u = (insn & (1u << 23)) != 0;
        bool imm = (insn & (1u << 22)) != 0;
        bool w = (insn & (1u << 21)) != 0;
        bool l = (insn & (1u << 20)) != 0;
        int rn = (int)((insn >> 16) & 0xFu);
        int rd = (int)((insn >> 12) & 0xFu);
        uint sh = (insn >> 5) & 0x3u; // 01=H, 10=SB/LDRD, 11=SH/STRD

        uint offset = imm
            ? (((insn >> 4) & 0xF0u) | (insn & 0xFu))
            : _r[(int)(insn & 0xFu)];

        uint baseAddr = _r[rn];
        uint indexed = u ? baseAddr + offset : baseAddr - offset;
        uint addr = p ? indexed : baseAddr;
        bool writeback = !p || w;

        if (!l)
        {
            switch (sh)
            {
                case 0b01: // STRH
                    if (!TryWrite16(addr, (ushort)_r[rd])) return;
                    if (writeback) _r[rn] = indexed;
                    return;

                case 0b10: // LDRD (ARMv5TE)
                    if (!TryRead32(addr, out uint lo, rotateUnaligned: false)) return;
                    if (!TryRead32(addr + 4u, out uint hi, rotateUnaligned: false)) return;
                    if (writeback) _r[rn] = indexed;
                    _r[rd] = lo;
                    if (rd + 1 < 16) _r[rd + 1] = hi;
                    return;

                case 0b11: // STRD (ARMv5TE)
                    if (!TryWrite32(addr, _r[rd])) return;
                    if (!TryWrite32(addr + 4u, rd + 1 < 16 ? _r[rd + 1] : _r[15])) return;
                    if (writeback) _r[rn] = indexed;
                    return;
            }
        }
        else
        {
            uint loaded;
            switch (sh)
            {
                case 0b01: // LDRH
                    if (!TryRead16(addr, out ushort hu)) return;
                    loaded = hu;
                    break;
                case 0b10: // LDRSB
                    if (!TryRead8(addr, out byte sb)) return;
                    loaded = (uint)(sbyte)sb;
                    break;
                case 0b11: // LDRSH
                    if (!TryRead16(addr, out ushort hs)) return;
                    loaded = (uint)(short)hs;
                    break;
                default:
                    RaiseUndefined(insn);
                    return;
            }

            if (writeback && rn != rd) _r[rn] = indexed;
            if (rd == 15) BranchTo(loaded, interwork: false);
            else _r[rd] = loaded;
        }
    }

    private void ExecuteArmBlockTransfer(uint insn)
    {
        bool p = (insn & (1u << 24)) != 0;
        bool u = (insn & (1u << 23)) != 0;
        bool s = (insn & (1u << 22)) != 0;
        bool w = (insn & (1u << 21)) != 0;
        bool l = (insn & (1u << 20)) != 0;
        int rn = (int)((insn >> 16) & 0xFu);
        uint regList = insn & 0xFFFFu;

        int count = BitOperations.PopCount(regList);
        uint origRn = _r[rn];
        uint finalRn = u ? origRn + (uint)(count * 4) : origRn - (uint)(count * 4);
        uint startAddr = (u, p) switch
        {
            (true, false) => origRn,                           // IA
            (true, true) => origRn + 4u,                       // IB
            (false, false) => origRn - (uint)(count * 4) + 4u, // DA
            (false, true) => origRn - (uint)(count * 4),       // DB
        };

        bool loadPc = (regList & (1u << 15)) != 0;
        bool userBank = s && (!l || !loadPc);
        uint addr = startAddr;

        if (l)
        {
            // Load into temporary buffer first so Base-Restored Data Abort preserves Rn & state cleanly
            Span<uint> loaded = stackalloc uint[16];
            for (int i = 0; i < 16; i++)
            {
                if ((regList & (1u << i)) == 0) continue;
                if (!TryRead32(addr, out loaded[i], rotateUnaligned: false))
                {
                    // Base-restored abort: leave Rn untouched.
                    return;
                }
                addr += 4u;
            }

            if (w && (regList & (1u << rn)) == 0)
            {
                _r[rn] = finalRn;
            }

            for (int i = 0; i < 15; i++)
            {
                if ((regList & (1u << i)) == 0) continue;
                if (userBank) WriteUserReg(i, loaded[i]);
                else _r[i] = loaded[i];
            }

            if (loadPc)
            {
                if (s)
                {
                    // LDM {..., PC}^ : restore CPSR from SPSR
                    SetCpsr(GetSpsr());
                    BranchTo(loaded[15], interwork: false);
                }
                else
                {
                    // ARMv5T: LDM loading PC interworks via bit 0
                    BranchTo(loaded[15], interwork: true);
                }
            }
        }
        else
        {
            // STM
            bool first = true;
            for (int i = 0; i < 16; i++)
            {
                if ((regList & (1u << i)) == 0) continue;
                uint val = userBank ? ReadUserReg(i) : _r[i];
                // ARM926: if Rn is in list and writeback is set, store old value if lowest, else new value
                if (i == rn && w && !first && !userBank)
                {
                    val = finalRn;
                }
                if (!TryWrite32(addr, val))
                {
                    return; // Base-restored abort: Rn untouched
                }
                addr += 4u;
                first = false;
            }

            if (w)
            {
                _r[rn] = finalRn;
            }
        }
    }

    private void ExecuteArmCoprocessor(uint insn)
    {
        uint cpNum = (insn >> 8) & 0xFu;
        if (cpNum != 15u || (insn & (1u << 4)) == 0)
        {
            RaiseUndefined(insn);
            return;
        }

        if (!IsPrivileged)
        {
            RaiseUndefined(insn);
            return;
        }

        bool isMrc = (insn & (1u << 20)) != 0;
        uint crn = (insn >> 16) & 0xFu;
        int rd = (int)((insn >> 12) & 0xFu);
        uint op2 = (insn >> 5) & 0x7u;
        uint crm = insn & 0xFu;

        if (isMrc)
        {
            uint val = Mmu.ReadCp15(crn, crm, op2);
            if (rd == 15)
            {
                // MRC to R15 updates CPSR NZCV flags [31:28] (used by ARM926 test-and-clean DCache).
                _cpsr = (_cpsr & ~CpsrBits.NzcvMask) | (val & CpsrBits.NzcvMask);
            }
            else
            {
                _r[rd] = val;
            }
        }
        else
        {
            Mmu.WriteCp15(crn, crm, op2, _r[rd]);
        }
    }
}
