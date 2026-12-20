namespace EmuGII.Core.Memory;

/// <summary>
/// STMP3770 Hardware Default First-Level Page Table (DFLPT) at 0x800C_0000 - 0x800C_3FFF.
/// Datasheet Chapter 6 (p.125-128):
///   - 8 movable L1 PTE slots (MPTE0..7), bound via HW_DIGCTL_MPTEn_LOC (reset: slot n -> seg n, val 0).
///   - 1 semi-programmable fixed PTE at seg 0x800 (0x800C_2000) for PIO 0x8000_0000..0x800F_FFFF.
///   - Reading an unbound PTE returns 0 (causes section translation fault on MMU walk).
///   - Writing an unbound PTE triggers a bus error (ARM Data Abort).
/// </summary>
public sealed class Dflpt
{
    public const uint BaseAddress = 0x800C_0000u;
    public const uint Size = 0x4000u;
    public const uint FixedPioSegment = 0x800u;

    // Table 101 (p.128): bits [31:12]=0x80000 (RO), [11:10]=AP (RW, reset 3),
    // [9]=0 (RO), [8:5]=DOMAIN (RW, reset 0), [4]=1 (RO), [3]=0 (RO), [2]=B (RW, reset 0), [1:0]=2 (RO).
    private const uint Pte2048FixedBits = 0x8000_0012u;
    private const uint Pte2048WritableMask = 0x0000_0DE4u;
    private const uint Pte2048ResetValue = 0x8000_0C12u;

    private readonly uint[] _mpteLoc = new uint[8];
    private readonly uint[] _mpteVal = new uint[8];
    private uint _pte2048 = Pte2048ResetValue;

    public event Action? MappingChanged;

    public Dflpt()
    {
        Reset();
    }

    public void Reset()
    {
        for (uint i = 0; i < 8; i++)
        {
            _mpteLoc[i] = i;
            _mpteVal[i] = 0u;
        }
        _pte2048 = Pte2048ResetValue;
        MappingChanged?.Invoke();
    }

    public uint GetMpteLoc(int slot) => (uint)slot < 8u ? _mpteLoc[slot] : 0u;

    public uint GetMpteValue(int slot) => (uint)slot < 8u ? _mpteVal[slot] : 0u;

    public uint Pte2048 => _pte2048;

    public void SetMpteLoc(int slot, uint segment)
    {
        if ((uint)slot >= 8u) return;
        uint masked = segment & 0xFFFu;
        if (_mpteLoc[slot] != masked)
        {
            _mpteLoc[slot] = masked;
            MappingChanged?.Invoke();
        }
    }

    public uint ReadEntry(uint offset)
    {
        uint seg = (offset >> 2) & 0xFFFu;
        if (seg == FixedPioSegment)
        {
            return _pte2048;
        }

        // Check movable slots (return last/first match; hardware says overlap is undefined).
        for (int i = 0; i < 8; i++)
        {
            if (_mpteLoc[i] == seg)
            {
                return _mpteVal[i];
            }
        }
        return 0u;
    }

    /// <summary>
    /// Writes a 32-bit L1 PTE entry. Returns false if the target segment is not bound
    /// to any MPTE slot (causing an AHB bus error / ARM Data Abort per Datasheet p.126).
    /// </summary>
    public bool TryWriteEntry(uint offset, uint value)
    {
        uint seg = (offset >> 2) & 0xFFFu;
        if (seg == FixedPioSegment)
        {
            _pte2048 = Pte2048FixedBits | (value & Pte2048WritableMask);
            MappingChanged?.Invoke();
            return true;
        }

        bool written = false;
        for (int i = 0; i < 8; i++)
        {
            if (_mpteLoc[i] == seg)
            {
                _mpteVal[i] = value;
                written = true;
            }
        }
        if (written)
        {
            MappingChanged?.Invoke();
        }
        return written;
    }
}
