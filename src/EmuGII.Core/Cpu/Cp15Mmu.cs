using System.Runtime.CompilerServices;
using EmuGII.Core.Memory;

namespace EmuGII.Core.Cpu;

/// <summary>
/// ARM926EJ-S CP15 System Control Coprocessor & ARMv5TEJ MMU.
/// Supports Section (1 MiB), Large (64 KiB), Small (4 KiB), and Fine/Tiny (1 KiB) pages,
/// Domain access checks, S/R ROM protection, FCSE PID, and a 4096-entry direct-mapped 1 KiB Fast-TLB.
/// </summary>
public sealed unsafe class Cp15Mmu
{
    private const int TlbEntries = 4096;
    private const uint TlbMask = TlbEntries - 1;

    public struct TlbEntry
    {
        public uint VPage;     // (vaddr >> 10) | ValidBit
        public uint PPageBase; // physical page base (aligned to 1 KiB)
        public byte* HostPtr;  // direct host ptr if RAM/ROM, null if MMIO
        public byte Perms;     // bit0=PrivR, bit1=PrivW, bit2=UserR, bit3=UserW
    }

    private const uint TlbValidBit = 0x8000_0000u;
    private const byte PermPrivR = 1 << 0;
    private const byte PermPrivW = 1 << 1;
    private const byte PermUserR = 1 << 2;
    private const byte PermUserW = 1 << 3;

    private readonly MemoryBus _bus;
    private readonly TlbEntry[] _tlb = new TlbEntry[TlbEntries];

    // CP15 registers
    public const uint MainId = 0x41069265u;     // ARM926EJ-S rev 5
    public const uint CacheType = 0x1D112152u;  // 16 KB I$, 16 KB D$, 32B line, 4-way
    public const uint TcmStatus = 0x00000000u;

    public uint Control { get; private set; }      // c1, c0, 0
    public uint Ttbr { get; private set; }         // c2, c0, 0
    public uint Dacr { get; private set; }         // c3, c0, 0
    public uint Dfsr { get; set; }                 // c5, c0, 0
    public uint Ifsr { get; set; }                 // c5, c0, 1
    public uint Far { get; set; }                  // c6, c0, 0
    public uint FcsePid { get; private set; }      // c13, c0, 0
    public uint ContextId { get; private set; }    // c13, c0, 1

    // Telemetry counters for ExistOS VM debugging
    public ulong TlbHits { get; private set; }
    public ulong TlbMisses { get; private set; }
    public ulong DataFaults { get; private set; }
    public ulong PrefetchFaults { get; private set; }

    public bool MmuEnabled => (Control & 1u) != 0;
    public bool AlignmentCheck => (Control & 2u) != 0;
    public bool HighVectors => (Control & (1u << 13)) != 0;
    public uint VectorBase => HighVectors ? 0xFFFF_0000u : 0x0000_0000u;

    public Action? OnWaitForInterrupt { get; set; }

    public Cp15Mmu(MemoryBus bus)
    {
        _bus = bus;
        _bus.Dflpt.MappingChanged += InvalidateTlbAll;
        Reset(highVectors: false);
    }

    public void Reset(bool highVectors)
    {
        // ARM926EJ-S CP15 c1 reset value: SBO bits [6:3]=0xF (0x78), V=bit13
        Control = 0x0005_0078u | (highVectors ? (1u << 13) : 0u);
        Ttbr = 0u;
        Dacr = 0u;
        Dfsr = 0u;
        Ifsr = 0u;
        Far = 0u;
        FcsePid = 0u;
        ContextId = 0u;
        TlbHits = 0;
        TlbMisses = 0;
        DataFaults = 0;
        PrefetchFaults = 0;
        InvalidateTlbAll();
    }

    public void InvalidateTlbAll()
    {
        Array.Clear(_tlb);
    }

    public void InvalidateTlbMva(uint mva)
    {
        uint vpage = mva >> 10;
        ref var e = ref _tlb[vpage & TlbMask];
        if (e.VPage == (vpage | TlbValidBit))
        {
            e.VPage = 0u;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private uint ApplyFcse(uint vaddr)
    {
        if (FcsePid != 0u && vaddr < 0x0200_0000u)
        {
            return vaddr | FcsePid;
        }
        return vaddr;
    }

    /// <summary>
    /// Fast translation path using the 1 KiB software TLB.
    /// Returns true on success (with paddr and optional hostPtr for RAM/ROM).
    /// Returns false on MMU fault (with fsr set).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Translate(uint vaddr, bool isWrite, bool isExec, bool isPriv,
                          out uint paddr, out byte* hostPtr, out uint fsr)
    {
        if (!MmuEnabled)
        {
            paddr = vaddr;
            hostPtr = _bus.GetDirectPagePointer(paddr, out bool w);
            if (isWrite && !w) hostPtr = null;
            fsr = 0u;
            return true;
        }

        uint mva = ApplyFcse(vaddr);
        uint vpage = mva >> 10;
        uint neededPerm = isPriv
            ? (isWrite ? PermPrivW : PermPrivR)
            : (isWrite ? PermUserW : PermUserR);

        ref var entry = ref _tlb[vpage & TlbMask];
        if (entry.VPage == (vpage | TlbValidBit) && (entry.Perms & neededPerm) != 0)
        {
            TlbHits++;
            paddr = entry.PPageBase | (mva & 0x3FFu);
            hostPtr = entry.HostPtr;
            fsr = 0u;
            return true;
        }

        return TranslateSlow(mva, vpage, isWrite, isExec, isPriv, out paddr, out hostPtr, out fsr);
    }

    private bool TranslateSlow(uint mva, uint vpage, bool isWrite, bool isExec, bool isPriv,
                               out uint paddr, out byte* hostPtr, out uint fsr)
    {
        TlbMisses++;
        uint l1Addr = (Ttbr & 0xFFFF_C000u) | ((mva >> 20) << 2);
        if (!_bus.TryReadPhys32(l1Addr, out uint l1Desc))
        {
            paddr = 0;
            hostPtr = null;
            fsr = ArmFsr.ExternalNonLinefetchSection;
            RecordFault(isExec);
            return false;
        }

        uint domain = (l1Desc >> 5) & 0xFu;
        uint domainPerm = (Dacr >> (int)(domain * 2u)) & 0x3u;
        uint l1Type = l1Desc & 0x3u;

        if (l1Type == 0u)
        {
            paddr = 0;
            hostPtr = null;
            fsr = (domain << 4) | ArmFsr.SectionTranslation;
            RecordFault(isExec);
            return false;
        }

        // Domain check for Section occurs before AP check.
        if (l1Type == 2u) // Section (1 MiB)
        {
            if (domainPerm == 0u || domainPerm == 2u)
            {
                paddr = 0;
                hostPtr = null;
                fsr = (domain << 4) | ArmFsr.SectionDomain;
                RecordFault(isExec);
                return false;
            }

            uint ap = (l1Desc >> 10) & 0x3u;
            byte perms = ComputePerms(domainPerm, ap);
            uint needed = isPriv ? (isWrite ? PermPrivW : PermPrivR) : (isWrite ? PermUserW : PermUserR);
            if ((perms & needed) == 0)
            {
                paddr = 0;
                hostPtr = null;
                fsr = (domain << 4) | ArmFsr.SectionPermission;
                RecordFault(isExec);
                return false;
            }

            uint physBase = (l1Desc & 0xFFF0_0000u) | (mva & 0x000F_FC00u);
            paddr = physBase | (mva & 0x3FFu);
            FillTlb(vpage, physBase, perms, out hostPtr);
            fsr = 0u;
            return true;
        }

        // Coarse (1) or Fine (3) page table
        if (domainPerm == 0u || domainPerm == 2u)
        {
            paddr = 0;
            hostPtr = null;
            fsr = (domain << 4) | ArmFsr.PageDomain;
            RecordFault(isExec);
            return false;
        }

        uint l2Addr;
        if (l1Type == 1u) // Coarse: 256 entries, 4 KiB each
        {
            l2Addr = (l1Desc & 0xFFFF_FC00u) | (((mva >> 12) & 0xFFu) << 2);
        }
        else // Fine: 1024 entries, 1 KiB each
        {
            l2Addr = (l1Desc & 0xFFFF_F000u) | (((mva >> 10) & 0x3FFu) << 2);
        }

        if (!_bus.TryReadPhys32(l2Addr, out uint l2Desc))
        {
            paddr = 0;
            hostPtr = null;
            fsr = (domain << 4) | ArmFsr.ExternalNonLinefetchSection;
            RecordFault(isExec);
            return false;
        }

        uint l2Type = l2Desc & 0x3u;
        uint pagePhysBase;
        uint pageAp;

        switch (l2Type)
        {
            case 0u: // Fault
                paddr = 0;
                hostPtr = null;
                fsr = (domain << 4) | ArmFsr.PageTranslation;
                RecordFault(isExec);
                return false;

            case 1u: // Large page (64 KiB)
            {
                uint subpage = (mva >> 14) & 0x3u;
                pageAp = (l2Desc >> (int)(4u + subpage * 2u)) & 0x3u;
                pagePhysBase = (l2Desc & 0xFFFF_0000u) | (mva & 0x0000_FC00u);
                break;
            }

            case 2u: // Small page (4 KiB)
            {
                uint subpage = (mva >> 10) & 0x3u;
                pageAp = (l2Desc >> (int)(4u + subpage * 2u)) & 0x3u;
                pagePhysBase = (l2Desc & 0xFFFF_F000u) | (mva & 0x0000_0C00u);
                break;
            }

            case 3u: // Tiny page (1 KiB) - valid only under Fine L1
            {
                if (l1Type != 3u)
                {
                    paddr = 0;
                    hostPtr = null;
                    fsr = (domain << 4) | ArmFsr.PageTranslation;
                    RecordFault(isExec);
                    return false;
                }
                pageAp = (l2Desc >> 4) & 0x3u;
                pagePhysBase = l2Desc & 0xFFFF_FC00u;
                break;
            }

            default:
                paddr = 0;
                hostPtr = null;
                fsr = (domain << 4) | ArmFsr.PageTranslation;
                RecordFault(isExec);
                return false;
        }

        byte pagePerms = ComputePerms(domainPerm, pageAp);
        uint req = isPriv ? (isWrite ? PermPrivW : PermPrivR) : (isWrite ? PermUserW : PermUserR);
        if ((pagePerms & req) == 0)
        {
            paddr = 0;
            hostPtr = null;
            fsr = (domain << 4) | ArmFsr.PagePermission;
            RecordFault(isExec);
            return false;
        }

        paddr = pagePhysBase | (mva & 0x3FFu);
        FillTlb(vpage, pagePhysBase, pagePerms, out hostPtr);
        fsr = 0u;
        return true;
    }

    private void RecordFault(bool isExec)
    {
        if (isExec) PrefetchFaults++;
        else DataFaults++;
    }

    private byte ComputePerms(uint domainPerm, uint ap)
    {
        if (domainPerm == 3u) // Manager: bypasses AP checks
        {
            return PermPrivR | PermPrivW | PermUserR | PermUserW;
        }

        // Client domain: check AP + CP15 c1 S(bit8)/R(bit9)
        switch (ap)
        {
            case 0u:
            {
                bool s = (Control & (1u << 8)) != 0;
                bool r = (Control & (1u << 9)) != 0;
                if (s && !r) return PermPrivR;
                if (!s && r) return PermPrivR | PermUserR;
                return 0;
            }
            case 1u:
                return PermPrivR | PermPrivW;
            case 2u:
                return PermPrivR | PermPrivW | PermUserR;
            case 3u:
                return PermPrivR | PermPrivW | PermUserR | PermUserW;
            default:
                return 0;
        }
    }

    private void FillTlb(uint vpage, uint physPageBase, byte perms, out byte* hostPtr)
    {
        hostPtr = _bus.GetDirectPagePointer(physPageBase, out bool hostWritable);
        if (hostPtr != null && !hostWritable)
        {
            // BootROM: allow direct reads, force writes through slow path (no-op)
            perms &= unchecked((byte)~(PermPrivW | PermUserW));
        }

        ref var e = ref _tlb[vpage & TlbMask];
        e.VPage = vpage | TlbValidBit;
        e.PPageBase = physPageBase;
        e.HostPtr = hostPtr;
        e.Perms = perms;
    }

    /// <summary>
    /// Side-effect-free translation for debugger / GDB / UI inspection.
    /// </summary>
    public bool TryTranslateDebug(uint vaddr, out uint paddr)
    {
        if (!MmuEnabled)
        {
            paddr = vaddr;
            return true;
        }
        uint mva = ApplyFcse(vaddr);
        uint l1Addr = (Ttbr & 0xFFFF_C000u) | ((mva >> 20) << 2);
        if (!_bus.TryReadPhys32(l1Addr, out uint l1)) { paddr = 0; return false; }
        switch (l1 & 3u)
        {
            case 2u:
                paddr = (l1 & 0xFFF0_0000u) | (mva & 0x000F_FFFFu);
                return true;
            case 1u:
            {
                uint l2Addr = (l1 & 0xFFFF_FC00u) | (((mva >> 12) & 0xFFu) << 2);
                if (!_bus.TryReadPhys32(l2Addr, out uint l2)) { paddr = 0; return false; }
                if ((l2 & 3u) == 1u) { paddr = (l2 & 0xFFFF_0000u) | (mva & 0xFFFFu); return true; }
                if ((l2 & 3u) == 2u) { paddr = (l2 & 0xFFFF_F000u) | (mva & 0xFFFu); return true; }
                paddr = 0; return false;
            }
            case 3u:
            {
                uint l2Addr = (l1 & 0xFFFF_F000u) | (((mva >> 10) & 0x3FFu) << 2);
                if (!_bus.TryReadPhys32(l2Addr, out uint l2)) { paddr = 0; return false; }
                if ((l2 & 3u) == 1u) { paddr = (l2 & 0xFFFF_0000u) | (mva & 0xFFFFu); return true; }
                if ((l2 & 3u) == 2u) { paddr = (l2 & 0xFFFF_F000u) | (mva & 0xFFFu); return true; }
                if ((l2 & 3u) == 3u) { paddr = (l2 & 0xFFFF_FC00u) | (mva & 0x3FFu); return true; }
                paddr = 0; return false;
            }
            default:
                paddr = 0; return false;
        }
    }

    public uint ReadCp15(uint crn, uint crm, uint op2)
    {
        return (crn, crm, op2) switch
        {
            (0, 0, 0) => MainId,
            (0, 0, 1) => CacheType,
            (0, 0, 2) => TcmStatus,
            (1, 0, 0) => Control,
            (2, 0, 0) => Ttbr,
            (3, 0, 0) => Dacr,
            (5, 0, 0) => Dfsr,
            (5, 0, 1) => Ifsr,
            (6, 0, 0) => Far,
            // ARM926EJ-S Test and Clean DCache / Test, Clean & Invalidate DCache -> sets Z=1 (bit 30)
            (7, 10, 3) => CpsrBits.Z,
            (7, 14, 3) => CpsrBits.Z,
            (13, 0, 0) => FcsePid,
            (13, 0, 1) => ContextId,
            _ => 0u,
        };
    }

    public void WriteCp15(uint crn, uint crm, uint op2, uint value)
    {
        switch (crn)
        {
            case 1 when crm == 0 && op2 == 0:
                // Preserve SBO [6:3] = 0xF, writable bits: M,A,C,B,S,R,I,V,RR,L4
                Control = (value & 0x0000_F387u) | 0x0005_0078u;
                InvalidateTlbAll();
                break;

            case 2 when crm == 0 && op2 == 0:
                Ttbr = value & 0xFFFF_C000u;
                InvalidateTlbAll();
                break;

            case 3 when crm == 0 && op2 == 0:
                Dacr = value;
                InvalidateTlbAll();
                break;

            case 5 when crm == 0 && op2 == 0:
                Dfsr = value;
                break;

            case 5 when crm == 0 && op2 == 1:
                Ifsr = value;
                break;

            case 6 when crm == 0 && op2 == 0:
                Far = value;
                break;

            case 7:
                // Cache maintenance (no simulated dirty cache) + WFI
                if (crm == 0 && op2 == 4)
                {
                    OnWaitForInterrupt?.Invoke();
                }
                break;

            case 8:
                // TLB maintenance
                if (op2 == 0)
                {
                    InvalidateTlbAll();
                }
                else if (op2 == 1)
                {
                    InvalidateTlbMva(value);
                }
                break;

            case 13 when crm == 0 && op2 == 0:
                FcsePid = value & 0xFE00_0000u;
                InvalidateTlbAll();
                break;

            case 13 when crm == 0 && op2 == 1:
                ContextId = value;
                break;
        }
    }
}
