using System.Diagnostics;
using EmuGII.Core;
using EmuGII.Core.Devices;
using EmuGII.Core.Peripherals;

string? loaderPath = null;
string? sysPath = null;
string? bootRomPath = null;
string? nandPath = null;
string? pgmOut = null;
double runMs = 3000.0;
bool traceUnmapped = false;
var scriptedKeys = new List<(double AtMs, Hp39Key Key, double HoldMs)>();

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--loader" when i + 1 < args.Length: loaderPath = args[++i]; break;
        case "--sys" when i + 1 < args.Length: sysPath = args[++i]; break;
        case "--bootrom" when i + 1 < args.Length: bootRomPath = args[++i]; break;
        case "--nand" when i + 1 < args.Length: nandPath = args[++i]; break;
        case "--ms" when i + 1 < args.Length: runMs = double.Parse(args[++i]); break;
        case "--pgm" when i + 1 < args.Length: pgmOut = args[++i]; break;
        case "--trace-mmio": traceUnmapped = true; break;
        case "--key" when i + 3 < args.Length:
            scriptedKeys.Add((double.Parse(args[++i]), Enum.Parse<Hp39Key>(args[++i], ignoreCase: true), double.Parse(args[++i])));
            break;
        case "-h":
        case "--help":
            Console.WriteLine("EmuGII.Cli — Headless HP 39gII (STMP3770) Emulator Runner");
            Console.WriteLine("  --loader <rom.elf|OSLoader.sb>  Fast-boot loader image");
            Console.WriteLine("  --sys <ExistOS.sys>             Install ExistOS.sys to NAND block 31 (page 1984)");
            Console.WriteLine("  --bootrom <stmp3770ROM.bin>     Cold-boot from 64 KiB Mask BootROM");
            Console.WriteLine("  --nand <file.nand>              Load/save virtual NAND image");
            Console.WriteLine("  --ms <virtual_ms>               Virtual time to run (default 3000)");
            Console.WriteLine("  --key <at_ms> <KeyName> <hold>  Schedule key press");
            Console.WriteLine("  --pgm <out.pgm>                 Save 256x127 grayscale LCD snapshot as PGM");
            Console.WriteLine("  --trace-mmio                    Log unmapped MMIO accesses");
            return 0;
    }
}

using var machine = new Hp39Machine();
machine.UartDbg.CharTransmitted += b => Console.Write((char)b);

if (traceUnmapped)
{
    var seen = new HashSet<uint>();
    machine.Bus.UnmappedMmioHook = (addr, isWrite, val) =>
    {
        if (seen.Add(addr | (isWrite ? 1u : 0u)))
        {
            Console.Error.WriteLine($"[UNMAPPED MMIO] {(isWrite ? "W" : "R")} 0x{addr:X8} val=0x{val:X8} PC=0x{machine.Cpu.Pc:X8}");
        }
    };
}

machine.Cpu.OnUndefinedInstruction = (pc, insn) =>
{
    Console.Error.WriteLine($"[UND] PC=0x{pc:X8} insn=0x{insn:X8} CPSR=0x{machine.Cpu.Cpsr:X8}");
};

if (nandPath is not null && File.Exists(nandPath))
{
    machine.Nand.LoadFromFile(nandPath);
}

if (bootRomPath is not null)
{
    machine.LoadBootRom(File.ReadAllBytes(bootRomPath));
    if (loaderPath is not null)
    {
        byte[] rawLoader = File.ReadAllBytes(loaderPath);
        byte[] sbBytes = EmuGII.Core.Loader.FirmwareLoader.IsElf(rawLoader)
            ? EmuGII.Core.Loader.FirmwareLoader.BuildUnencryptedSbFromElf(rawLoader)
            : rawLoader;
        uint loaderPages = (uint)((sbBytes.Length + VirtualNandFlash.PageDataSize - 1) / VirtualNandFlash.PageDataSize);
        machine.Nand.FormatStmpBootBlocks(Hp39Machine.ExistOsLoaderStartBlock, loaderPages);
        machine.Nand.WriteImagePages(Hp39Machine.ExistOsLoaderStartBlock * VirtualNandFlash.PagesPerBlock, sbBytes, writeStmpMeta: true);
    }
    if (sysPath is not null)
    {
        machine.InstallExistOsSystemToNand(File.ReadAllBytes(sysPath));
    }
    machine.BootCold();
}
else if (loaderPath is not null)
{
    byte[] loaderBytes = File.ReadAllBytes(loaderPath);
    byte[]? sysBytes = sysPath is not null ? File.ReadAllBytes(sysPath) : null;
    machine.BootFast(loaderBytes, sysBytes);
}
else
{
    Console.Error.WriteLine("Specify --loader <rom.elf|OSLoader.sb> or --bootrom <stmp3770ROM.bin>. Use --help for options.");
    return 1;
}

var sw = Stopwatch.StartNew();
double elapsedMs = 0.0;
const double sliceMs = 5.0;
while (elapsedMs < runMs && !machine.IsPoweredOff)
{
    foreach (var (atMs, key, holdMs) in scriptedKeys)
    {
        bool shouldBeDown = elapsedMs >= atMs && elapsedMs < (atMs + holdMs);
        if (machine.Keypad.IsKeyDown(key) != shouldBeDown)
        {
            machine.Keypad.SetKey(key, shouldBeDown);
        }
    }

    double stepMs = Math.Min(sliceMs, runMs - elapsedMs);
    machine.RunForMicroseconds(stepMs * 1000.0);
    elapsedMs += stepMs;
}
sw.Stop();

Console.Error.WriteLine();
Console.Error.WriteLine($"=== EmuGII Summary ({sw.ElapsedMilliseconds} ms wall for {elapsedMs:F1} ms virtual) ===");
Console.Error.WriteLine($"PC=0x{machine.Cpu.Pc:X8} CPSR=0x{machine.Cpu.Cpsr:X8} Mode={machine.Cpu.Mode} Thumb={machine.Cpu.IsThumb} Halted={machine.Cpu.Halted}");
Console.Error.WriteLine($"Instructions={machine.Cpu.InstructionsExecuted:N0} ({machine.Cpu.InstructionsExecuted / Math.Max(0.001, sw.Elapsed.TotalSeconds) / 1e6:F1} MIPS) IRQs={machine.Cpu.IrqCount:N0} SWIs={machine.Cpu.SwiCount:N0}");
Console.Error.WriteLine($"MMU={machine.Cpu.Mmu.MmuEnabled} DataAbort={machine.Cpu.DataAbortCount:N0} PrefetchAbort={machine.Cpu.PrefetchAbortCount:N0} TLB={machine.Cpu.Mmu.TlbHits:N0}/{machine.Cpu.Mmu.TlbMisses:N0}");
Console.Error.WriteLine($"CPU={machine.Clkctrl.CpuFrequencyMhz} MHz VDDD={machine.Power.VdddTargetMv} mV NAND(Read/Write/Erase)={machine.Nand.ReadPageCount}/{machine.Nand.WritePageCount}/{machine.Nand.EraseBlockCount}");
Console.Error.WriteLine($"LCD On={machine.Display.DisplayOn} Inverted={machine.Display.Inverted} Contrast={machine.Display.Contrast} Frames={machine.Display.FrameRevision} Annunciators={machine.Display.Annunciators}");

if (pgmOut is not null)
{
    byte[] fb = new byte[St7586sDisplay.ScreenWidth * St7586sDisplay.ScreenHeight];
    machine.Display.CopyFramebufferGrayscale(fb);
    using var fs = File.Create(pgmOut);
    byte[] header = System.Text.Encoding.ASCII.GetBytes($"P5\n{St7586sDisplay.ScreenWidth} {St7586sDisplay.ScreenHeight}\n255\n");
    fs.Write(header);
    fs.Write(fb);
    Console.Error.WriteLine($"Saved LCD snapshot to {pgmOut}");
}

if (nandPath is not null)
{
    machine.Nand.SaveToFile(nandPath);
}

return 0;
