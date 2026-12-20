using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 APBX DMA Controller (APBH slot 9, 0x8002_4000).
/// </summary>
public sealed class ApbxDmaController : StmpRegisterBlock
{
    public override string Name => "APBX";

    private uint _ctrl0;
    private uint _ctrl1;
    private uint _ctrl2;
    private uint _channelCtrl;

    public ApbxDmaController() => Reset();

    public override void Reset()
    {
        _ctrl0 = BitSftrst | BitClkgate;
        _ctrl1 = 0u;
        _ctrl2 = 0u;
        _channelCtrl = 0u;
    }

    protected override uint ReadRegister(uint baseOffset) => baseOffset switch
    {
        0x00u => _ctrl0,
        0x10u => _ctrl1,
        0x20u => _ctrl2,
        0x30u => _channelCtrl,
        0x800u => 0x0100_0000u,
        _ => 0u,
    };

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
                _ctrl0 = ApplySftrstClkgate(_ctrl0, value, () => { _ctrl1 = _ctrl2 = _channelCtrl = 0u; });
                break;
            case 0x10u: _ctrl1 = value; break;
            case 0x20u: _ctrl2 = value; break;
            case 0x30u: _channelCtrl = value & ~0xFFFF_0000u; break; // auto-clear reset bits
        }
    }
}

/// <summary>
/// STMP3770 Integrated USB 2.0 PHY (APBX slot 0x1E, 0x8007_C000).
/// </summary>
public sealed class UsbPhyController : StmpRegisterBlock
{
    public override string Name => "USBPHY";

    private uint _pwd;
    private uint _tx;
    private uint _rx;
    private uint _ctrl;

    public UsbPhyController() => Reset();

    public override void Reset()
    {
        _pwd = 0x001E_1C00u;
        _tx = 0u;
        _rx = 0u;
        _ctrl = BitSftrst | BitClkgate;
    }

    protected override uint ReadRegister(uint baseOffset) => baseOffset switch
    {
        0x00u => _pwd,
        0x10u => _tx,
        0x20u => _rx,
        0x30u => _ctrl,
        0x40u => 0u, // STATUS
        0x80u => 0x0100_0000u,
        _ => 0u,
    };

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u: _pwd = value; break;
            case 0x10u: _tx = value; break;
            case 0x20u: _rx = value; break;
            case 0x30u: _ctrl = ApplySftrstClkgate(_ctrl, value, () => { _pwd = 0x001E_1C00u; }); break;
        }
    }
}

/// <summary>
/// STMP3770 ChipIdea USB 2.0 High-Speed OTG Controller (0x8008_0000).
/// Implements capability/operational registers so TinyUSB dcd_init() and BootROM probe cleanly.
/// </summary>
public sealed class UsbCtrlController : IMmioDevice
{
    public string Name => "USBCTRL";

    private readonly uint[] _regs = new uint[0x200 / 4];

    public UsbCtrlController() => Reset();

    public void Reset()
    {
        Array.Clear(_regs);
        _regs[0x100 / 4] = 0x0100_0040u; // CAPLENGTH=0x40, HCIVERSION=0x0100
        _regs[0x104 / 4] = 0x0001_0011u; // HCSPARAMS
        _regs[0x108 / 4] = 0x0000_0006u; // HCCPARAMS
        _regs[0x120 / 4] = 0x0000_0001u; // DCIVERSION
        _regs[0x124 / 4] = 0x0000_0184u; // DCCPARAMS: DC=1, HC=1, DEN=4
        _regs[0x184 / 4] = 0x0C00_0000u; // PORTSC1: High-Speed
        _regs[0x1A4 / 4] = 0x0000_0F08u; // OTGSC: B-device, VBUS valid
        _regs[0x1C0 / 4] = 0x0080_0080u; // ENDPTCTRL0: RXE | TXE
    }

    public uint Read32(uint offset)
    {
        if (offset < 0x200u)
        {
            return _regs[offset >> 2];
        }
        return 0u;
    }

    public void Write32(uint offset, uint value)
    {
        if (offset >= 0x200u) return;
        switch (offset)
        {
            case 0x140u: // USBCMD: auto-clear RESET (bit 1)
                if ((value & 2u) != 0)
                {
                    Reset();
                    _regs[0x140 / 4] = value & ~2u;
                }
                else
                {
                    _regs[0x140 / 4] = value;
                }
                break;
            case 0x144u: // USBSTS (W1C)
            case 0x1ACu: // ENDPTSETUPSTAT (W1C)
            case 0x1BCu: // ENDPTCOMPLETE (W1C)
                _regs[offset >> 2] &= ~value;
                break;
            case 0x1B0u: // ENDPTPRIME: auto-clear
            case 0x1B4u: // ENDPTFLUSH: auto-clear
                _regs[offset >> 2] = 0u;
                break;
            default:
                _regs[offset >> 2] = value;
                break;
        }
    }
}

/// <summary>
/// STMP3770 On-Chip OTP eFuse Controller (OCOTP) at APBH slot 0x0B (0x8002_C000).
/// Datasheet Chapter 8 (p.169-186):
///   0x000 CTRL, 0x010 DATA, 0x020..0x210 OTP words (CUST0..3, CRYPTO0..3, ..., CUSTCAP 0x110, LOCK 0x120, ROM0..2 0x1A0..0x1C0),
///   0x220 VERSION. Reading non-shadowed words without CTRL.RD_BANK_OPEN sets CTRL.ERROR and returns 0xBADA_BADA.
/// </summary>
public sealed class OcotpController : StmpRegisterBlock
{
    public override string Name => "OCOTP";

    private const uint BitBusy = 1u << 8;
    private const uint BitError = 1u << 9;
    private const uint BitRdBankOpen = 1u << 12;
    private const uint BitReloadShadows = 1u << 13;

    private uint _ctrl;
    private uint _data;
    private readonly uint[] _otpWords = new uint[32]; // 0x20..0x210 (4 banks x 8 words)

    public OcotpController() => Reset();

    public override void Reset()
    {
        _ctrl = 0u;
        _data = 0u;
        Array.Clear(_otpWords);
        // HW_OCOTP_ROM0 (0x1A0 -> idx 24): BM[3:0] at bits [27:24] = 0x4 (GPMI NAND 8-bit ECC4 3.3V)
        _otpWords[24] = 0x0400_0000u;
        // HW_OCOTP_ROM1 (0x1B0 -> idx 25): BOOT_SEARCH_COUNT[11:8] = 2, NUMBER_OF_NANDS[2:0] = 1
        _otpWords[25] = 0x0000_0201u;
        // HW_OCOTP_ROM2 (0x1C0 -> idx 26): default SigmaTel VID/PID (0 -> 066F:3770)
        _otpWords[26] = 0u;
    }

    public void SetRomBootMode(byte bm4)
    {
        _otpWords[24] = (_otpWords[24] & ~0x0F00_0000u) | ((uint)(bm4 & 0xF) << 24);
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        if (baseOffset == 0x00u) return _ctrl & ~BitBusy;
        if (baseOffset == 0x10u) return _data;
        if (baseOffset == 0x220u) return 0x0100_0000u; // HW_OCOTP_VERSION
        if (baseOffset >= 0x20u && baseOffset <= 0x210u)
        {
            int idx = (int)((baseOffset - 0x20u) >> 4);
            // CUSTCAP (0x110, idx 15) and LOCK (0x120, idx 16) are shadowed registers readable anytime.
            bool shadowed = baseOffset is 0x110u or 0x120u;
            if (!shadowed && (_ctrl & BitRdBankOpen) == 0)
            {
                _ctrl |= BitError;
                return 0xBADA_BADAu;
            }
            if ((uint)idx < _otpWords.Length) return _otpWords[idx];
        }
        return 0u;
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u:
                // RELOAD_SHADOWS & BUSY self-clear immediately; WR_UNLOCK/RD_BANK_OPEN/ERROR/ADDR persist
                _ctrl = value & ~(BitReloadShadows | BitBusy);
                break;
            case 0x10u:
                _data = value;
                if (((_ctrl >> 16) & 0xFFFFu) == 0x3E77u && (_ctrl & BitRdBankOpen) == 0)
                {
                    int addr = (int)(_ctrl & 0x1Fu);
                    if ((uint)addr < _otpWords.Length)
                    {
                        _otpWords[addr] |= value; // OTP eFuses can only program 0 -> 1
                    }
                    _ctrl &= 0x0000_FFFFu; // Clear WR_UNLOCK after programming
                }
                break;
        }
    }
}
