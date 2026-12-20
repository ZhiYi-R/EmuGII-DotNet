using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Digital Control (DIGCTL) at APBH slot 7 (0x8001_C000).
/// Provides DIGCTL_MICROSECONDS (1 MHz monotonic timer), entropy, scratch registers,
/// chip ID (STMP3770), and DIGCTL_MPTEn_LOC[0..7] bindings into hardware DFLPT.
/// </summary>
public sealed class DigctlController : StmpRegisterBlock
{
    public override string Name => "DIGCTL";

    private readonly Dflpt _dflpt;
    private readonly Func<ulong> _getMicroseconds;
    private readonly Random _rng = new();

    private uint _ctrl;
    private uint _ramCtrl;
    private uint _romCtrl;
    private uint _scratch0;
    private uint _scratch1;
    private uint _armCache;
    private uint _entropyLatched;
    private uint _usOffset;

    public DigctlController(Dflpt dflpt, Func<ulong> getMicroseconds)
    {
        _dflpt = dflpt;
        _getMicroseconds = getMicroseconds;
        Reset();
    }

    public override void Reset()
    {
        _ctrl = 0u;
        _ramCtrl = 0u;
        _romCtrl = 0u;
        _scratch0 = 0u;
        _scratch1 = 0u;
        _armCache = 0u;
        _entropyLatched = (uint)_rng.Next();
        _usOffset = 0u;
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        switch (baseOffset)
        {
            case 0x00u: return _ctrl;
            case 0x10u: return 0x0000_0003u; // DIGCTL_STATUS (package/speed defaults)
            case 0x20u: return (uint)(_getMicroseconds() * 24ul); // HCLKCOUNT proxy
            case 0x30u: return _ramCtrl;
            case 0x50u: return _romCtrl;
            case 0x90u:
                _entropyLatched = (uint)_rng.Next() ^ ((uint)_rng.Next() << 16);
                return _entropyLatched;
            case 0xA0u: return _entropyLatched;
            case 0xC0u: return (uint)_getMicroseconds() + _usOffset; // DIGCTL_MICROSECONDS
            case 0x290u: return _scratch0;
            case 0x2A0u: return _scratch1;
            case 0x2B0u: return _armCache;
            case 0x310u: return 0x3770_0000u; // DIGCTL_CHIPID: STMP3770 rev 0
            case >= 0x400u and <= 0x470u:
            {
                int slot = (int)((baseOffset - 0x400u) >> 4);
                return _dflpt.GetMpteLoc(slot);
            }
            default:
                return 0u;
        }
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u: _ctrl = value; break;
            case 0x30u: _ramCtrl = value; break;
            case 0x50u: _romCtrl = value; break;
            case 0xC0u: _usOffset = value - (uint)_getMicroseconds(); break;
            case 0x290u: _scratch0 = value; break;
            case 0x2A0u: _scratch1 = value; break;
            case 0x2B0u: _armCache = value; break;
            case >= 0x400u and <= 0x470u:
            {
                int slot = (int)((baseOffset - 0x400u) >> 4);
                _dflpt.SetMpteLoc(slot, value & 0xFFFu);
                break;
            }
        }
    }
}
