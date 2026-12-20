using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Real-Time Clock, Alarm, Watchdog &amp; Persistent Bits (RTC) at APBX slot 0x0E (0x8005_C000).
/// Datasheet Chapter 19 (p.617-634).
/// </summary>
public sealed class RtcController : StmpRegisterBlock
{
    public override string Name => "RTC";

    private const uint BitAlarmIrqEn = 1u << 0;
    private const uint BitOneMsecIrqEn = 1u << 1;
    private const uint BitAlarmIrq = 1u << 2;
    private const uint BitOneMsecIrq = 1u << 3;
    private const uint BitWatchdogEn = 1u << 4;
    private const uint BitForceUpdate = 1u << 5;

    // RTC_PRESENT | ALARM_PRESENT | WATCHDOG_PRESENT | XTAL32768_PRESENT
    private const uint StatPresentMask = (1u << 31) | (1u << 30) | (1u << 29) | (1u << 27);

    private readonly IcollController _icoll;
    private readonly Func<ulong> _getMicroseconds;
    private uint _ctrl;
    private uint _secondsBase;
    private ulong _secondsBaseUs;
    private uint _msOffset;
    private uint _alarm;
    private uint _watchdog;
    private uint _debug;
    private readonly uint[] _persistent = new uint[6];

    private double _msAccumUs;
    private uint _lastCheckedSec;

    public event Action? WatchdogResetRequested;

    public RtcController(IcollController icoll, Func<ulong> getMicroseconds)
    {
        _icoll = icoll;
        _getMicroseconds = getMicroseconds;
        _secondsBase = (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        _secondsBaseUs = 0;
        _lastCheckedSec = _secondsBase;
        Reset();
    }

    public override void Reset()
    {
        // Preserve battery-backed RTC_SECONDS & PERSISTENT0..5 across soft resets (Datasheet p.617).
        _ctrl = 0u;
        _alarm = 0u;
        _watchdog = 0u;
        _debug &= ~1u; // Clear WATCHDOG_RESET status after reset
        _msAccumUs = 0.0;
        _lastCheckedSec = CurrentSeconds;
        SyncIrqs();
    }

    public uint CurrentSeconds => _secondsBase + (uint)((_getMicroseconds() - _secondsBaseUs) / 1_000_000ul);
    public uint CurrentMilliseconds => (uint)(_getMicroseconds() / 1000ul) + _msOffset;

    public void AdvanceMicroseconds(double deltaUs)
    {
        if (deltaUs <= 0.0 || (_ctrl & (BitSftrst | BitClkgate)) != 0) return;

        _msAccumUs += deltaUs;
        if (_msAccumUs >= 1000.0)
        {
            uint elapsedMs = (uint)(_msAccumUs / 1000.0);
            _msAccumUs -= elapsedMs * 1000.0;

            if ((_ctrl & BitOneMsecIrqEn) != 0)
            {
                _ctrl |= BitOneMsecIrq;
            }

            if ((_ctrl & BitWatchdogEn) != 0 && _watchdog > 0u)
            {
                if (elapsedMs >= _watchdog)
                {
                    _watchdog = 0u;
                    _debug |= 1u; // WATCHDOG_RESET
                    if ((_debug & 2u) == 0) // WATCHDOG_RESET_MASK == 0
                    {
                        WatchdogResetRequested?.Invoke();
                        return;
                    }
                }
                else
                {
                    _watchdog -= elapsedMs;
                }
            }
        }

        uint sec = CurrentSeconds;
        if (sec != _lastCheckedSec)
        {
            _lastCheckedSec = sec;
            if (_alarm != 0u && sec == _alarm)
            {
                _ctrl |= BitAlarmIrq;
            }
        }

        SyncIrqs();
    }

    private void SyncIrqs()
    {
        _icoll.SetIrq(StmpIrq.RtcAlarm, (_ctrl & BitAlarmIrq) != 0 && (_ctrl & BitAlarmIrqEn) != 0);
        _icoll.SetIrq(StmpIrq.Rtc1Ms, (_ctrl & BitOneMsecIrq) != 0 && (_ctrl & BitOneMsecIrqEn) != 0);
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _ctrl,
            0x10u => StatPresentMask, // NEW_REGS=0, STALE_REGS=0
            0x20u => CurrentMilliseconds,
            0x30u => CurrentSeconds,
            0x40u => _alarm,
            0x50u => _watchdog,
            >= 0x60u and <= 0xB0u => _persistent[(baseOffset - 0x60u) >> 4],
            0xC0u => _debug,
            0xD0u => 0x0100_0000u,
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
                _ctrl = ApplySftrstClkgate(_ctrl, value, () =>
                {
                    _alarm = 0u;
                    _watchdog = 0u;
                });
                _ctrl &= ~BitForceUpdate; // Bit 5 FORCE_UPDATE self-clears; Bit 4 WATCHDOGEN is preserved
                SyncIrqs();
                break;
            case 0x20u:
                _msOffset = value - (uint)(_getMicroseconds() / 1000ul);
                break;
            case 0x30u:
                _secondsBase = value;
                _secondsBaseUs = _getMicroseconds();
                _lastCheckedSec = value;
                break;
            case 0x40u:
                _alarm = value;
                break;
            case 0x50u:
                _watchdog = value;
                break;
            case >= 0x60u and <= 0xB0u:
                _persistent[(baseOffset - 0x60u) >> 4] = value;
                break;
            case 0xC0u:
                _debug = (_debug & 1u) | (value & 2u); // Bit 0 RO, Bit 1 RW WATCHDOG_RESET_MASK
                break;
        }
    }
}
