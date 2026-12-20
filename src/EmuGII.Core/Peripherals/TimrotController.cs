using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Timers and Rotary Decoder (TIMROT) at APBX slot 0x14 (0x8006_8000).
/// Datasheet Chapter 18 (p.595-616). Drives FreeRTOS 1 kHz tick via TIMER0 (32 kHz XTAL).
/// </summary>
public sealed class TimrotController : StmpRegisterBlock
{
    public override string Name => "TIMROT";

    private const uint BitIrq = 1u << 15;
    private const uint BitIrqEn = 1u << 14;
    private const uint BitUpdate = 1u << 7;
    private const uint BitReload = 1u << 6;

    private struct TimerChannel
    {
        public uint Ctrl;
        public ushort FixedCount;
        public ushort RunningCount;
        public double FractionalTicks;
    }

    private readonly IcollController _icoll;
    private uint _rotCtrl;
    private readonly TimerChannel[] _timers = new TimerChannel[4];

    public TimrotController(IcollController icoll)
    {
        _icoll = icoll;
        Reset();
    }

    public override void Reset()
    {
        _rotCtrl = BitSftrst | BitClkgate;
        for (int i = 0; i < 4; i++)
        {
            _timers[i] = default;
            _icoll.SetIrq(StmpIrq.Timer0 + i, false);
        }
    }

    private static double GetSourceHz(uint ctrl)
    {
        uint select = ctrl & 0xFu;
        uint prescale = (ctrl >> 4) & 0x3u;
        double baseHz = select switch
        {
            8u => 32000.0,  // 32KHZ_XTAL (nominal 32 kHz)
            9u => 8000.0,   // 8KHZ_XTAL
            10u => 4000.0,  // 4KHZ_XTAL
            11u => 1000.0,  // 1KHZ_XTAL
            12u => 32768.0, // TICK_ALWAYS / 32768
            _ => 0.0,
        };
        double div = prescale switch
        {
            0 => 1.0,
            1 => 2.0,
            2 => 4.0,
            3 => 8.0,
            _ => 1.0,
        };
        return baseHz / div;
    }

    public void AdvanceMicroseconds(double deltaUs)
    {
        if ((_rotCtrl & (BitSftrst | BitClkgate)) != 0 || deltaUs <= 0.0) return;

        for (int i = 0; i < 4; i++)
        {
            ref var t = ref _timers[i];
            double hz = GetSourceHz(t.Ctrl);
            if (hz <= 0.0) continue;

            bool reload = (t.Ctrl & BitReload) != 0;
            if (!reload && t.RunningCount == 0 && t.FixedCount == 0) continue;

            t.FractionalTicks += deltaUs * (hz / 1_000_000.0);
            uint wholeTicks = (uint)t.FractionalTicks;
            if (wholeTicks == 0) continue;
            t.FractionalTicks -= wholeTicks;

            uint remaining = wholeTicks;
            while (remaining > 0)
            {
                if (t.RunningCount == 0)
                {
                    if (reload && t.FixedCount > 0)
                    {
                        t.RunningCount = t.FixedCount;
                    }
                    else
                    {
                        break;
                    }
                }

                if (remaining >= t.RunningCount)
                {
                    remaining -= t.RunningCount;
                    t.RunningCount = reload ? t.FixedCount : (ushort)0;
                    t.Ctrl |= BitIrq;
                    if ((t.Ctrl & BitIrqEn) != 0)
                    {
                        _icoll.SetIrq(StmpIrq.Timer0 + i, true);
                    }
                    if (!reload || t.FixedCount == 0) break;
                }
                else
                {
                    t.RunningCount = (ushort)(t.RunningCount - remaining);
                    remaining = 0;
                }
            }
        }
    }

    /// <summary>
    /// Computes microseconds until the next enabled timer interrupt fires (for WFI time-skipping).
    /// </summary>
    public double MicrosecondsUntilNextIrq(double maxUs)
    {
        if ((_rotCtrl & (BitSftrst | BitClkgate)) != 0) return maxUs;
        double best = maxUs;
        for (int i = 0; i < 4; i++)
        {
            ref var t = ref _timers[i];
            if ((t.Ctrl & BitIrqEn) == 0) continue;
            if ((t.Ctrl & BitIrq) != 0) return 0.0;
            double hz = GetSourceHz(t.Ctrl);
            if (hz <= 0.0) continue;
            uint count = t.RunningCount > 0 ? t.RunningCount : ((t.Ctrl & BitReload) != 0 ? t.FixedCount : 0u);
            if (count == 0) continue;
            double ticksLeft = Math.Max(0.0, count - t.FractionalTicks);
            double us = ticksLeft * (1_000_000.0 / hz);
            if (us < best) best = us;
        }
        return best;
    }

    private void SyncIrq(int idx)
    {
        ref var t = ref _timers[idx];
        bool asserted = (t.Ctrl & BitIrq) != 0 && (t.Ctrl & BitIrqEn) != 0;
        _icoll.SetIrq(StmpIrq.Timer0 + idx, asserted);
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _rotCtrl,
            0x10u => 0u, // ROTCOUNT
            0x20u => _timers[0].Ctrl,
            0x30u => ((uint)_timers[0].RunningCount << 16) | _timers[0].FixedCount,
            0x40u => _timers[1].Ctrl,
            0x50u => ((uint)_timers[1].RunningCount << 16) | _timers[1].FixedCount,
            0x60u => _timers[2].Ctrl,
            0x70u => ((uint)_timers[2].RunningCount << 16) | _timers[2].FixedCount,
            0x80u => _timers[3].Ctrl,
            0x90u => ((uint)_timers[3].RunningCount << 16) | _timers[3].FixedCount,
            0xA0u => 0x0100_0000u, // VERSION
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        if (baseOffset == 0x00u)
        {
            _rotCtrl = ApplySftrstClkgate(_rotCtrl, value, () =>
            {
                for (int i = 0; i < 4; i++)
                {
                    _timers[i] = default;
                    _icoll.SetIrq(StmpIrq.Timer0 + i, false);
                }
            });
            return;
        }

        if (baseOffset is 0x20u or 0x40u or 0x60u or 0x80u)
        {
            int idx = (int)((baseOffset - 0x20u) >> 5);
            ref var t = ref _timers[idx];
            bool wasUpdate = (t.Ctrl & BitUpdate) != 0;
            t.Ctrl = value;
            // Datasheet Ch.18 p.597/607: UPDATE is an RW mode bit; rising edge or active UPDATE reloads RunningCount
            if ((value & BitUpdate) != 0 && (!wasUpdate || t.RunningCount == 0))
            {
                t.RunningCount = t.FixedCount;
                t.FractionalTicks = 0.0;
            }
            SyncIrq(idx);
            return;
        }

        if (baseOffset is 0x30u or 0x50u or 0x70u or 0x90u)
        {
            int idx = (int)((baseOffset - 0x30u) >> 5);
            ref var t = ref _timers[idx];
            t.FixedCount = (ushort)(value & 0xFFFFu);
            if ((t.Ctrl & BitUpdate) != 0 || t.RunningCount == 0)
            {
                t.RunningCount = t.FixedCount;
                t.FractionalTicks = 0.0;
            }
        }
    }
}
