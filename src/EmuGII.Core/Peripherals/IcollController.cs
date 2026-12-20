using EmuGII.Core.Memory;

namespace EmuGII.Core.Peripherals;

/// <summary>
/// STMP3770 Interrupt Collector (ICOLL) at APBH slot 0 (0x8000_0000).
/// Datasheet Chapter 5 (p.75-124).
/// </summary>
public sealed class IcollController : StmpRegisterBlock
{
    public override string Name => "ICOLL";

    private const int MaxIrqs = 64;

    private uint _ctrl;
    private uint _vbase;
    private readonly uint[] _priority = new uint[16]; // 4 IRQs per register (64 total)
    private ulong _hwPendingMask;
    private int _activeIrq = -1;
    private int _activeLevel = -1;
    private bool _inService;

    public Action<bool>? OnIrqLineChanged { get; set; }
    public Action<bool>? OnFiqLineChanged { get; set; }

    public int ActiveIrq => _activeIrq;
    public ulong PendingMask => _hwPendingMask;

    public IcollController()
    {
        Reset();
    }

    public override void Reset()
    {
        _ctrl = BitSftrst | BitClkgate;
        _vbase = 0u;
        Array.Clear(_priority);
        _hwPendingMask = 0ul;
        _activeIrq = -1;
        _activeLevel = -1;
        _inService = false;
        UpdateCpuLines();
    }

    public void SetIrq(int irq, bool asserted)
    {
        if ((uint)irq >= MaxIrqs) return;
        ulong bit = 1ul << irq;
        ulong next = asserted ? (_hwPendingMask | bit) : (_hwPendingMask & ~bit);
        if (next != _hwPendingMask)
        {
            _hwPendingMask = next;
            UpdateCpuLines();
        }
    }

    private bool IsEnabled(int irq)
    {
        uint reg = _priority[irq >> 2];
        int shift = (irq & 3) * 8;
        return ((reg >> (shift + 2)) & 1u) != 0;
    }

    private bool IsSoftIrq(int irq)
    {
        uint reg = _priority[irq >> 2];
        int shift = (irq & 3) * 8;
        return ((reg >> (shift + 3)) & 1u) != 0;
    }

    private int GetPriority(int irq)
    {
        uint reg = _priority[irq >> 2];
        int shift = (irq & 3) * 8;
        return (int)((reg >> shift) & 3u);
    }

    private int SelectHighestPendingIrq(out int bestLevel)
    {
        int bestIrq = -1;
        bestLevel = -1;
        for (int i = 0; i < MaxIrqs; i++)
        {
            bool pending = ((_hwPendingMask >> i) & 1ul) != 0 || IsSoftIrq(i);
            if (!pending || !IsEnabled(i)) continue;
            int prio = GetPriority(i);
            if (prio > bestLevel)
            {
                bestLevel = prio;
                bestIrq = i;
            }
        }
        return bestIrq;
    }

    private void UpdateCpuLines()
    {
        bool finalEn = (_ctrl & (1u << 16)) != 0;
        bool gated = (_ctrl & (BitSftrst | BitClkgate)) != 0;
        bool irqAsserted = false;

        if (finalEn && !gated && !_inService)
        {
            int irq = SelectHighestPendingIrq(out _);
            irqAsserted = irq >= 0;
        }

        OnIrqLineChanged?.Invoke(irqAsserted);
    }

    private uint ComputeVectorAddress(int irqNum)
    {
        if (irqNum < 0) irqNum = 0;
        uint pitchField = (_ctrl >> 21) & 0x7u;
        uint pitchBytes = pitchField switch
        {
            0 => 4u,
            1 => 4u,
            2 => 8u,
            3 => 12u,
            4 => 16u,
            5 => 20u,
            6 => 24u,
            7 => 28u,
            _ => 4u,
        };
        return (_vbase & ~3u) + (uint)irqNum * pitchBytes;
    }

    protected override uint ReadRegister(uint baseOffset)
    {
        switch (baseOffset)
        {
            case 0x00u: // ICOLL_VECTOR
            {
                bool armRse = (_ctrl & (1u << 18)) != 0;
                if (!_inService)
                {
                    int irq = SelectHighestPendingIrq(out int lvl);
                    if (irq >= 0)
                    {
                        _activeIrq = irq;
                        _activeLevel = lvl;
                        if (armRse)
                        {
                            _inService = true;
                            UpdateCpuLines();
                        }
                    }
                }
                return ComputeVectorAddress(_activeIrq);
            }

            case 0x10u: // ICOLL_LEVELACK
                return 0u;

            case 0x20u: // ICOLL_CTRL
                return _ctrl;

            case 0x30u: // ICOLL_STAT
                return _activeIrq >= 0 ? (uint)(_activeIrq & 0x3F) : 0u;

            case 0x40u: // ICOLL_RAW0
                return (uint)(_hwPendingMask & 0xFFFF_FFFFul);

            case 0x50u: // ICOLL_RAW1
                return (uint)(_hwPendingMask >> 32);

            case >= 0x60u and <= 0x150u:
            {
                int idx = (int)((baseOffset - 0x60u) >> 4);
                return _priority[idx];
            }

            case 0x160u: // ICOLL_VBASE
                return _vbase;

            default:
                return 0u;
        }
    }

    protected override void WriteRegister(uint baseOffset, uint value)
    {
        switch (baseOffset)
        {
            case 0x00u: // ICOLL_VECTOR write (non-RSE ack / notify)
                if (!_inService)
                {
                    int irq = SelectHighestPendingIrq(out int lvl);
                    if (irq >= 0)
                    {
                        _activeIrq = irq;
                        _activeLevel = lvl;
                        _inService = true;
                    }
                }
                UpdateCpuLines();
                break;

            case 0x10u: // ICOLL_LEVELACK
                if ((value & 0xFu) != 0)
                {
                    _inService = false;
                    _activeIrq = -1;
                    _activeLevel = -1;
                    UpdateCpuLines();
                }
                break;

            case 0x20u: // ICOLL_CTRL
                _ctrl = ApplySftrstClkgate(_ctrl, value, () =>
                {
                    Array.Clear(_priority);
                    _vbase = 0u;
                    _inService = false;
                    _activeIrq = -1;
                    _activeLevel = -1;
                });
                UpdateCpuLines();
                break;

            case >= 0x60u and <= 0x150u:
            {
                int idx = (int)((baseOffset - 0x60u) >> 4);
                _priority[idx] = value;
                UpdateCpuLines();
                break;
            }

            case 0x160u: // ICOLL_VBASE
                _vbase = value & ~3u;
                break;
        }
    }
}
