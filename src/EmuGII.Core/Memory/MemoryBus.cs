using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace EmuGII.Core.Memory;

/// <summary>
/// STMP3770 physical AHB/APB memory bus (Datasheet Chapter 35, p.1017-1018).
///   0x0000_0000 - 0x0007_FFFF : 512 KiB On-Chip SRAM (aliased up to 0x3FFF_FFFF)
///   0x4000_0000 - 0x7FFF_FFFF : AHB Default Slave (Bus Error)
///   0x8000_0000 - 0x8003_FFFF : APBH Peripherals (16 x 16 KiB slots)
///   0x8004_0000 - 0x8007_FFFF : APBX Peripherals (32 x 8 KiB slots)
///   0x8008_0000 - 0x800B_FFFF : USB Controller (ChipIdea OTG)
///   0x800C_0000 - 0x800C_3FFF : 16 KiB Hardware DFLPT
///   0x800E_0000 - 0xBFFF_FFFF : AHB Default Slave (Bus Error)
///   0xC000_0000 - 0xFFFF_FFFF : 64 KiB On-Chip Mask BootROM (mirrored every 64 KiB)
/// </summary>
public sealed unsafe class MemoryBus : IDisposable
{
    public const uint SramSize = 512 * 1024;
    public const uint SramMask = SramSize - 1;
    public const uint BootRomSize = 64 * 1024;
    public const uint BootRomMask = BootRomSize - 1;

    private readonly byte* _sram;
    private readonly byte* _bootRom;
    private bool _bootRomLoaded;
    private bool _disposed;

    // APBH: 16 slots of 0x4000 (0x8000_0000..0x8003_FFFF)
    private readonly IMmioDevice?[] _apbhDevices = new IMmioDevice?[16];
    // APBX: 32 slots of 0x2000 (0x8004_0000..0x8007_FFFF)
    private readonly IMmioDevice?[] _apbxDevices = new IMmioDevice?[32];
    private IMmioDevice? _usbCtrl;

    public Dflpt Dflpt { get; } = new();

    public bool StrictBusErrors { get; set; } = true;
    public Action<uint, bool, uint>? UnmappedMmioHook { get; set; }

    public byte* SramPtr => _sram;
    public byte* BootRomPtr => _bootRom;
    public bool IsBootRomLoaded => _bootRomLoaded;

    public MemoryBus()
    {
        _sram = (byte*)NativeMemory.AllocZeroed(SramSize);
        _bootRom = (byte*)NativeMemory.AllocZeroed(BootRomSize);
    }

    public void RegisterApbh(int slot, IMmioDevice device)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, 16);
        _apbhDevices[slot] = device;
    }

    public void RegisterApbx(int slot, IMmioDevice device)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, 32);
        _apbxDevices[slot] = device;
    }

    public void RegisterUsbCtrl(IMmioDevice device)
    {
        _usbCtrl = device;
    }

    public void LoadBootRom(ReadOnlySpan<byte> romData)
    {
        new Span<byte>(_bootRom, (int)BootRomSize).Clear();
        int len = Math.Min(romData.Length, (int)BootRomSize);
        romData[..len].CopyTo(new Span<byte>(_bootRom, (int)BootRomSize));
        _bootRomLoaded = len > 0;
    }

    public void ClearSram()
    {
        new Span<byte>(_sram, (int)SramSize).Clear();
    }

    public void Reset()
    {
        Dflpt.Reset();
        for (int i = 0; i < _apbhDevices.Length; i++) _apbhDevices[i]?.Reset();
        for (int i = 0; i < _apbxDevices.Length; i++) _apbxDevices[i]?.Reset();
        _usbCtrl?.Reset();
    }

    /// <summary>
    /// Resolves a direct unmanaged pointer for a 1 KiB physical page when backed by SRAM or BootROM.
    /// Returns null for MMIO, DFLPT, or unmapped regions.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte* GetDirectPagePointer(uint paddr, out bool writable)
    {
        if (paddr < 0x4000_0000u)
        {
            writable = true;
            return _sram + ((paddr & SramMask) & ~0x3FFu);
        }
        if (paddr >= 0xC000_0000u)
        {
            writable = false;
            return _bootRom + ((paddr & BootRomMask) & ~0x3FFu);
        }
        writable = false;
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadPhys32(uint paddr, out uint value)
    {
        uint aligned = paddr & ~3u;
        if (aligned < 0x4000_0000u)
        {
            value = *(uint*)(_sram + (aligned & SramMask));
            return true;
        }
        if (aligned >= 0xC000_0000u)
        {
            value = *(uint*)(_bootRom + (aligned & BootRomMask));
            return true;
        }
        if ((aligned & 0xFFF0_0000u) == 0x8000_0000u)
        {
            return TryReadIo32(aligned, out value);
        }
        value = 0u;
        return !StrictBusErrors;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWritePhys32(uint paddr, uint value)
    {
        uint aligned = paddr & ~3u;
        if (aligned < 0x4000_0000u)
        {
            *(uint*)(_sram + (aligned & SramMask)) = value;
            return true;
        }
        if (aligned >= 0xC000_0000u)
        {
            // BootROM is read-only; ignore or fault.
            return true;
        }
        if ((aligned & 0xFFF0_0000u) == 0x8000_0000u)
        {
            return TryWriteIo32(aligned, value);
        }
        return !StrictBusErrors;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadPhys16(uint paddr, out ushort value)
    {
        uint aligned = paddr & ~1u;
        if (aligned < 0x4000_0000u)
        {
            value = *(ushort*)(_sram + (aligned & SramMask));
            return true;
        }
        if (aligned >= 0xC000_0000u)
        {
            value = *(ushort*)(_bootRom + (aligned & BootRomMask));
            return true;
        }
        if (!TryReadPhys32(aligned & ~3u, out uint w))
        {
            value = 0;
            return false;
        }
        int shift = (int)((aligned & 2u) * 8u);
        value = (ushort)(w >> shift);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWritePhys16(uint paddr, ushort value)
    {
        uint aligned = paddr & ~1u;
        if (aligned < 0x4000_0000u)
        {
            *(ushort*)(_sram + (aligned & SramMask)) = value;
            return true;
        }
        if (aligned >= 0xC000_0000u)
        {
            return true;
        }
        if ((aligned & 0xFFF0_0000u) == 0x8000_0000u)
        {
            int shift = (int)((aligned & 2u) * 8u);
            uint regAddr = aligned & ~3u;
            // On STMP3770 SCT aliases (+4/+8/+C), lane-shifted write modifies only the addressed halfword.
            if (IsSctAlias(regAddr))
            {
                return TryWriteIo32(regAddr, (uint)value << shift);
            }
            if (!TryReadIo32(regAddr, out uint cur)) return false;
            uint mask = 0xFFFFu << shift;
            uint next = (cur & ~mask) | ((uint)value << shift);
            return TryWriteIo32(regAddr, next);
        }
        return !StrictBusErrors;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReadPhys8(uint paddr, out byte value)
    {
        if (paddr < 0x4000_0000u)
        {
            value = _sram[paddr & SramMask];
            return true;
        }
        if (paddr >= 0xC000_0000u)
        {
            value = _bootRom[paddr & BootRomMask];
            return true;
        }
        if (!TryReadPhys32(paddr & ~3u, out uint w))
        {
            value = 0;
            return false;
        }
        int shift = (int)((paddr & 3u) * 8u);
        value = (byte)(w >> shift);
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryWritePhys8(uint paddr, byte value)
    {
        if (paddr < 0x4000_0000u)
        {
            _sram[paddr & SramMask] = value;
            return true;
        }
        if (paddr >= 0xC000_0000u)
        {
            return true;
        }
        if ((paddr & 0xFFF0_0000u) == 0x8000_0000u)
        {
            int shift = (int)((paddr & 3u) * 8u);
            uint regAddr = paddr & ~3u;
            if (IsSctAlias(regAddr))
            {
                return TryWriteIo32(regAddr, (uint)value << shift);
            }
            if (!TryReadIo32(regAddr, out uint cur)) return false;
            uint mask = 0xFFu << shift;
            uint next = (cur & ~mask) | ((uint)value << shift);
            return TryWriteIo32(regAddr, next);
        }
        return !StrictBusErrors;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSctAlias(uint alignedIoAddr)
    {
        // USBCTRL (0x8008_0000..0x800B_FFFF) and DFLPT (0x800C_0000+) do not use SCT aliases.
        return alignedIoAddr < 0x8008_0000u && (alignedIoAddr & 0xCu) != 0u;
    }

    private bool TryReadIo32(uint paddr, out uint value)
    {
        uint off = paddr - 0x8000_0000u;
        if (off < 0x40000u)
        {
            int slot = (int)(off >> 14);
            var dev = _apbhDevices[slot];
            if (dev is not null)
            {
                value = dev.Read32(off & 0x3FFFu);
                return true;
            }
            UnmappedMmioHook?.Invoke(paddr, false, 0u);
            value = 0u;
            return true;
        }
        if (off < 0x80000u)
        {
            int slot = (int)((off - 0x40000u) >> 13);
            var dev = _apbxDevices[slot];
            if (dev is not null)
            {
                value = dev.Read32(off & 0x1FFFu);
                return true;
            }
            UnmappedMmioHook?.Invoke(paddr, false, 0u);
            value = 0u;
            return true;
        }
        if (off < 0xC0000u)
        {
            if (_usbCtrl is not null)
            {
                value = _usbCtrl.Read32(off - 0x80000u);
                return true;
            }
            UnmappedMmioHook?.Invoke(paddr, false, 0u);
            value = 0u;
            return true;
        }
        if (off < 0xC4000u)
        {
            value = Dflpt.ReadEntry(off - 0xC0000u);
            return true;
        }
        // 0x800C_4000..0x800F_FFFF: AHB default slave
        value = 0u;
        return !StrictBusErrors;
    }

    private bool TryWriteIo32(uint paddr, uint value)
    {
        uint off = paddr - 0x8000_0000u;
        if (off < 0x40000u)
        {
            int slot = (int)(off >> 14);
            var dev = _apbhDevices[slot];
            if (dev is not null)
            {
                dev.Write32(off & 0x3FFFu, value);
                return true;
            }
            UnmappedMmioHook?.Invoke(paddr, true, value);
            return true;
        }
        if (off < 0x80000u)
        {
            int slot = (int)((off - 0x40000u) >> 13);
            var dev = _apbxDevices[slot];
            if (dev is not null)
            {
                dev.Write32(off & 0x1FFFu, value);
                return true;
            }
            UnmappedMmioHook?.Invoke(paddr, true, value);
            return true;
        }
        if (off < 0xC0000u)
        {
            if (_usbCtrl is not null)
            {
                _usbCtrl.Write32(off - 0x80000u, value);
                return true;
            }
            UnmappedMmioHook?.Invoke(paddr, true, value);
            return true;
        }
        if (off < 0xC4000u)
        {
            return Dflpt.TryWriteEntry(off - 0xC0000u, value);
        }
        return !StrictBusErrors;
    }

    // DMA helpers (bypass MMU, directly access physical address space)
    public uint DmaRead32(uint paddr)
    {
        TryReadPhys32(paddr, out uint v);
        return v;
    }

    public void DmaWrite32(uint paddr, uint value)
    {
        TryWritePhys32(paddr, value);
    }

    public byte DmaRead8(uint paddr)
    {
        TryReadPhys8(paddr, out byte v);
        return v;
    }

    public void DmaWrite8(uint paddr, byte value)
    {
        TryWritePhys8(paddr, value);
    }

    public void DmaReadBytes(uint paddr, Span<byte> dest)
    {
        if (paddr < 0x4000_0000u)
        {
            uint off = paddr & SramMask;
            int first = (int)Math.Min((uint)dest.Length, SramSize - off);
            new ReadOnlySpan<byte>(_sram + off, first).CopyTo(dest);
            if (first < dest.Length)
            {
                DmaReadBytes(paddr + (uint)first, dest[first..]);
            }
            return;
        }
        for (int i = 0; i < dest.Length; i++)
        {
            dest[i] = DmaRead8(paddr + (uint)i);
        }
    }

    public void DmaWriteBytes(uint paddr, ReadOnlySpan<byte> src)
    {
        if (paddr < 0x4000_0000u)
        {
            uint off = paddr & SramMask;
            int first = (int)Math.Min((uint)src.Length, SramSize - off);
            src[..first].CopyTo(new Span<byte>(_sram + off, first));
            if (first < src.Length)
            {
                DmaWriteBytes(paddr + (uint)first, src[first..]);
            }
            return;
        }
        for (int i = 0; i < src.Length; i++)
        {
            DmaWrite8(paddr + (uint)i, src[i]);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        NativeMemory.Free(_sram);
        NativeMemory.Free(_bootRom);
    }
}
