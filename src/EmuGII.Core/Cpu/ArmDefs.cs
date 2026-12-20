namespace EmuGII.Core.Cpu;

public enum ArmMode : uint
{
    User = 0x10,
    Fiq = 0x11,
    Irq = 0x12,
    Supervisor = 0x13,
    Abort = 0x17,
    Undefined = 0x1B,
    System = 0x1F,
}

public static class CpsrBits
{
    public const uint N = 1u << 31;
    public const uint Z = 1u << 30;
    public const uint C = 1u << 29;
    public const uint V = 1u << 28;
    public const uint Q = 1u << 27;
    public const uint NzcvMask = N | Z | C | V;
    public const uint FlagsMask = N | Z | C | V | Q;

    public const uint I = 1u << 7;
    public const uint F = 1u << 6;
    public const uint T = 1u << 5;
    public const uint ModeMask = 0x1Fu;
}

public static class ArmVector
{
    public const uint Reset = 0x00u;
    public const uint Undefined = 0x04u;
    public const uint Swi = 0x08u;
    public const uint PrefetchAbort = 0x0Cu;
    public const uint DataAbort = 0x10u;
    public const uint Irq = 0x18u;
    public const uint Fiq = 0x1Cu;
}

public static class ArmFsr
{
    public const uint Alignment = 0x01u;
    public const uint SectionTranslation = 0x05u;
    public const uint PageTranslation = 0x07u;
    public const uint ExternalNonLinefetchSection = 0x08u;
    public const uint SectionDomain = 0x09u;
    public const uint PageDomain = 0x0Bu;
    public const uint SectionPermission = 0x0Du;
    public const uint PagePermission = 0x0Fu;
}
