using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Clock Generation and Control (CLKCTRL) at APBX slot 0 (0x8004_0000).
/// Datasheet Chapter 4 (p.51-74).
/// </summary>
public sealed class ClkctrlController : StmpRegisterBlock
{
    public override string Name => "CLKCTRL";

    private uint _pllCtrl0;
    private uint _pllCtrl1;
    private uint _cpu;
    private uint _hbus;
    private uint _xbus;
    private uint _xtal;
    private uint _pix;
    private uint _ssp;
    private uint _gpmi;
    private uint _spdif;
    private uint _emi;
    private uint _ir;
    private uint _saif;
    private uint _frac;
    private uint _clkSeq;
    private uint _reset;

    public event Action? ChipResetRequested;

    public ClkctrlController()
    {
        Reset();
    }

    public override void Reset()
    {
        _pllCtrl0 = 0x0000_0000u;
        _pllCtrl1 = 0x0000_01F4u; // LOCK=0 until PLLCTRL0.POWER=1
        _cpu = 0x0001_0001u;      // DIV_XTAL=1, DIV_CPU=1
        _hbus = 0x0000_0001u;     // DIV=1
        _xbus = 0x0000_0001u;
        _xtal = 0x0000_0001u;
        _pix = 0x8000_0001u;      // CLKGATE=1, DIV=1
        _ssp = 0x8000_0001u;
        _gpmi = 0x8000_0001u;
        _spdif = 0u;
        _emi = 0x0000_0001u;
        _ir = 0u;
        _saif = 0u;
        // Default FRAC: CPUFRAC=18, PIXFRAC=18, IOFRAC=18, clocks gated
        _frac = (1u << 31) | (18u << 24) | (1u << 23) | (18u << 16) | (1u << 7) | 18u;
        _clkSeq = 0x0000_00FFu;   // All domains initially bypassed to 24 MHz XTAL
        _reset = 0u;
    }

    public uint CpuFrequencyMhz
    {
        get
        {
            if ((_clkSeq & (1u << 7)) != 0) // BYPASS_CPU -> 24 MHz XTAL
            {
                uint xdiv = (_cpu >> 16) & 0x3FFu;
                return xdiv > 0 ? 24u / xdiv : 24u;
            }
            uint frac = _frac & 0x3Fu;
            uint div = _cpu & 0x3FFu;
            if (frac < 18u) frac = 18u;
            if (div < 1u) div = 1u;
            return (480u * 18u) / (frac * div);
        }
    }

    public bool InterruptWaitEnabled => (_cpu & (1u << 12)) != 0;

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _pllCtrl0,
            0x10u => ((_pllCtrl0 & (1u << 16)) != 0) ? (_pllCtrl1 | (1u << 31)) : (_pllCtrl1 & ~(1u << 31)),
            0x20u => _cpu & ~((1u << 29) | (1u << 28)), // BUSY_REF_XTAL=0, BUSY_REF_CPU=0
            0x30u => _hbus & ~(1u << 29),               // BUSY=0
            0x40u => _xbus & ~(1u << 31),
            0x50u => _xtal,
            0x60u => _pix & ~(1u << 29),
            0x70u => _ssp & ~(1u << 29),
            0x80u => _gpmi & ~(1u << 29),
            0x90u => _spdif,
            0xA0u => _emi & ~(1u << 28),
            0xB0u => _ir,
            0xC0u => _saif,
            0xD0u => _frac,
            0xE0u => _clkSeq,
            0xF0u => _reset,
            0x130u => 0u, // STATUS
            0x140u => 0x0100_0000u, // VERSION
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u: _pllCtrl0 = value; break;
            case 0x10u: _pllCtrl1 = value; break;
            case 0x20u: _cpu = value; break;
            case 0x30u: _hbus = value; break;
            case 0x40u: _xbus = value; break;
            case 0x50u: _xtal = value; break;
            case 0x60u: _pix = value; break;
            case 0x70u: _ssp = value; break;
            case 0x80u: _gpmi = value; break;
            case 0x90u: _spdif = value; break;
            case 0xA0u: _emi = value; break;
            case 0xB0u: _ir = value; break;
            case 0xC0u: _saif = value; break;
            case 0xD0u:
            {
                // Per STMP3770 RM & stmp_clkctrl.cpp: CPU_STABLE(bit 6), PIX_STABLE(bit 22), IO_STABLE(bit 30)
                // toggle whenever the corresponding fractional divider is updated/ungated.
                uint prevStable = _frac & ((1u << 30) | (1u << 22) | (1u << 6));
                uint next = (value & ~((1u << 30) | (1u << 22) | (1u << 6))) | prevStable;
                if ((value & 0x3Fu) != (_frac & 0x3Fu) || ((value ^ _frac) & (1u << 7)) != 0)
                    next ^= (1u << 6);
                if (((value >> 16) & 0x3Fu) != ((_frac >> 16) & 0x3Fu) || ((value ^ _frac) & (1u << 23)) != 0)
                    next ^= (1u << 22);
                if (((value >> 24) & 0x3Fu) != ((_frac >> 24) & 0x3Fu) || ((value ^ _frac) & (1u << 31)) != 0)
                    next ^= (1u << 30);
                _frac = next;
                break;
            }
            case 0xE0u: _clkSeq = value; break;
            case 0xF0u:
                _reset = value;
                if ((value & 0x3u) != 0)
                {
                    ChipResetRequested?.Invoke();
                }
                break;
        }
    }
}
