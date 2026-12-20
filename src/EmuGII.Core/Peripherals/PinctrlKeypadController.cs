using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// Physical HP 39gII key codes matching ExistOS keyboard_up.h ((row &lt;&lt; 3) | col).
/// </summary>
public enum Hp39Key : byte
{
    F1 = (0 << 3) + 0,
    F3 = (0 << 3) + 1,
    F4 = (0 << 3) + 2,
    F5 = (0 << 3) + 3,
    Up = (0 << 3) + 4,

    Symb = (1 << 3) + 0,
    F2 = (1 << 3) + 1,
    Num = (1 << 3) + 2,
    F6 = (1 << 3) + 3,
    Right = (1 << 3) + 4,

    Home = (2 << 3) + 0,
    Plot = (2 << 3) + 1,
    Views = (2 << 3) + 2,
    XtThetaN = (2 << 3) + 3,
    Left = (2 << 3) + 4,

    Vars = (3 << 3) + 0,
    Apps = (3 << 3) + 1,
    Abc = (3 << 3) + 2,
    Backspace = (3 << 3) + 3,
    Down = (3 << 3) + 4,

    Sin = (4 << 3) + 0,
    Math = (4 << 3) + 1,
    Tan = (4 << 3) + 2,
    Ln = (4 << 3) + 3,
    Log = (4 << 3) + 4,

    X2 = (5 << 3) + 0,
    Cos = (5 << 3) + 1,
    LeftParen = (5 << 3) + 2,
    RightParen = (5 << 3) + 3,
    Divide = (5 << 3) + 4,

    Comma = (6 << 3) + 0,
    Xy = (6 << 3) + 1,
    Num8 = (6 << 3) + 2,
    Num9 = (6 << 3) + 3,
    Multiply = (6 << 3) + 4,

    Alpha = (7 << 3) + 0,
    Num7 = (7 << 3) + 1,
    Num5 = (7 << 3) + 2,
    Num6 = (7 << 3) + 3,
    Subtract = (7 << 3) + 4,

    Shift = (8 << 3) + 0,
    Num4 = (8 << 3) + 1,
    Num2 = (8 << 3) + 2,
    Num3 = (8 << 3) + 3,
    Add = (8 << 3) + 4,

    Num0 = (9 << 3) + 0,
    Num1 = (9 << 3) + 1,
    Dot = (9 << 3) + 2,
    Negative = (9 << 3) + 3,
    Enter = (9 << 3) + 4,

    On = (10 << 3) + 0,
}

/// <summary>
/// STMP3770 Pin Control & GPIO (PINCTRL) at APBH slot 6 (0x8001_8000), wired to the
/// HP 39gII 5x10 + ON open-drain keypad matrix and BootROM boot-mode strap pins.
/// </summary>
public sealed class PinctrlKeypadController : StmpRegisterBlock
{
    public override string Name => "PINCTRL";

    // Row pin wiring per ExistOS Bootloader/drivers/input/stmp_gpio.cpp
    private static readonly (int Bank, int Pin)[] RowPins =
    [
        (2, 6),  // Row 0
        (2, 5),  // Row 1
        (2, 4),  // Row 2
        (2, 2),  // Row 3
        (2, 3),  // Row 4
        (1, 24), // Row 5
        (2, 8),  // Row 6
        (2, 7),  // Row 7
        (0, 20), // Row 8
        (2, 14), // Row 9
    ];

    // Column pin wiring (Bank 1) per stmp_gpio.cpp:155-164
    private static readonly int[] ColBank1Pins = [23, 25, 27, 26, 22];

    private const uint ColBank1Mask = (1u << 22) | (1u << 23) | (1u << 25) | (1u << 26) | (1u << 27);

    private readonly IcollController? _icoll;
    private uint _ctrl;
    private readonly uint[] _muxsel = new uint[8];
    private readonly uint[] _drive = new uint[15];
    private readonly uint[] _pull = new uint[4];
    private readonly uint[] _dout = new uint[3];
    private readonly uint[] _doe = new uint[3];
    private readonly uint[] _pin2Irq = new uint[3];
    private readonly uint[] _irqEn = new uint[3];
    private readonly uint[] _irqLevel = new uint[3];
    private readonly uint[] _irqPol = new uint[3];
    private readonly uint[] _irqStat = new uint[3];
    private readonly uint[] _lastDin = new uint[3];

    // Thread-safe key state bitmap: rows 0..9 (bits 0..4 for cols 0..4), plus ON key
    private readonly int[] _rowKeyMask = new int[10];
    private volatile int _onKeyPressed;

    public event Action<bool>? OnKeyChanged;

    /// <summary>
    /// STMP3770 Boot Mode vector on LCD_DATA[5:0] when BootModeFromPins is true.
    /// Default 0x04 = GPMI NAND 8-bit ECC4 3.3V (Datasheet Table 1140, p.890).
    /// Set to 0x00 for USB recovery mode.
    /// </summary>
    public byte BootModePins { get; set; } = 0x04;
    public bool BootModeFromPins { get; set; } = true;

    public PinctrlKeypadController(IcollController? icoll = null)
    {
        _icoll = icoll;
        Reset();
    }

    public override void Reset()
    {
        _ctrl = BitSftrst | BitClkgate;
        Array.Clear(_muxsel);
        Array.Clear(_drive);
        Array.Clear(_pull);
        Array.Clear(_dout);
        Array.Clear(_doe);
        Array.Clear(_pin2Irq);
        Array.Clear(_irqEn);
        Array.Clear(_irqLevel);
        Array.Clear(_irqPol);
        Array.Clear(_irqStat);
        Array.Clear(_lastDin);
        SyncGpioIrqs();
    }

    public void SetKey(Hp39Key key, bool pressed)
    {
        if (key == Hp39Key.On)
        {
            int next = pressed ? 1 : 0;
            if (Interlocked.Exchange(ref _onKeyPressed, next) != next)
            {
                OnKeyChanged?.Invoke(pressed);
                EvaluateBankIrq(0);
            }
            return;
        }
        int row = ((int)key) >> 3;
        int col = ((int)key) & 7;
        if ((uint)row >= 10u || (uint)col >= 5u) return;

        int bit = 1 << col;
        if (pressed)
            Interlocked.Or(ref _rowKeyMask[row], bit);
        else
            Interlocked.And(ref _rowKeyMask[row], ~bit);

        EvaluateBankIrq(1);
    }

    private void EvaluateBankIrq(int bank)
    {
        uint cur = ComputeDin(bank);
        uint prev = _lastDin[bank];
        _lastDin[bank] = cur;

        uint enabled = _pin2Irq[bank] & _irqEn[bank];
        if (enabled == 0) return;

        uint rising = cur & ~prev;
        uint falling = ~cur & prev;
        uint levelMatch = (cur & _irqPol[bank]) | (~cur & ~_irqPol[bank]);
        uint edgeMatch = (rising & _irqPol[bank]) | (falling & ~_irqPol[bank]);
        uint triggered = enabled & ((_irqLevel[bank] & levelMatch) | (~_irqLevel[bank] & edgeMatch));
        if (triggered != 0)
        {
            _irqStat[bank] |= triggered;
            SyncGpioIrqs();
        }
    }

    private void SyncGpioIrqs()
    {
        if (_icoll is null) return;
        _icoll.SetIrq(StmpIrq.Gpio0, (_irqStat[0] & _pin2Irq[0] & _irqEn[0]) != 0);
        _icoll.SetIrq(StmpIrq.Gpio1, (_irqStat[1] & _pin2Irq[1] & _irqEn[1]) != 0);
        _icoll.SetIrq(StmpIrq.Gpio2, (_irqStat[2] & _pin2Irq[2] & _irqEn[2]) != 0);
    }

    public bool IsKeyDown(Hp39Key key)
    {
        if (key == Hp39Key.On) return _onKeyPressed != 0;
        int row = ((int)key) >> 3;
        int col = ((int)key) & 7;
        if ((uint)row >= 10u || (uint)col >= 5u) return false;
        return (Volatile.Read(ref _rowKeyMask[row]) & (1 << col)) != 0;
    }

    public void ReleaseAllKeys()
    {
        for (int r = 0; r < 10; r++) Volatile.Write(ref _rowKeyMask[r], 0);
        _onKeyPressed = 0;
    }

    private uint ComputeDin(int bank)
    {
        // Driven outputs reflect DOUT where DOE=1.
        uint din = _dout[bank] & _doe[bank];

        if (bank == 0)
        {
            // Bank 0 Pin 14 = ON/C button (active HIGH in ExistOS stmp_gpio.cpp:228)
            if (_onKeyPressed != 0)
            {
                din |= (1u << 14);
            }
            return din;
        }

        if (bank == 1)
        {
            // Columns default HIGH (pulled up / precharged) unless pulled LOW by a pressed key
            // whose row line is currently driven LOW (DOE=1 and DOUT=0).
            uint colBits = ColBank1Mask;
            for (int r = 0; r < 10; r++)
            {
                int pressedCols = Volatile.Read(ref _rowKeyMask[r]);
                if (pressedCols == 0) continue;

                var (rb, rp) = RowPins[r];
                uint rMask = 1u << rp;
                bool rowDrivenLow = (_doe[rb] & rMask) != 0 && (_dout[rb] & rMask) == 0;
                if (!rowDrivenLow) continue;

                for (int c = 0; c < 5; c++)
                {
                    if ((pressedCols & (1 << c)) != 0)
                    {
                        colBits &= ~(1u << ColBank1Pins[c]);
                    }
                }
            }

            // Apply computed column inputs on pins configured as inputs (DOE=0)
            uint colInputMask = ColBank1Mask & ~_doe[1];
            din = (din & ~colInputMask) | (colBits & colInputMask);

            // STMP3770 BootROM boot-mode strap pins: LCD_RS = Bank1 Pin16, LCD_DATA[5:0] = Bank1 Pin0..5
            if (BootModeFromPins)
            {
                uint strapMask = (1u << 16) | 0x3Fu;
                uint inputStraps = strapMask & ~_doe[1];
                uint strapVal = (1u << 16) | ((uint)(BootModePins & 0x3F));
                din = (din & ~inputStraps) | (strapVal & inputStraps);
            }
            return din;
        }

        return din;
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x000u => _ctrl,
            >= 0x100u and <= 0x170u => _muxsel[(baseOffset - 0x100u) >> 4],
            >= 0x200u and <= 0x2E0u => _drive[(baseOffset - 0x200u) >> 4],
            >= 0x300u and <= 0x330u => _pull[(baseOffset - 0x300u) >> 4],
            >= 0x400u and <= 0x420u => _dout[(baseOffset - 0x400u) >> 4],
            >= 0x500u and <= 0x520u => ComputeDin((int)((baseOffset - 0x500u) >> 4)),
            >= 0x600u and <= 0x620u => _doe[(baseOffset - 0x600u) >> 4],
            >= 0x700u and <= 0x720u => _pin2Irq[(baseOffset - 0x700u) >> 4],
            >= 0x800u and <= 0x820u => _irqEn[(baseOffset - 0x800u) >> 4],
            >= 0x900u and <= 0x920u => _irqLevel[(baseOffset - 0x900u) >> 4],
            >= 0xA00u and <= 0xA20u => _irqPol[(baseOffset - 0xA00u) >> 4],
            >= 0xB00u and <= 0xB20u => _irqStat[(baseOffset - 0xB00u) >> 4],
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x000u: _ctrl = ApplySftrstClkgate(_ctrl, value, () => { }); break;
            case >= 0x100u and <= 0x170u: _muxsel[(baseOffset - 0x100u) >> 4] = value; break;
            case >= 0x200u and <= 0x2E0u: _drive[(baseOffset - 0x200u) >> 4] = value; break;
            case >= 0x300u and <= 0x330u: _pull[(baseOffset - 0x300u) >> 4] = value; break;
            case >= 0x400u and <= 0x420u: _dout[(baseOffset - 0x400u) >> 4] = value; break;
            case >= 0x600u and <= 0x620u: _doe[(baseOffset - 0x600u) >> 4] = value; break;
            case >= 0x700u and <= 0x720u:
                _pin2Irq[(baseOffset - 0x700u) >> 4] = value;
                SyncGpioIrqs();
                break;
            case >= 0x800u and <= 0x820u:
                _irqEn[(baseOffset - 0x800u) >> 4] = value;
                SyncGpioIrqs();
                break;
            case >= 0x900u and <= 0x920u: _irqLevel[(baseOffset - 0x900u) >> 4] = value; break;
            case >= 0xA00u and <= 0xA20u: _irqPol[(baseOffset - 0xA00u) >> 4] = value; break;
            case >= 0xB00u and <= 0xB20u:
                _irqStat[(baseOffset - 0xB00u) >> 4] = value;
                SyncGpioIrqs();
                break;
        }
    }
}
