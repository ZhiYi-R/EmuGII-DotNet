using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// Callback interface implemented by APBH DMA-attached peripherals (LCDIF on CH0, GPMI on CH4, etc.).
/// </summary>
public interface IApbhDmaClient
{
    /// <summary>
    /// Executes one APBH DMA descriptor. Returns true if sense/status succeeded, false to take DMA_SENSE branch.
    /// </summary>
    bool ExecuteApbhDescriptor(int channel, uint dmaCmd, uint dmaBar, ReadOnlySpan<uint> pioWords, MemoryBus bus);
}

/// <summary>
/// STMP3770 AHB-to-APBH Bridge with 8-Channel Chained DMA (0x8000_4000, APBH slot 1).
/// Datasheet Chapter 11 (p.267-334).
/// Drives LCDIF (CH0) and GPMI NAND (CH4).
/// </summary>
public sealed class ApbhDmaController : StmpRegisterBlock
{
    public override string Name => "APBH";

    private const int NumChannels = 8;

    private struct ChannelState
    {
        public uint CurCmdAr;
        public uint NxtCmdAr;
        public uint Cmd;
        public uint Bar;
        public byte Semaphore;
        public bool LastSenseOk;
    }

    private readonly MemoryBus _bus;
    private readonly IcollController _icoll;
    private readonly IApbhDmaClient?[] _clients = new IApbhDmaClient?[NumChannels];
    private readonly ChannelState[] _ch = new ChannelState[NumChannels];

    private uint _ctrl0;
    private uint _ctrl1;
    private uint _devSel;

    public ApbhDmaController(MemoryBus bus, IcollController icoll)
    {
        _bus = bus;
        _icoll = icoll;
        Reset();
    }

    public void AttachClient(int channel, IApbhDmaClient client)
    {
        if ((uint)channel < NumChannels)
        {
            _clients[channel] = client;
        }
    }

    public override void Reset()
    {
        _ctrl0 = BitSftrst | BitClkgate;
        _ctrl1 = 0u;
        _devSel = 0u;
        for (int i = 0; i < NumChannels; i++)
        {
            _ch[i] = new ChannelState { LastSenseOk = true };
            SyncChannelIrq(i);
        }
    }

    private static int GetChannelIrq(int ch) => ch switch
    {
        0 => StmpIrq.LcdifDma,
        1 => StmpIrq.Ssp1Dma,
        4 => StmpIrq.GpmiDma,
        _ => -1,
    };

    private void SyncChannelIrq(int ch)
    {
        int irq = GetChannelIrq(ch);
        if (irq < 0) return;

        bool cmplt = (_ctrl1 & (1u << ch)) != 0;
        bool cmpltEn = (_ctrl1 & (1u << (8 + ch))) != 0;
        bool err = (_ctrl1 & (1u << (16 + ch))) != 0;
        _icoll.SetIrq(irq, (cmplt && cmpltEn) || err);
    }

    private void RunChannel(int ch)
    {
        if ((_ctrl0 & (BitSftrst | BitClkgate)) != 0) return;
        if ((_ctrl0 & (1u << (8 + ch))) != 0) return; // Channel clock gated

        ref var st = ref _ch[ch];
        Span<uint> pioWords = stackalloc uint[16];
        int guard = 0;

        while (st.Semaphore > 0 && guard++ < 64)
        {
            uint descAddr = st.NxtCmdAr;
            if (descAddr == 0u) break;

            st.CurCmdAr = descAddr;
            uint nextAddr = _bus.DmaRead32(descAddr);
            uint cmdWord = _bus.DmaRead32(descAddr + 4u);
            uint bar = _bus.DmaRead32(descAddr + 8u);

            uint dmaOp = cmdWord & 0x3u;           // 0=NO_XFER, 1=DMA_WRITE, 2=DMA_READ, 3=DMA_SENSE
            bool chain = (cmdWord & (1u << 2)) != 0;
            bool irqOnCmplt = (cmdWord & (1u << 3)) != 0;
            bool decSema = (cmdWord & (1u << 6)) != 0;
            int pioCount = (int)((cmdWord >> 12) & 0xFu);

            for (int i = 0; i < pioCount; i++)
            {
                pioWords[i] = _bus.DmaRead32(descAddr + 12u + (uint)(i * 4));
            }

            st.Cmd = cmdWord;
            st.Bar = bar;
            st.NxtCmdAr = nextAddr;

            if (dmaOp == 3u) // DMA_SENSE: branch to BAR if previous sense failed.
            {
                if (!st.LastSenseOk)
                {
                    st.NxtCmdAr = bar;
                    chain = true;
                }
            }
            else
            {
                var client = _clients[ch];
                if (client is not null)
                {
                    st.LastSenseOk = client.ExecuteApbhDescriptor(ch, cmdWord, bar, pioWords[..pioCount], _bus);
                }
                else
                {
                    st.LastSenseOk = true;
                }
            }

            if (decSema && st.Semaphore > 0)
            {
                st.Semaphore--;
            }

            if (irqOnCmplt)
            {
                _ctrl1 |= (1u << ch);
                SyncChannelIrq(ch);
            }

            if (!chain)
            {
                break;
            }
        }
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        if (baseOffset == 0x00u) return _ctrl0;
        if (baseOffset == 0x10u) return _ctrl1;
        if (baseOffset == 0x20u) return _devSel;

        if (baseOffset >= 0x40u && baseOffset < 0x40u + NumChannels * 0x70u)
        {
            uint rel = baseOffset - 0x40u;
            int ch = (int)(rel / 0x70u);
            uint reg = rel % 0x70u;
            ref var st = ref _ch[ch];
            return reg switch
            {
                0x00u => st.CurCmdAr,
                0x10u => st.NxtCmdAr,
                0x20u => st.Cmd,
                0x30u => st.Bar,
                0x40u => (uint)st.Semaphore << 16, // PHORE @ bits [23:16]
                0x50u => 0u, // DEBUG1
                0x60u => 0u, // DEBUG2: AHB_BYTES=0, APB_BYTES=0 (idle)
                _ => 0u,
            };
        }
        return 0u;
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        if (baseOffset == 0x00u)
        {
            _ctrl0 = ApplySftrstClkgate(_ctrl0, value, () =>
            {
                _ctrl1 = 0u;
                for (int i = 0; i < NumChannels; i++)
                {
                    _ch[i] = new ChannelState { LastSenseOk = true };
                    SyncChannelIrq(i);
                }
            });

            // Auto-clear RESET_CHANNEL bits [23:16] immediately after resetting those channels
            uint resetMask = (_ctrl0 >> 16) & 0xFFu;
            if (resetMask != 0)
            {
                for (int i = 0; i < NumChannels; i++)
                {
                    if ((resetMask & (1u << i)) != 0)
                    {
                        _ch[i] = new ChannelState { LastSenseOk = true };
                    }
                }
                _ctrl0 &= ~0x00FF_0000u;
            }
            return;
        }

        if (baseOffset == 0x10u)
        {
            _ctrl1 = value;
            for (int i = 0; i < NumChannels; i++) SyncChannelIrq(i);
            return;
        }

        if (baseOffset == 0x20u)
        {
            _devSel = value;
            return;
        }

        if (baseOffset >= 0x40u && baseOffset < 0x40u + NumChannels * 0x70u)
        {
            uint rel = baseOffset - 0x40u;
            int ch = (int)(rel / 0x70u);
            uint reg = rel % 0x70u;
            ref var st = ref _ch[ch];

            switch (reg)
            {
                case 0x10u: st.NxtCmdAr = value; break;
                case 0x40u: // SEMA: INCREMENT_SEMA in bits [7:0]
                {
                    byte inc = (byte)(value & 0xFFu);
                    if (inc > 0)
                    {
                        st.Semaphore = (byte)Math.Min(255, st.Semaphore + inc);
                        RunChannel(ch);
                    }
                    break;
                }
            }
        }
    }
}
