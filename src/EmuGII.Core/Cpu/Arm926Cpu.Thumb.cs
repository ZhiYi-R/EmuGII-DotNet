using System.Numerics;

namespace EmuGII.Core.Cpu;

public sealed unsafe partial class Arm926Cpu
{
    private void ExecuteThumb(ushort insn)
    {
        uint top5 = (uint)(insn >> 11);
        switch (top5)
        {
            // Format 1: Move shifted register (LSL / LSR / ASR imm5)
            case 0b00000:
            case 0b00001:
            case 0b00010:
            {
                uint op = (uint)((insn >> 11) & 3);
                uint imm5 = (uint)((insn >> 6) & 0x1F);
                int rs = (insn >> 3) & 7;
                int rd = insn & 7;
                bool carry = (_cpsr & CpsrBits.C) != 0;
                uint res = ShiftImm(_r[rs], op, imm5, ref carry);
                _r[rd] = res;
                SetNzc(res, carry);
                break;
            }

            // Format 2: Add / Subtract (reg or imm3)
            case 0b00011:
            {
                bool isImm = (insn & (1 << 10)) != 0;
                bool isSub = (insn & (1 << 9)) != 0;
                uint op2 = isImm ? (uint)((insn >> 6) & 7) : _r[(insn >> 6) & 7];
                int rs = (insn >> 3) & 7;
                int rd = insn & 7;
                _r[rd] = isSub ? SubWithFlags(_r[rs], op2, true) : AddWithFlags(_r[rs], op2, true);
                break;
            }

            // Format 3: MOV / CMP / ADD / SUB imm8
            case 0b00100: // MOV Rd, #imm8
            {
                int rd = (insn >> 8) & 7;
                uint imm = (uint)(insn & 0xFF);
                _r[rd] = imm;
                SetNz(imm);
                break;
            }
            case 0b00101: // CMP Rd, #imm8
            {
                int rd = (insn >> 8) & 7;
                SubWithFlags(_r[rd], (uint)(insn & 0xFF), true);
                break;
            }
            case 0b00110: // ADD Rd, #imm8
            {
                int rd = (insn >> 8) & 7;
                _r[rd] = AddWithFlags(_r[rd], (uint)(insn & 0xFF), true);
                break;
            }
            case 0b00111: // SUB Rd, #imm8
            {
                int rd = (insn >> 8) & 7;
                _r[rd] = SubWithFlags(_r[rd], (uint)(insn & 0xFF), true);
                break;
            }

            // Format 4 (ALU) / Format 5 (Hi-reg, BX, BLX) / Format 6 (PC-rel LDR)
            case 0b01000:
                if ((insn & 0x0400) == 0)
                {
                    ExecuteThumbAlu(insn);
                }
                else
                {
                    ExecuteThumbHiReg(insn);
                }
                break;

            case 0b01001: // PC-relative load: LDR Rd, [PC, #imm8*4]
            {
                int rd = (insn >> 8) & 7;
                uint addr = (_r[15] & ~3u) + (uint)((insn & 0xFF) << 2);
                if (TryRead32(addr, out uint v)) _r[rd] = v;
                break;
            }

            // Format 7 & 8: Load/Store register offset (word/byte/halfword/signed)
            case 0b01010:
            case 0b01011:
            {
                uint op = (uint)((insn >> 9) & 7);
                int ro = (insn >> 6) & 7;
                int rb = (insn >> 3) & 7;
                int rd = insn & 7;
                uint addr = _r[rb] + _r[ro];
                switch (op)
                {
                    case 0b000: TryWrite32(addr, _r[rd]); break;                                  // STR
                    case 0b001: TryWrite16(addr, (ushort)_r[rd]); break;                          // STRH
                    case 0b010: TryWrite8(addr, (byte)_r[rd]); break;                             // STRB
                    case 0b011: if (TryRead8(addr, out byte sb)) _r[rd] = (uint)(sbyte)sb; break; // LDRSB
                    case 0b100: if (TryRead32(addr, out uint w)) _r[rd] = w; break;               // LDR
                    case 0b101: if (TryRead16(addr, out ushort h)) _r[rd] = h; break;             // LDRH
                    case 0b110: if (TryRead8(addr, out byte b)) _r[rd] = b; break;                // LDRB
                    case 0b111: if (TryRead16(addr, out ushort sh)) _r[rd] = (uint)(short)sh; break; // LDRSH
                }
                break;
            }

            // Format 9: Load/Store immediate offset (word/byte)
            case 0b01100: // STR Rd, [Rb, #imm5*4]
                TryWrite32(_r[(insn >> 3) & 7] + (uint)(((insn >> 6) & 0x1F) << 2), _r[insn & 7]);
                break;
            case 0b01101: // LDR Rd, [Rb, #imm5*4]
                if (TryRead32(_r[(insn >> 3) & 7] + (uint)(((insn >> 6) & 0x1F) << 2), out uint lw))
                    _r[insn & 7] = lw;
                break;
            case 0b01110: // STRB Rd, [Rb, #imm5]
                TryWrite8(_r[(insn >> 3) & 7] + (uint)((insn >> 6) & 0x1F), (byte)_r[insn & 7]);
                break;
            case 0b01111: // LDRB Rd, [Rb, #imm5]
                if (TryRead8(_r[(insn >> 3) & 7] + (uint)((insn >> 6) & 0x1F), out byte lb))
                    _r[insn & 7] = lb;
                break;

            // Format 10: Load/Store halfword immediate
            case 0b10000: // STRH
                TryWrite16(_r[(insn >> 3) & 7] + (uint)(((insn >> 6) & 0x1F) << 1), (ushort)_r[insn & 7]);
                break;
            case 0b10001: // LDRH
                if (TryRead16(_r[(insn >> 3) & 7] + (uint)(((insn >> 6) & 0x1F) << 1), out ushort lh))
                    _r[insn & 7] = lh;
                break;

            // Format 11: SP-relative Load/Store
            case 0b10010: // STR Rd, [SP, #imm8*4]
                TryWrite32(_r[13] + (uint)((insn & 0xFF) << 2), _r[(insn >> 8) & 7]);
                break;
            case 0b10011: // LDR Rd, [SP, #imm8*4]
                if (TryRead32(_r[13] + (uint)((insn & 0xFF) << 2), out uint spw))
                    _r[(insn >> 8) & 7] = spw;
                break;

            // Format 12: Load address (PC / SP)
            case 0b10100: // ADD Rd, PC, #imm8*4
                _r[(insn >> 8) & 7] = (_r[15] & ~3u) + (uint)((insn & 0xFF) << 2);
                break;
            case 0b10101: // ADD Rd, SP, #imm8*4
                _r[(insn >> 8) & 7] = _r[13] + (uint)((insn & 0xFF) << 2);
                break;

            // Format 13/14: Adjust SP, PUSH, POP, BKPT
            case 0b10110:
            case 0b10111:
                ExecuteThumbMisc(insn);
                break;

            // Format 15: Multiple Load/Store (STMIA / LDMIA)
            case 0b11000: // STMIA Rb!, {Rlist}
            {
                int rb = (insn >> 8) & 7;
                uint list = (uint)(insn & 0xFF);
                uint origRb = _r[rb];
                uint addr = origRb;
                int count = BitOperations.PopCount(list);
                uint finalRb = origRb + (uint)(count * 4);
                bool first = true;
                for (int i = 0; i < 8; i++)
                {
                    if ((list & (1u << i)) == 0) continue;
                    uint val = (i == rb && !first) ? finalRb : _r[i];
                    if (!TryWrite32(addr, val)) return; // base-restored abort
                    addr += 4u;
                    first = false;
                }
                _r[rb] = finalRb;
                break;
            }
            case 0b11001: // LDMIA Rb!, {Rlist}
            {
                int rb = (insn >> 8) & 7;
                uint list = (uint)(insn & 0xFF);
                uint addr = _r[rb];
                Span<uint> vals = stackalloc uint[8];
                for (int i = 0; i < 8; i++)
                {
                    if ((list & (1u << i)) == 0) continue;
                    if (!TryRead32(addr, out vals[i], rotateUnaligned: false)) return;
                    addr += 4u;
                }
                if ((list & (1u << rb)) == 0) _r[rb] = addr;
                for (int i = 0; i < 8; i++)
                {
                    if ((list & (1u << i)) != 0) _r[i] = vals[i];
                }
                break;
            }

            // Format 16 & 17: Conditional branch & SWI
            case 0b11010:
            case 0b11011:
            {
                uint cond = (uint)((insn >> 8) & 0xF);
                if (cond == 0xFu)
                {
                    RaiseSwi();
                }
                else if (cond == 0xEu)
                {
                    RaiseUndefined(insn);
                }
                else if (CheckCond(cond))
                {
                    int off = (sbyte)(insn & 0xFF) << 1;
                    _nextPc = (uint)(_r[15] + off) & ~1u;
                }
                break;
            }

            // Format 18: Unconditional branch B
            case 0b11100:
            {
                int off = ((int)(insn << 21) >> 20); // sign-extend 11-bit and << 1
                _nextPc = (uint)(_r[15] + off) & ~1u;
                break;
            }

            // Format 19: BLX (suffix, ARMv5T)
            case 0b11101:
            {
                if ((insn & 1) != 0)
                {
                    RaiseUndefined(insn);
                    break;
                }
                uint target = (_r[14] + (uint)((insn & 0x7FF) << 1)) & ~3u;
                _r[14] = (_currentInsnPc + 2u) | 1u;
                _cpsr &= ~CpsrBits.T;
                _nextPc = target;
                break;
            }

            // Format 19: BL / BLX prefix
            case 0b11110:
            {
                int hi = ((int)(insn << 21) >> 9); // sign-extend 11-bit and << 12
                _r[14] = (uint)(_r[15] + hi);
                break;
            }

            // Format 19: BL suffix
            case 0b11111:
            {
                uint target = (_r[14] + (uint)((insn & 0x7FF) << 1)) & ~1u;
                _r[14] = (_currentInsnPc + 2u) | 1u;
                _nextPc = target;
                break;
            }
        }
    }

    private void ExecuteThumbAlu(ushort insn)
    {
        uint op = (uint)((insn >> 6) & 0xF);
        int rs = (insn >> 3) & 7;
        int rd = insn & 7;
        uint a = _r[rd];
        uint b = _r[rs];
        bool c = (_cpsr & CpsrBits.C) != 0;

        switch (op)
        {
            case 0x0: _r[rd] = a & b; SetNz(_r[rd]); break;                                 // AND
            case 0x1: _r[rd] = a ^ b; SetNz(_r[rd]); break;                                 // EOR
            case 0x2: _r[rd] = ShiftReg(a, 0, b & 0xFFu, ref c); SetNzc(_r[rd], c); break;  // LSL
            case 0x3: _r[rd] = ShiftReg(a, 1, b & 0xFFu, ref c); SetNzc(_r[rd], c); break;  // LSR
            case 0x4: _r[rd] = ShiftReg(a, 2, b & 0xFFu, ref c); SetNzc(_r[rd], c); break;  // ASR
            case 0x5: _r[rd] = AdcWithFlags(a, b, c, true); break;                          // ADC
            case 0x6: _r[rd] = SbcWithFlags(a, b, c, true); break;                          // SBC
            case 0x7: _r[rd] = ShiftReg(a, 3, b & 0xFFu, ref c); SetNzc(_r[rd], c); break;  // ROR
            case 0x8: SetNz(a & b); break;                                                  // TST
            case 0x9: _r[rd] = SubWithFlags(0u, b, true); break;                            // NEG
            case 0xA: SubWithFlags(a, b, true); break;                                      // CMP
            case 0xB: AddWithFlags(a, b, true); break;                                      // CMN
            case 0xC: _r[rd] = a | b; SetNz(_r[rd]); break;                                 // ORR
            case 0xD: _r[rd] = a * b; SetNz(_r[rd]); break;                                 // MUL
            case 0xE: _r[rd] = a & ~b; SetNz(_r[rd]); break;                                // BIC
            case 0xF: _r[rd] = ~b; SetNz(_r[rd]); break;                                    // MVN
        }
    }

    private void ExecuteThumbHiReg(ushort insn)
    {
        uint op = (uint)((insn >> 8) & 3);
        int h1 = (insn >> 7) & 1;
        int h2 = (insn >> 6) & 1;
        int rs = ((insn >> 3) & 7) | (h2 << 3);
        int rd = (insn & 7) | (h1 << 3);

        switch (op)
        {
            case 0: // ADD
            {
                uint res = _r[rd] + _r[rs];
                if (rd == 15) _nextPc = res & ~1u;
                else _r[rd] = res;
                break;
            }
            case 1: // CMP
                SubWithFlags(_r[rd], _r[rs], true);
                break;
            case 2: // MOV
            {
                uint res = _r[rs];
                if (rd == 15) _nextPc = res & ~1u;
                else _r[rd] = res;
                break;
            }
            case 3: // BX / BLX Rm
            {
                uint target = _r[rs];
                if (h1 != 0) // BLX Rm (ARMv5T)
                {
                    _r[14] = (_currentInsnPc + 2u) | 1u;
                }
                BranchTo(target, interwork: true);
                break;
            }
        }
    }

    private void ExecuteThumbMisc(ushort insn)
    {
        uint sub = (uint)((insn >> 8) & 0xF);
        switch (sub)
        {
            case 0x0: // ADD/SUB SP, #imm7*4
            {
                uint imm = (uint)((insn & 0x7F) << 2);
                if ((insn & 0x80) != 0) _r[13] -= imm;
                else _r[13] += imm;
                break;
            }
            case 0x4: // PUSH {Rlist}
            case 0x5: // PUSH {Rlist, LR}
            {
                bool pushLr = (sub & 1u) != 0;
                uint list = (uint)(insn & 0xFF);
                int count = BitOperations.PopCount(list) + (pushLr ? 1 : 0);
                uint newSp = _r[13] - (uint)(count * 4);
                uint addr = newSp;
                for (int i = 0; i < 8; i++)
                {
                    if ((list & (1u << i)) == 0) continue;
                    if (!TryWrite32(addr, _r[i])) return; // base-restored abort
                    addr += 4u;
                }
                if (pushLr)
                {
                    if (!TryWrite32(addr, _r[14])) return;
                }
                _r[13] = newSp;
                break;
            }
            case 0xC: // POP {Rlist}
            case 0xD: // POP {Rlist, PC}
            {
                bool popPc = (sub & 1u) != 0;
                uint list = (uint)(insn & 0xFF);
                uint addr = _r[13];
                Span<uint> vals = stackalloc uint[8];
                for (int i = 0; i < 8; i++)
                {
                    if ((list & (1u << i)) == 0) continue;
                    if (!TryRead32(addr, out vals[i], rotateUnaligned: false)) return;
                    addr += 4u;
                }
                uint pcVal = 0u;
                if (popPc)
                {
                    if (!TryRead32(addr, out pcVal, rotateUnaligned: false)) return;
                    addr += 4u;
                }
                _r[13] = addr;
                for (int i = 0; i < 8; i++)
                {
                    if ((list & (1u << i)) != 0) _r[i] = vals[i];
                }
                if (popPc)
                {
                    // ARMv5T: POP {..., PC} interworks via bit 0!
                    BranchTo(pcVal, interwork: true);
                }
                break;
            }
            case 0xE: // BKPT
                RaisePrefetchAbort(_currentInsnPc, 0x02u);
                break;
            default:
                RaiseUndefined(insn);
                break;
        }
    }
}
