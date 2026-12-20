namespace EmuGII.Core.Devices;

[Flags]
public enum Hp39Annunciators : ushort
{
    None = 0,
    LeftShift = 1 << 0,
    RightShift = 1 << 1,
    AlphaUpper = 1 << 2,
    AlphaLower = 1 << 3,
    Busy = 1 << 4,
    Tx = 1 << 5,
    Rx = 1 << 6,
    BatteryBox = 1 << 7,
    BatteryBar1 = 1 << 8,
    BatteryBar2 = 1 << 9,
    BatteryBar3 = 1 << 10,
    BatteryBar4 = 1 << 11,
}

/// <summary>
/// Sitronix ST7586S 4-level/16-level Grayscale LCD Controller for HP 39gII (256 x 127 active pixels + top annunciators).
/// Matches command protocol &amp; 3-pixels-per-column addressing used by ExistOS stmp_lcdif.cpp and stock HP firmware.
/// </summary>
public sealed class St7586sDisplay
{
    public const int ScreenWidth = 256;
    public const int ScreenHeight = 127;
    public const int ScreenStartY = 8;

    private const int RamCols = 128; // 128 column groups * 3 pixels = 384 pixels wide
    private const int RamWidth = RamCols * 3;
    private const int RamHeight = 160;

    private readonly byte[] _ddram = new byte[RamWidth * RamHeight];
    private readonly object _frameLock = new();

    private byte _currentCmd;
    private int _paramIndex;
    private readonly byte[] _params = new byte[8];

    private int _colStart;
    private int _colEnd = 85;
    private int _rowStart;
    private int _rowEnd = 136;
    private int _curX; // pixel X within [colStart*3 .. colEnd*3+2]
    private int _curY;
    private bool _readDummyPending;

    public bool DisplayOn { get; private set; }
    public bool Inverted { get; private set; }
    public byte Contrast { get; private set; } = 62;
    public long FrameRevision { get; private set; }
    public Hp39Annunciators Annunciators { get; private set; }

    public St7586sDisplay()
    {
        Reset();
    }

    public void Reset()
    {
        lock (_frameLock)
        {
            Array.Fill(_ddram, (byte)0xFF);
            _currentCmd = 0;
            _paramIndex = 0;
            _colStart = 0;
            _colEnd = 85;
            _rowStart = 0;
            _rowEnd = 136;
            _curX = 0;
            _curY = 0;
            _readDummyPending = false;
            DisplayOn = false;
            Inverted = false;
            Contrast = 62;
            Annunciators = Hp39Annunciators.None;
            FrameRevision++;
        }
    }

    public void WriteCommand(byte cmd)
    {
        _currentCmd = cmd;
        _paramIndex = 0;

        switch (cmd)
        {
            case 0x01: // Soft reset
                Reset();
                break;
            case 0x20: // Display inversion off
                Inverted = false;
                FrameRevision++;
                break;
            case 0x21: // Display inversion on
                Inverted = true;
                FrameRevision++;
                break;
            case 0x28: // Display off
                DisplayOn = false;
                FrameRevision++;
                break;
            case 0x29: // Display on
                DisplayOn = true;
                FrameRevision++;
                break;
            case 0x2C: // Memory Write
                _curX = _colStart * 3;
                _curY = _rowStart;
                break;
            case 0x2E: // Memory Read
                _curX = _colStart * 3;
                _curY = _rowStart;
                _readDummyPending = true;
                break;
        }
    }

    public void WriteData(ReadOnlySpan<byte> data)
    {
        if (_currentCmd == 0x2C)
        {
            lock (_frameLock)
            {
                int minX = _colStart * 3;
                int maxX = Math.Min((_colEnd + 1) * 3 - 1, RamWidth - 1);
                int maxY = Math.Min(_rowEnd, RamHeight - 1);
                if (minX > maxX || _rowStart > maxY) return;

                // Special fast path when writing indicator strip (sx=0, ex=86, sy=0, ey=24 in stmp_lcdif.cpp:370)
                if (_colStart == 0 && _colEnd == 86 && _rowStart == 0 && _rowEnd == 24 && data.Length >= 86)
                {
                    DecodeAnnunciators(data);
                    FrameRevision++;
                    return;
                }

                for (int i = 0; i < data.Length; i++)
                {
                    if ((uint)_curY < RamHeight && (uint)_curX < RamWidth)
                    {
                        _ddram[_curY * RamWidth + _curX] = data[i];
                    }
                    _curX++;
                    if (_curX > maxX)
                    {
                        _curX = minX;
                        _curY++;
                        if (_curY > maxY) _curY = _rowStart;
                    }
                }
                FrameRevision++;
            }
            return;
        }

        for (int i = 0; i < data.Length; i++)
        {
            WriteParamByte(data[i]);
        }
    }

    private void WriteParamByte(byte val)
    {
        if (_paramIndex < _params.Length)
        {
            _params[_paramIndex] = val;
        }
        _paramIndex++;

        switch (_currentCmd)
        {
            case 0x25: // Contrast
                Contrast = (byte)(val & 0x7F);
                FrameRevision++;
                break;

            case 0x2A when _paramIndex == 4: // Column Address Set (BE16 start, BE16 end)
                _colStart = (_params[0] << 8) | _params[1];
                _colEnd = (_params[2] << 8) | _params[3];
                _curX = _colStart * 3;
                break;

            case 0x2B when _paramIndex == 4: // Row Address Set (BE16 start, BE16 end)
                _rowStart = (_params[0] << 8) | _params[1];
                _rowEnd = (_params[2] << 8) | _params[3];
                _curY = _rowStart;
                break;
        }
    }

    public byte ReadDataByte()
    {
        switch (_currentCmd)
        {
            case 0xDA: return 0x75;
            case 0xDB: return 0x86;
            case 0xDC: return 0x01;
            case 0x2E:
            {
                if (_readDummyPending)
                {
                    _readDummyPending = false;
                    return 0x00;
                }
                lock (_frameLock)
                {
                    byte val = 0xFF;
                    if ((uint)_curY < RamHeight && (uint)_curX < RamWidth)
                    {
                        val = _ddram[_curY * RamWidth + _curX];
                    }
                    int minX = _colStart * 3;
                    int maxX = Math.Min((_colEnd + 1) * 3 - 1, RamWidth - 1);
                    int maxY = Math.Min(_rowEnd, RamHeight - 1);
                    _curX++;
                    if (_curX > maxX)
                    {
                        _curX = minX;
                        _curY++;
                        if (_curY > maxY) _curY = _rowStart;
                    }
                    return val;
                }
            }
            default:
                return 0x00;
        }
    }

    private void DecodeAnnunciators(ReadOnlySpan<byte> line86)
    {
        // Exact mapping from ExistOS Bootloader/drivers/display/stmp_lcdif.cpp:395-406
        Hp39Annunciators a = Hp39Annunciators.None;
        if (line86[84] == 0x00) a |= Hp39Annunciators.BatteryBox;
        if (line86[76] == 0x00) a |= Hp39Annunciators.BatteryBar1;
        if (line86[77] == 0x00) a |= Hp39Annunciators.BatteryBar2;
        if (line86[75] == 0x00) a |= Hp39Annunciators.BatteryBar3;
        if (line86[78] == 0x00) a |= Hp39Annunciators.BatteryBar4;
        if (line86[37] == 0x00) a |= Hp39Annunciators.LeftShift;
        if (line86[64] == 0x00) a |= Hp39Annunciators.RightShift;
        if (line86[10] == 0x00) a |= Hp39Annunciators.AlphaUpper;
        if (line86[44] == 0x00) a |= Hp39Annunciators.AlphaLower;
        if (line86[82] == 0x00) a |= Hp39Annunciators.Busy;
        if (line86[28] == 0x00) a |= Hp39Annunciators.Tx;
        if (line86[50] == 0x00) a |= Hp39Annunciators.Rx;
        Annunciators = a;
    }

    /// <summary>
    /// Copies the active 256x127 grayscale framebuffer (0=darkest ink, 255=lightest background)
    /// into destination buffer (length >= 256 * 127).
    /// </summary>
    public void CopyFramebufferGrayscale(Span<byte> dest)
    {
        lock (_frameLock)
        {
            for (int y = 0; y < ScreenHeight; y++)
            {
                int srcRow = (y + ScreenStartY) * RamWidth;
                int dstRow = y * ScreenWidth;
                for (int x = 0; x < ScreenWidth; x++)
                {
                    byte raw = _ddram[srcRow + x];
                    // ExistOS sets DISPLAY_INVERSE=1 (0x21) and clears screen to 0xFF (white/lightest).
                    // In ST7586S inverse mode, 0xFF = light background, 0x00 = dark pixel.
                    dest[dstRow + x] = Inverted ? raw : (byte)(255 - raw);
                }
            }
        }
    }
}
