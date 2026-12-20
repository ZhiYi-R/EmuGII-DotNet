using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 12-bit Low-Resolution ADC (LRADC) at APBX slot 8 (0x8005_0000).
/// Datasheet Chapter 28 (p.801-842): 8 virtual channels mapped to 16 physical analog inputs
/// via HW_LRADC_CTRL4, optional DIVIDE_BY_TWO attenuator (CTRL2[31:24]), 1.85 V full-scale Vref,
/// and built-in hardware dividers on VDDIO (2:1) and VDD5V (4:1).
/// </summary>
public sealed class LradcController : StmpRegisterBlock
{
    public override string Name => "LRADC";

    private const double VrefMv = 1850.0;

    private readonly IcollController _icoll;
    private readonly PowerController _power;

    private uint _ctrl0;
    private uint _ctrl1;
    private uint _ctrl2;
    private uint _ctrl3;
    private uint _ctrl4;
    private uint _conversion;
    private readonly uint[] _ch = new uint[8];
    private readonly uint[] _delay = new uint[4];

    /// <summary>Simulated SoC die temperature in degrees Celsius (read via physical channels 8 &amp; 9).</summary>
    public double DieTemperatureC { get; set; } = 32.0;

    public LradcController(IcollController icoll, PowerController power)
    {
        _icoll = icoll;
        _power = power;
        Reset();
    }

    public override void Reset()
    {
        _ctrl0 = BitSftrst | BitClkgate;
        _ctrl1 = 0u;
        _ctrl2 = 1u << 15; // TEMPSENSE_PWD = 1 on reset
        _ctrl3 = 0u;
        _ctrl4 = 0x7654_3210u; // Virtual channel i -> Physical channel i
        _conversion = 0u;
        Array.Clear(_ch);
        Array.Clear(_delay);
        for (int i = 0; i < 8; i++)
        {
            _icoll.SetIrq(StmpIrq.LradcCh0 + i, false);
        }
    }

    private uint SampleVirtualChannel(int virtCh)
    {
        int physCh = (int)((_ctrl4 >> (virtCh * 4)) & 0xFu);
        bool divByTwo = (_ctrl2 & (1u << (24 + virtCh))) != 0;
        bool tempPwd = (_ctrl2 & (1u << 15)) != 0;

        // Datasheet Ch.28 p.801-802 & Table 1097: analog voltage presented to the 12-bit SAR (1.85 V FS)
        double inputMv = physCh switch
        {
            6 => 3300.0 / 2.0,                                       // VDDIO (built-in 2:1 divider)
            7 => _power.BatteryVoltageMv,                            // BATT (single-cell alkaline/NiMH: direct 1:1)
            8 => tempPwd ? 0.0 : 451.7,                              // PMOS_THIN (Temp0 ~ 1000 counts)
            9 => tempPwd ? 0.0 : 451.7 + ((DieTemperatureC + 273.15) * 1000.0 / 253.0) * (VrefMv / 4095.0), // NMOS_THIN (Temp1)
            14 => 1200.0,                                            // Bandgap VBG (~1.20 V)
            15 => _power.Usb5vConnected ? (5000.0 / 4.0) : 0.0,      // VDD5V (built-in 4:1 divider)
            _ => 0.0,
        };

        if (divByTwo) inputMv *= 0.5;
        uint counts = (uint)Math.Clamp(Math.Round(inputMv / VrefMv * 4095.0), 0.0, 4095.0);
        return counts;
    }

    private void SyncIrqs()
    {
        for (int i = 0; i < 8; i++)
        {
            bool pending = (_ctrl1 & (1u << i)) != 0;
            bool enabled = (_ctrl1 & (1u << (16 + i))) != 0;
            _icoll.SetIrq(StmpIrq.LradcCh0 + i, pending && enabled);
        }
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _ctrl0,
            0x10u => _ctrl1,
            0x20u => _ctrl2,
            0x30u => _ctrl3,
            0x40u => 0x00FF_0000u, // STATUS: channels 0..7 present
            >= 0x50u and <= 0xC0u => _ch[(baseOffset - 0x50u) >> 4],
            >= 0xD0u and <= 0x100u => _delay[(baseOffset - 0xD0u) >> 4],
            0x130u => _conversion,
            0x140u => _ctrl4,
            0x150u => 0x0100_0000u,
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
            {
                _ctrl0 = ApplySftrstClkgate(_ctrl0, value, () =>
                {
                    _ctrl1 = 0u;
                    _ctrl2 = 1u << 15;
                    _ctrl3 = 0u;
                    _ctrl4 = 0x7654_3210u;
                    _conversion = 0u;
                    Array.Clear(_ch);
                    Array.Clear(_delay);
                    SyncIrqs();
                });

                uint scheduled = _ctrl0 & 0xFFu;
                if (scheduled != 0 && (_ctrl0 & (BitSftrst | BitClkgate)) == 0)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        if ((scheduled & (1u << i)) == 0) continue;
                        uint sample = SampleVirtualChannel(i) & 0x3FFFFu;
                        bool accumulate = (_ch[i] & (1u << 29)) != 0;
                        uint val = accumulate ? ((_ch[i] & 0x3FFFFu) + sample) & 0x3FFFFu : sample;
                        uint toggled = (_ch[i] ^ (1u << 31)) & (1u << 31);
                        _ch[i] = (_ch[i] & ~0x8003_FFFFu) | toggled | val;
                        _ctrl1 |= (1u << i);
                    }
                    _ctrl0 &= ~0xFFu;
                    SyncIrqs();
                }
                break;
            }
            case 0x10u:
                _ctrl1 = value;
                SyncIrqs();
                break;
            case 0x20u: _ctrl2 = value; break;
            case 0x30u: _ctrl3 = value; break;
            case >= 0x50u and <= 0xC0u:
                _ch[(baseOffset - 0x50u) >> 4] = value;
                break;
            case >= 0xD0u and <= 0x100u:
                _delay[(baseOffset - 0xD0u) >> 4] = value;
                break;
            case 0x130u: _conversion = value; break;
            case 0x140u: _ctrl4 = value; break;
        }
    }
}
