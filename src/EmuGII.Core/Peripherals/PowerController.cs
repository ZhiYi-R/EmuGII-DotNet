using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Power Supply Controller (POWER) at APBX slot 2 (0x8004_4000).
/// Datasheet Chapter 29 (p.843-882): DC-DC rail targets, live battery brownout comparator
/// (single-alkaline/NiMH: 790 + 20 * BRWNOUT_LVL mV), USB 5V handoff IRQs, PSWITCH, and fault injection.
/// </summary>
public sealed class PowerController : StmpRegisterBlock
{
    public override string Name => "POWER";

    private readonly IcollController _icoll;

    private uint _ctrl;
    private uint _fiveVCtrl;
    private uint _minPwr;
    private uint _charge;
    private uint _vdddCtrl;
    private uint _vddaCtrl;
    private uint _vddioCtrl;
    private uint _dcFuncV;
    private uint _misc;
    private uint _dcLimits;
    private uint _loopCtrl;
    private uint _speed;
    private uint _battMonitor;
    private uint _reset;
    private uint _debug;
    private uint _special;

    private uint _batteryMv = 1450u;
    private bool _usb5vConnected = true;
    private bool _pswitchPressed;
    private bool _vdddBo;
    private bool _vddaBo;
    private bool _vddioBo;
    private bool _battBo;
    private bool _battBoInjected;

    public event Action? PowerOffRequested;

    public uint BatteryVoltageMv
    {
        get => _batteryMv;
        set
        {
            _batteryMv = Math.Clamp(value, 0u, 2000u);
            UpdateBattMonitorField();
            EvaluateBatteryBrownout();
        }
    }

    public bool Usb5vConnected
    {
        get => _usb5vConnected;
        set
        {
            if (_usb5vConnected == value) return;
            _usb5vConnected = value;
            _ctrl |= (1u << 1) | (1u << 4); // VDD5V_GT_VDDIO_IRQ | VBUSVALID_IRQ
            EvaluateBatteryBrownout();
            SyncIrqs();
        }
    }

    public uint VdddTargetMv => 800u + (_vdddCtrl & 0x1Fu) * 25u;
    public uint BattBrownoutThresholdMv => 790u + (_battMonitor & 0xFu) * 20u; // Datasheet p.879
    public bool ChargerEnabled => (_charge & (1u << 16)) == 0 && _usb5vConnected;

    public PowerController(IcollController icoll)
    {
        _icoll = icoll;
        Reset();
    }

    public override void Reset()
    {
        _ctrl = 0u;
        _fiveVCtrl = 0u;
        _minPwr = 0u;
        _charge = 1u << 16; // PWD_BATTCHRG=1
        _vdddCtrl = 0x0000_0717u; // BO_OFFSET=7, TRG=23 (1375 mV)
        _vddaCtrl = 0x0000_070Cu; // BO_OFFSET=7, TRG=12 (1800 mV)
        _vddioCtrl = 0x0000_0714u; // BO_OFFSET=7, TRG=20 (3300 mV)
        _dcFuncV = 0u;
        _misc = 0u;
        _dcLimits = 0u;
        _loopCtrl = 0u;
        _speed = 0x0028_0000u;
        _battMonitor = 1u << 5; // PWDN_BATTBRNOUT=1 on reset (Datasheet Table 1129)
        _reset = 0u;
        _debug = 0u;
        _special = 0u;
        _vdddBo = _vddaBo = _vddioBo = _battBo = _battBoInjected = false;
        UpdateBattMonitorField();
        SyncIrqs();
    }

    public void SetPswitch(bool pressed)
    {
        bool rising = pressed && !_pswitchPressed;
        _pswitchPressed = pressed;
        if (rising)
        {
            _ctrl |= (1u << 20); // PSWITCH_IRQ
            SyncIrqs();
        }
    }

    public void InjectBrownout(int irq)
    {
        switch (irq)
        {
            case StmpIrq.VdddBrownout:
                _vdddBo = true;
                _ctrl |= (1u << 7);
                break;
            case StmpIrq.Vdd18Brownout:
                _vddaBo = true;
                _ctrl |= (1u << 9);
                break;
            case StmpIrq.VddioBrownout:
                _vddioBo = true;
                _ctrl |= (1u << 11);
                break;
            case StmpIrq.BattBrownout:
                _battBoInjected = true;
                _battBo = true;
                _ctrl |= (1u << 13);
                break;
        }
        SyncIrqs();
    }

    private void UpdateBattMonitorField()
    {
        uint adc = Math.Min(_batteryMv / 8u, 0x3FFu);
        _battMonitor = (_battMonitor & ~0x03FF_0000u) | (adc << 16);
    }

    private void EvaluateBatteryBrownout()
    {
        bool boDisabled = (_battMonitor & (1u << 4)) != 0; // BRWNOUT_PWD
        bool belowThreshold = !boDisabled && _batteryMv < BattBrownoutThresholdMv;
        bool wasBo = _battBo;
        _battBo = _battBoInjected || belowThreshold;

        if (belowThreshold && !wasBo)
        {
            _ctrl |= (1u << 13); // BATT_BO_IRQ
            SyncIrqs();
            if (!_usb5vConnected && (_battMonitor & (1u << 5)) != 0) // PWDN_BATTBRNOUT
            {
                PowerOffRequested?.Invoke();
            }
        }
    }

    private uint BuildStatus()
    {
        uint sts = 0u;
        sts |= 1u << 9; // LINREG_OK
        sts |= 1u << 8; // DC_OK
        if (_usb5vConnected)
        {
            sts |= (1u << 4) | (1u << 3) | (1u << 2) | (1u << 1); // VDD5V_GT_VDDIO | AVALID | BVALID | VBUSVALID
            sts |= (1u << 17) | (1u << 16) | (1u << 15);
        }
        else
        {
            sts |= (1u << 0) | (1u << 14); // SESSEND
        }
        if (ChargerEnabled) sts |= (1u << 10); // CHRGSTS
        if (_vdddBo) sts |= (1u << 5);
        if (_vddaBo) sts |= (1u << 6);
        if (_vddioBo) sts |= (1u << 7);
        if (_battBo) sts |= (1u << 12);
        if (_pswitchPressed) sts |= (1u << 18); // PSWITCH[0]
        return sts;
    }

    private void SyncIrqs()
    {
        bool vdd5v = ((_ctrl & (1u << 1)) != 0 && (_ctrl & (1u << 0)) != 0)
                  || ((_ctrl & (1u << 4)) != 0 && (_ctrl & (1u << 3)) != 0);
        _icoll.SetIrq(StmpIrq.Vdd5v, vdd5v);
        _icoll.SetIrq(StmpIrq.VdddBrownout, (_ctrl & (1u << 7)) != 0 && (_ctrl & (1u << 6)) != 0);
        _icoll.SetIrq(StmpIrq.Vdd18Brownout, (_ctrl & (1u << 9)) != 0 && (_ctrl & (1u << 8)) != 0);
        _icoll.SetIrq(StmpIrq.VddioBrownout, (_ctrl & (1u << 11)) != 0 && (_ctrl & (1u << 10)) != 0);
        _icoll.SetIrq(StmpIrq.BattBrownout, (_ctrl & (1u << 13)) != 0 && (_ctrl & (1u << 12)) != 0);
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _ctrl,
            0x10u => _fiveVCtrl,
            0x20u => _minPwr,
            0x30u => _charge,
            0x40u => _vdddCtrl,
            0x50u => _vddaCtrl,
            0x60u => _vddioCtrl,
            0x70u => _dcFuncV,
            0x80u => _misc,
            0x90u => _dcLimits,
            0xA0u => _loopCtrl,
            0xB0u => BuildStatus(),
            0xC0u => _speed,
            0xD0u => _battMonitor,
            0xE0u => _reset,
            0xF0u => _debug,
            0x100u => _special,
            0x110u => 0x0100_0000u, // HW_POWER_VERSION (Datasheet p.881)
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
                _ctrl = value;
                // Clearing an injected brownout IRQ also clears the transient comparator pulse
                if ((_ctrl & (1u << 7)) == 0) _vdddBo = false;
                if ((_ctrl & (1u << 9)) == 0) _vddaBo = false;
                if ((_ctrl & (1u << 11)) == 0) _vddioBo = false;
                if ((_ctrl & (1u << 13)) == 0)
                {
                    _battBoInjected = false;
                    EvaluateBatteryBrownout();
                }
                SyncIrqs();
                break;
            case 0x10u: _fiveVCtrl = value; break;
            case 0x20u: _minPwr = value; break;
            case 0x30u: _charge = value; break;
            case 0x40u: _vdddCtrl = value; break;
            case 0x50u: _vddaCtrl = value; break;
            case 0x60u: _vddioCtrl = value; break;
            case 0x70u: _dcFuncV = value; break;
            case 0x80u: _misc = value; break;
            case 0x90u: _dcLimits = value; break;
            case 0xA0u: _loopCtrl = value; break;
            case 0xC0u: _speed = (value & 0x3u) | 0x0028_0000u; break;
            case 0xD0u:
                _battMonitor = (_battMonitor & 0x03FF_0000u) | (value & ~0x03FF_0000u);
                EvaluateBatteryBrownout();
                break;
            case 0xE0u:
                _reset = value;
                if (((value >> 16) == 0x3E77u) && ((value & 1u) != 0) && ((value & 2u) == 0))
                {
                    PowerOffRequested?.Invoke();
                }
                break;
            case 0xF0u: _debug = value; break;
            case 0x100u: _special = value; break;
        }
    }
}
