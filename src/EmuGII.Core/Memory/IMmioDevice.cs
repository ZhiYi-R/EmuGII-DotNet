namespace EmuGII.Core.Memory;

/// <summary>
/// Interface for 32-bit memory-mapped STMP3770 peripherals.
/// Offsets are relative to the module's base address.
/// </summary>
public interface IMmioDevice
{
    string Name { get; }
    uint Read32(uint offset);
    void Write32(uint offset, uint value);
    void Reset();
}

/// <summary>
/// Base class for STMP3770 peripherals that follow the SigmaTel/Freescale
/// 16-byte register stride with atomic +0x0 RW, +0x4 SET, +0x8 CLR, +0xC TOG aliases.
/// </summary>
public abstract class StmpRegisterBlock : IMmioDevice
{
    public const uint BitSftrst = 1u << 31;
    public const uint BitClkgate = 1u << 30;

    public abstract string Name { get; }

    public virtual uint Read32(uint offset)
    {
        uint baseOff = offset & ~0xFu;
        return ReadRegister(baseOff);
    }

    public virtual void Write32(uint offset, uint value)
    {
        uint baseOff = offset & ~0xFu;
        uint sctOp = (offset >> 2) & 0x3u;
        WriteRegisterSct(baseOff, sctOp, value);
    }

    public abstract void Reset();

    protected abstract uint ReadRegister(uint baseOffset);

    /// <summary>
    /// Default SCT handler: computes the new value from RW/SET/CLR/TOG and forwards to WriteRegister.
    /// Override for registers with W1C bits or special side effects on SET/CLR.
    /// </summary>
    protected virtual void WriteRegisterSct(uint baseOffset, uint sctOp, uint value)
    {
        uint next = sctOp switch
        {
            0 => value,
            1 => ReadRegister(baseOffset) | value,
            2 => ReadRegister(baseOffset) & ~value,
            3 => ReadRegister(baseOffset) ^ value,
            _ => value,
        };
        WriteRegister(baseOffset, next);
    }

    protected abstract void WriteRegister(uint baseOffset, uint value);

    /// <summary>
    /// Standard STMP3770 SFTRST/CLKGATE control register helper:
    /// setting SFTRST=1 forces CLKGATE=1 and triggers module reset;
    /// clearing SFTRST leaves CLKGATE=1 until software clears CLKGATE separately.
    /// </summary>
    protected static uint ApplySftrstClkgate(uint current, uint next, Action onSoftReset)
    {
        bool wasReset = (current & BitSftrst) != 0;
        bool nowReset = (next & BitSftrst) != 0;
        if (nowReset)
        {
            if (!wasReset)
            {
                onSoftReset();
            }
            return (next & ~BitClkgate) | BitSftrst | BitClkgate;
        }
        return next;
    }

    /// <summary>
    /// Applies SCT op to an arbitrary backing field without triggering custom hooks.
    /// </summary>
    protected static uint ApplySctValue(uint current, uint sctOp, uint value) => sctOp switch
    {
        0 => value,
        1 => current | value,
        2 => current & ~value,
        3 => current ^ value,
        _ => value,
    };
}
