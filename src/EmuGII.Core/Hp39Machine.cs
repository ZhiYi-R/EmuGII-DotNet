using EmuGII.Core.Cpu;
using EmuGII.Core.Devices;
using EmuGII.Core.Loader;
using EmuGII.Core.Memory;
using EmuGII.Core.Peripherals;

namespace EmuGII.Core;

public enum BootMode
{
    FastBootDirect,
    ColdBootRom,
}

/// <summary>
/// Full-machine HP 39gII (STMP3770 / ARM926EJ-S) Emulator SoC container.
/// Wires CPU, CP15/MMU, DFLPT, 512 KiB OCRAM, 64 KiB BootROM, all core peripherals,
/// virtual 128 MiB SLC NAND, ST7586S 256x127 4bpp LCD, and 5x10+ON keypad matrix.
/// </summary>
public sealed class Hp39Machine : IDisposable
{
    public const uint ExistOsSystemStartPage = 31u * 64u; // Block 31, Page 1984 (SystemConfig.h)
    public const uint ExistOsLoaderStartBlock = 22u;      // Block 22, Page 1408 (SystemConfig.h)

    public MemoryBus Bus { get; }
    public Arm926Cpu Cpu { get; }

    public IcollController Icoll { get; }
    public DigctlController Digctl { get; }
    public TimrotController Timrot { get; }
    public RtcController Rtc { get; }
    public ClkctrlController Clkctrl { get; }
    public PowerController Power { get; }
    public LradcController Lradc { get; }
    public UartDbgController UartDbg { get; }
    public PinctrlKeypadController Keypad { get; }
    public ApbhDmaController Apbh { get; }
    public ApbxDmaController Apbx { get; }
    public VirtualNandFlash Nand { get; }
    public Ecc8Controller Ecc8 { get; }
    public GpmiController Gpmi { get; }
    public St7586sDisplay Display { get; }
    public LcdifController Lcdif { get; }
    public UsbPhyController UsbPhy { get; }
    public UsbCtrlController UsbCtrl { get; }
    public OcotpController Ocotp { get; }
    public DcpController Dcp { get; }

    private double _virtualUs;
    private bool _poweredOff;
    private byte[]? _lastLoaderBytes;
    private BootMode _lastBootMode = BootMode.FastBootDirect;

    public ulong VirtualMicroseconds => (ulong)_virtualUs;
    public bool IsPoweredOff => _poweredOff;
    public BootMode CurrentBootMode => _lastBootMode;

    public event Action? MachinePoweredOff;
    public event Action? MachineReset;

    public Hp39Machine()
    {
        Bus = new MemoryBus();
        Cpu = new Arm926Cpu(Bus);

        Icoll = new IcollController
        {
            OnIrqLineChanged = asserted => Cpu.IrqLine = asserted,
            OnFiqLineChanged = asserted => Cpu.FiqLine = asserted,
        };
        Digctl = new DigctlController(Bus.Dflpt, () => (ulong)_virtualUs);
        Timrot = new TimrotController(Icoll);
        Rtc = new RtcController(Icoll, () => (ulong)_virtualUs);
        Clkctrl = new ClkctrlController();
        Power = new PowerController(Icoll);
        Lradc = new LradcController(Icoll, Power);
        UartDbg = new UartDbgController(Icoll);
        Keypad = new PinctrlKeypadController(Icoll);
        Apbh = new ApbhDmaController(Bus, Icoll);
        Apbx = new ApbxDmaController();
        Nand = new VirtualNandFlash();
        Ecc8 = new Ecc8Controller(Icoll);
        Gpmi = new GpmiController(Nand, Ecc8, Icoll);
        Display = new St7586sDisplay();
        Lcdif = new LcdifController(Display, Icoll);
        UsbPhy = new UsbPhyController();
        UsbCtrl = new UsbCtrlController();
        Ocotp = new OcotpController();
        Dcp = new DcpController(Bus, Icoll);

        // Wire APBH DMA channels
        Apbh.AttachClient(0, Lcdif);
        Apbh.AttachClient(4, Gpmi);

        // Register APBH slots (0x8000_0000 + slot * 0x4000)
        Bus.RegisterApbh(0x0, Icoll);
        Bus.RegisterApbh(0x1, Apbh);
        Bus.RegisterApbh(0x2, Ecc8);
        Bus.RegisterApbh(0x3, Gpmi);
        Bus.RegisterApbh(0x6, Keypad);
        Bus.RegisterApbh(0x7, Digctl);
        Bus.RegisterApbh(0x9, Apbx);
        Bus.RegisterApbh(0xA, Dcp);
        Bus.RegisterApbh(0xB, Ocotp);
        Bus.RegisterApbh(0xC, Lcdif);

        // Register APBX slots (0x8004_0000 + slot * 0x2000)
        Bus.RegisterApbx(0x00, Clkctrl);
        Bus.RegisterApbx(0x02, Power);
        Bus.RegisterApbx(0x08, Lradc);
        Bus.RegisterApbx(0x0E, Rtc);
        Bus.RegisterApbx(0x14, Timrot);
        Bus.RegisterApbx(0x18, UartDbg);
        Bus.RegisterApbx(0x1E, UsbPhy);

        // Register USBCTRL (0x8008_0000)
        Bus.RegisterUsbCtrl(UsbCtrl);

        Clkctrl.ChipResetRequested += HandleChipReset;
        Rtc.WatchdogResetRequested += HandleChipReset;
        Keypad.OnKeyChanged += pressed => Power.SetPswitch(pressed);
        Power.PowerOffRequested += () =>
        {
            _poweredOff = true;
            Cpu.Halted = true;
            MachinePoweredOff?.Invoke();
        };
    }

    private void HandleChipReset()
    {
        if (_lastBootMode == BootMode.ColdBootRom && Bus.IsBootRomLoaded)
        {
            BootCold();
        }
        else if (_lastLoaderBytes is not null)
        {
            BootFast(_lastLoaderBytes, existOsSys: null, preserveNand: true);
        }
        MachineReset?.Invoke();
    }

    public void LoadBootRom(ReadOnlySpan<byte> bootRom64K)
    {
        Bus.LoadBootRom(bootRom64K);
    }

    public void InstallExistOsSystemToNand(ReadOnlySpan<byte> existOsSys)
    {
        Nand.WriteImagePages(ExistOsSystemStartPage, existOsSys, writeStmpMeta: false);
    }

    /// <summary>
    /// Fast-Boot: loads OSLoader (rom.elf or OSLoader.sb) directly into physical OCRAM at 0x0000_0000
    /// and optionally installs ExistOS.sys into NAND Block 31 (Page 1984).
    /// </summary>
    public void BootFast(byte[] loaderElfOrSb, byte[]? existOsSys = null, bool preserveNand = false)
    {
        _lastLoaderBytes = loaderElfOrSb;
        _lastBootMode = BootMode.FastBootDirect;
        _poweredOff = false;
        _virtualUs = 0.0;

        Bus.ClearSram();
        Bus.Reset();
        Display.Reset();
        if (!preserveNand && existOsSys is not null)
        {
            InstallExistOsSystemToNand(existOsSys);
        }

        uint entry;
        if (FirmwareLoader.IsElf(loaderElfOrSb))
        {
            entry = FirmwareLoader.LoadElfToBus(loaderElfOrSb, Bus);
        }
        else if (FirmwareLoader.IsSbImage(loaderElfOrSb))
        {
            entry = FirmwareLoader.LoadSbToBus(loaderElfOrSb, Bus);
        }
        else
        {
            // Raw flat binary at 0x0000_0000
            Bus.DmaWriteBytes(0u, loaderElfOrSb);
            entry = 0u;
        }

        Cpu.Reset(highVectors: false, entryPc: entry);
    }

    /// <summary>
    /// Cold-Boot: boots from the real 64 KiB STMP3770 Mask BootROM at 0xFFFF_0000 (CP15 V=1).
    /// </summary>
    public void BootCold()
    {
        if (!Bus.IsBootRomLoaded)
        {
            throw new InvalidOperationException("BootROM has not been loaded. Call LoadBootRom() first.");
        }
        _lastBootMode = BootMode.ColdBootRom;
        _poweredOff = false;
        _virtualUs = 0.0;

        Bus.ClearSram();
        Bus.Reset();
        Display.Reset();
        Cpu.Reset(highVectors: true, entryPc: 0xFFFF_0000u);
    }

    /// <summary>
    /// Advances the emulated machine by approximately <paramref name="targetMicroseconds"/> of virtual time.
    /// Automatically fast-forwards through WFI idle periods up to the next timer interrupt.
    /// </summary>
    public ulong RunForMicroseconds(double targetMicroseconds)
    {
        if (_poweredOff) return 0;

        double remainingUs = targetMicroseconds;
        ulong totalSteps = 0;

        while (remainingUs > 0.0 && !_poweredOff)
        {
            if (Cpu.Halted && !Cpu.IrqLine && !Cpu.FiqLine)
            {
                // Time-warp across WFI idle straight to the next timer tick!
                double waitUs = Math.Min(remainingUs, Timrot.MicrosecondsUntilNextIrq(remainingUs));
                if (waitUs < 1.0) waitUs = Math.Min(remainingUs, 1.0);
                _virtualUs += waitUs;
                remainingUs -= waitUs;
                Timrot.AdvanceMicroseconds(waitUs);
                Rtc.AdvanceMicroseconds(waitUs);
                continue;
            }

            // Execute a small burst of instructions (~25 us worth, calibrated to nominal ~48 MIPS effective IPC)
            double sliceUs = Math.Min(remainingUs, 25.0);
            uint mhz = Math.Clamp(Clkctrl.CpuFrequencyMhz, 24u, 432u);
            // Effective instructions per us (~0.5 IPC on ARM926EJ-S)
            int budget = Math.Max(64, (int)(sliceUs * Math.Max(12.0, mhz * 0.45)));
            int ran = Cpu.RunSteps(budget);
            totalSteps += (ulong)ran;

            double elapsedUs = ran < budget
                ? sliceUs * ((double)Math.Max(1, ran) / budget)
                : sliceUs;

            _virtualUs += elapsedUs;
            remainingUs -= elapsedUs;
            Timrot.AdvanceMicroseconds(elapsedUs);
            Rtc.AdvanceMicroseconds(elapsedUs);
        }

        return totalSteps;
    }

    public void Dispose()
    {
        Bus.Dispose();
    }
}
