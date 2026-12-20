using EmuGII.Core.Devices;
using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 LCD Interface (LCDIF) at APBH slot 0x0C (0x8003_0000).
/// Datasheet Chapter 17 (p.561-594). Attached to APBH DMA Channel 0 and St7586sDisplay.
/// </summary>
public sealed class LcdifController : StmpRegisterBlock, IApbhDmaClient
{
    public override string Name => "LCDIF";

    private readonly St7586sDisplay _display;
    private readonly IcollController _icoll;

    private uint _ctrl;
    private uint _ctrl1;
    private uint _timing;

    public LcdifController(St7586sDisplay display, IcollController icoll)
    {
        _display = display;
        _icoll = icoll;
        Reset();
    }

    public override void Reset()
    {
        _ctrl = BitSftrst | BitClkgate;
        _ctrl1 = 0u;
        _timing = 0u;
        _icoll.SetIrq(StmpIrq.LcdifError, false);
    }

    public bool ExecuteApbhDescriptor(int channel, uint dmaCmd, uint dmaBar, ReadOnlySpan<uint> pioWords, MemoryBus bus)
    {
        if (pioWords.Length >= 1)
        {
            _ctrl = pioWords[0];
        }

        uint dmaOp = dmaCmd & 0x3u; // 1=DMA_WRITE (LCD->RAM), 2=DMA_READ (RAM->LCD)
        int xferBytes = (int)(dmaCmd >> 16);
        if (xferBytes <= 0)
        {
            _ctrl &= ~(1u << 16); // Clear RUN
            return true;
        }

        bool isData = (_ctrl & (1u << 18)) != 0;   // DATA_SELECT: 0=CMD, 1=DATA
        bool isRead = (_ctrl & (1u << 29)) != 0;   // READ_WRITEB: 0=WRITE, 1=READ
        bool firstReadDummy = (_ctrl1 & (1u << 4)) != 0;

        if (!isRead && dmaOp == 2u)
        {
            if (xferBytes <= 512)
            {
                Span<byte> buf = stackalloc byte[xferBytes];
                bus.DmaReadBytes(dmaBar, buf);
                if (isData) _display.WriteData(buf);
                else for (int i = 0; i < buf.Length; i++) _display.WriteCommand(buf[i]);
            }
            else
            {
                byte[] buf = new byte[xferBytes];
                bus.DmaReadBytes(dmaBar, buf);
                if (isData) _display.WriteData(buf);
                else for (int i = 0; i < buf.Length; i++) _display.WriteCommand(buf[i]);
            }
        }
        else if (isRead && dmaOp == 1u)
        {
            if (firstReadDummy)
            {
                _ = _display.ReadDataByte(); // Hardware discards dummy byte when FIRST_READ_DUMMY=1
            }
            if (xferBytes <= 512)
            {
                Span<byte> buf = stackalloc byte[xferBytes];
                for (int i = 0; i < xferBytes; i++) buf[i] = _display.ReadDataByte();
                bus.DmaWriteBytes(dmaBar, buf);
            }
            else
            {
                byte[] buf = new byte[xferBytes];
                for (int i = 0; i < xferBytes; i++) buf[i] = _display.ReadDataByte();
                bus.DmaWriteBytes(dmaBar, buf);
            }
        }

        _ctrl &= ~(1u << 16); // Transfer complete -> RUN=0
        return true;
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _ctrl & ~(1u << 16), // RUN=0 when idle
            0x10u => _ctrl1,
            0x60u => _timing,
            0xB0u => _display.ReadDataByte(),
            // STAT: PRESENT=1(bit31), RXFIFO_EMPTY=1(bit28), TXFIFO_EMPTY=1(bit26), BUSY=0
            0xC0u => (1u << 31) | (1u << 28) | (1u << 26),
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
                _ctrl = ApplySftrstClkgate(_ctrl, value, () => { _ctrl1 = 0u; });
                break;
            case 0x10u:
                bool prevReset = (_ctrl1 & 1u) != 0;
                _ctrl1 = value;
                if (prevReset && (_ctrl1 & 1u) == 0)
                {
                    _display.Reset();
                }
                break;
            case 0x60u:
                _timing = value;
                break;
            case 0xB0u: // Direct PIO write to LCDIF_DATA
            {
                bool isData = (_ctrl & (1u << 18)) != 0;
                byte b = (byte)(value & 0xFFu);
                if (isData) _display.WriteData([b]);
                else _display.WriteCommand(b);
                break;
            }
        }
    }
}
