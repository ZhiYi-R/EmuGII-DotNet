using EmuGII.Core.Devices;
using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 ECC8 Accelerator (APBH slot 2, 0x8000_8000).
/// Works tightly with GpmiController to report decoded page status (0=clean, 0xF=all-ones erased page)
/// and assert HW_IRQ_ECC8_IRQ.
/// </summary>
public sealed class Ecc8Controller : StmpRegisterBlock
{
    public override string Name => "ECC8";

    private readonly IcollController _icoll;
    private uint _ctrl;
    private uint _status0;
    private uint _status1;

    public Ecc8Controller(IcollController icoll)
    {
        _icoll = icoll;
        Reset();
    }

    public override void Reset()
    {
        _ctrl = BitSftrst | BitClkgate;
        // RS8 & RS4 encoders/decoders present
        _status0 = 0x0000_F000u;
        _status1 = 0u;
        _icoll.SetIrq(StmpIrq.Ecc8, false);
    }

    public void CompleteDecode(uint handle, uint chipSelect, bool isAllOnes)
    {
        uint code = isAllOnes ? 0xFu : 0x0u; // 0xF = ALL_ONES, 0x0 = NO_ERRORS
        uint allOnesBit = isAllOnes ? (1u << 4) : 0u;

        _status0 = ((handle & 0xFFFFu) << 16)
                 | 0x0000_F000u
                 | (code << 8) // STATUS_AUX
                 | allOnesBit
                 | (chipSelect & 3u);

        _status1 = code | (code << 4) | (code << 8) | (code << 12);

        _ctrl |= 1u; // COMPLETE_IRQ
        SyncIrq();
    }

    public void CompleteEncode(uint handle, uint chipSelect)
    {
        _status0 = ((handle & 0xFFFFu) << 16) | 0x0000_F000u | (chipSelect & 3u);
        _status1 = 0u;
        // Note: ExistOS does not expect ECC8 IRQ to complete writes; keep COMPLETE_IRQ for decode.
    }

    private void SyncIrq()
    {
        bool cmplt = (_ctrl & 1u) != 0 && (_ctrl & (1u << 8)) != 0;
        bool bmErr = (_ctrl & (1u << 3)) != 0;
        _icoll.SetIrq(StmpIrq.Ecc8, cmplt || bmErr);
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _ctrl,
            0x10u => _status0,
            0x20u => _status1,
            0x80u => 0x4543_4338u, // "ECC8"
            0xA0u => 0x0100_0000u,
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        if (baseOffset == 0x00u)
        {
            _ctrl = ApplySftrstClkgate(_ctrl, value, () =>
            {
                _status0 = 0x0000_F000u;
                _status1 = 0u;
            });
            SyncIrq();
        }
    }
}

/// <summary>
/// STMP3770 General-Purpose Media Interface (GPMI) at APBH slot 3 (0x8000_C000).
/// Datasheet Chapter 13 (p.397-418). Attached to APBH DMA Channel 4.
/// </summary>
public sealed class GpmiController : StmpRegisterBlock, IApbhDmaClient
{
    public override string Name => "GPMI";

    private readonly VirtualNandFlash _nand;
    private readonly Ecc8Controller _ecc8;
    private readonly IcollController _icoll;

    private uint _ctrl0;
    private uint _compare;
    private uint _eccCtrl;
    private uint _eccCount;
    private uint _payloadAddr;
    private uint _auxAddr;
    private uint _ctrl1;
    private uint _timing0;
    private uint _timing1;

    private bool _eccWritePendingAux;

    public GpmiController(VirtualNandFlash nand, Ecc8Controller ecc8, IcollController icoll)
    {
        _nand = nand;
        _ecc8 = ecc8;
        _icoll = icoll;
        Reset();
    }

    public override void Reset()
    {
        _ctrl0 = BitSftrst | BitClkgate;
        _compare = 0u;
        _eccCtrl = 0u;
        _eccCount = 0u;
        _payloadAddr = 0u;
        _auxAddr = 0u;
        _ctrl1 = 0u;
        _timing0 = 0u;
        _timing1 = 0u;
        _eccWritePendingAux = false;
        _icoll.SetIrq(StmpIrq.Gpmi, false);
    }

    public bool ExecuteApbhDescriptor(int channel, uint dmaCmd, uint dmaBar, ReadOnlySpan<uint> pioWords, MemoryBus bus)
    {
        // Write PIO words sequentially into GPMI_CTRL0, COMPARE, ECCCTRL, ECCCOUNT, PAYLOAD, AUXILIARY
        if (pioWords.Length >= 1) _ctrl0 = pioWords[0];
        if (pioWords.Length >= 2) _compare = pioWords[1];
        if (pioWords.Length >= 3) _eccCtrl = pioWords[2];
        if (pioWords.Length >= 4) _eccCount = pioWords[3];
        if (pioWords.Length >= 5) _payloadAddr = pioWords[4];
        if (pioWords.Length >= 6) _auxAddr = pioWords[5];

        uint dmaOp = dmaCmd & 0x3u;       // 0=NO_XFER, 1=DMA_WRITE(dev->mem), 2=DMA_READ(mem->dev)
        int dmaBytes = (int)(dmaCmd >> 16);

        uint cmdMode = (_ctrl0 >> 24) & 0x3u; // 0=WRITE, 1=READ, 2=READ_AND_COMPARE, 3=WAIT_FOR_READY
        uint address = (_ctrl0 >> 17) & 0x7u; // 0=DATA, 1=CLE, 2=ALE
        bool addrInc = (_ctrl0 & (1u << 16)) != 0;
        uint cs = (_ctrl0 >> 20) & 0x3u;
        bool eccEnable = (_eccCtrl & (1u << 12)) != 0;
        uint eccCmd = (_eccCtrl >> 13) & 0x3u; // 0=DEC4, 1=ENC4, 2=DEC8, 3=ENC8
        uint bufMask = _eccCtrl & 0x1FFu;
        uint handle = _eccCtrl >> 16;

        // Continuation descriptor for ECC write auxiliary payload (chains_write[2]: pioWords==0, DMA_READ 19 bytes)
        if (pioWords.Length == 0 && dmaOp == 2u && _eccWritePendingAux && dmaBytes > 0)
        {
            Span<byte> auxBuf = stackalloc byte[VirtualNandFlash.PageSpareSize];
            int len = Math.Min(auxBuf.Length, dmaBytes);
            bus.DmaReadBytes(dmaBar, auxBuf[..len]);
            _nand.StageEccWriteAux(auxBuf[..len]);
            _eccWritePendingAux = false;
            _ecc8.CompleteEncode(handle, cs);
            return true;
        }

        switch (cmdMode)
        {
            case 3u: // WAIT_FOR_READY -> virtual NAND is instantaneously ready
                return true;

            case 2u: // READ_AND_COMPARE (NAND status check)
            {
                byte status = _nand.ReadDataByte();
                uint mask = (_compare >> 16) & 0xFFu;
                uint reference = _compare & 0xFFu;
                return (status & mask) == (reference & mask);
            }

            case 0u: // WRITE (Host -> NAND)
            {
                if (dmaOp == 2u && dmaBytes > 0)
                {
                    if (address == 1u) // NAND_CLE (+ optional ALE on subsequent bytes when ADDRESS_INCREMENT=1)
                    {
                        _eccWritePendingAux = false;
                        for (int i = 0; i < dmaBytes; i++)
                        {
                            byte b = bus.DmaRead8(dmaBar + (uint)i);
                            if (i == 0 || !addrInc)
                                _nand.SendCommand(b);
                            else
                                _nand.SendAddress(b);
                        }
                    }
                    else if (address == 2u) // NAND_ALE
                    {
                        for (int i = 0; i < dmaBytes; i++)
                        {
                            _nand.SendAddress(bus.DmaRead8(dmaBar + (uint)i));
                        }
                    }
                    else // NAND_DATA
                    {
                        if (eccEnable && (eccCmd == 1u || eccCmd == 3u))
                        {
                            byte[] dataBuf = new byte[Math.Max(dmaBytes, VirtualNandFlash.PageDataSize)];
                            bus.DmaReadBytes(dmaBar, dataBuf.AsSpan(0, dmaBytes));
                            _nand.StageEccWritePayload(dataBuf.AsSpan(0, Math.Min(dmaBytes, VirtualNandFlash.PageDataSize)));
                            _eccWritePendingAux = (bufMask & 0x100u) != 0;
                            if (!_eccWritePendingAux)
                            {
                                _ecc8.CompleteEncode(handle, cs);
                            }
                        }
                        else
                        {
                            for (int i = 0; i < dmaBytes; i++)
                            {
                                _nand.WriteDataByte(bus.DmaRead8(dmaBar + (uint)i));
                            }
                        }
                    }
                }
                return true;
            }

            case 1u: // READ (NAND -> Host)
            {
                if (eccEnable && (eccCmd == 0u || eccCmd == 2u))
                {
                    byte[] dataBuf = new byte[VirtualNandFlash.PageDataSize];
                    Span<byte> auxBuf = stackalloc byte[VirtualNandFlash.PageSpareSize];
                    _nand.LoadPageForEccRead(dataBuf, auxBuf, out bool isAllOnes);

                    if ((bufMask & 0x0Fu) != 0 && _payloadAddr != 0u)
                    {
                        int payloadLen = 0;
                        for (int s = 0; s < 4; s++)
                        {
                            if ((bufMask & (1u << s)) != 0) payloadLen += 512;
                        }
                        bus.DmaWriteBytes(_payloadAddr, dataBuf.AsSpan(0, payloadLen));
                    }
                    if ((bufMask & 0x100u) != 0 && _auxAddr != 0u)
                    {
                        bus.DmaWriteBytes(_auxAddr, auxBuf[..VirtualNandFlash.MetaSize]);
                    }

                    _ecc8.CompleteDecode(handle, cs, isAllOnes);
                    return true;
                }

                if (dmaOp == 1u && dmaBytes > 0)
                {
                    for (int i = 0; i < dmaBytes; i++)
                    {
                        bus.DmaWrite8(dmaBar + (uint)i, _nand.ReadDataByte());
                    }
                }
                return true;
            }

            default:
                return true;
        }
    }

    private void SyncIrq()
    {
        bool dev = (_ctrl1 & (1u << 10)) != 0 && (_ctrl0 & (1u << 28)) != 0;
        bool tmo = (_ctrl1 & (1u << 9)) != 0 && (_ctrl0 & (1u << 27)) != 0;
        _icoll.SetIrq(StmpIrq.Gpmi, dev || tmo);
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        return baseOffset switch
        {
            0x00u => _ctrl0 & ~(1u << 29), // RUN=0 (idle)
            0x10u => _compare,
            0x20u => _eccCtrl,
            0x30u => _eccCount,
            0x40u => _payloadAddr,
            0x50u => _auxAddr,
            0x60u => _ctrl1,
            0x70u => _timing0,
            0x80u => _timing1,
            0xB0u => (1u << 31) | (1u << 5), // GPMI_STAT: PRESENT=1, FIFO_EMPTY=1
            _ => 0u,
        };
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
                _ctrl0 = ApplySftrstClkgate(_ctrl0, value, () =>
                {
                    _ctrl1 = 0u;
                    _eccCtrl = 0u;
                    _eccWritePendingAux = false;
                });
                SyncIrq();
                break;
            case 0x10u: _compare = value; break;
            case 0x20u: _eccCtrl = value; break;
            case 0x30u: _eccCount = value; break;
            case 0x40u: _payloadAddr = value; break;
            case 0x50u: _auxAddr = value; break;
            case 0x60u:
                _ctrl1 = value;
                SyncIrq();
                break;
            case 0x70u: _timing0 = value; break;
            case 0x80u: _timing1 = value; break;
        }
    }
}
