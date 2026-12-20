using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using EmuGII.Core;
using EmuGII.Core.Cpu;
using EmuGII.Core.Debug;
using EmuGII.Core.Devices;
using EmuGII.Core.Loader;
using EmuGII.Core.Memory;
using EmuGII.Core.Peripherals;

namespace EmuGII.App;

public enum LcdTheme
{
    ClassicOliveStn,
    CoolSilver,
    PaperWhite,
}

public readonly record struct DflptSlotInfo(int Slot, uint Segment, uint RawValue, string Summary);

public sealed class TelemetrySnapshot
{
    public bool IsRunning { get; init; }
    public bool IsPoweredOff { get; init; }
    public bool IsHalted { get; init; }
    public BootMode BootMode { get; init; }
    public uint Pc { get; init; }
    public uint Cpsr { get; init; }
    public ArmMode CpuMode { get; init; }
    public bool IsThumb { get; init; }
    public uint[] Regs { get; init; } = new uint[16];
    public uint CpuFreqMhz { get; init; }
    public double Mips { get; init; }
    public ulong InstructionsExecuted { get; init; }
    public ulong IrqCount { get; init; }
    public ulong SwiCount { get; init; }
    public ulong VirtualUs { get; init; }
    public bool MmuEnabled { get; init; }
    public ulong DataAbortCount { get; init; }
    public ulong PrefetchAbortCount { get; init; }
    public ulong TlbHits { get; init; }
    public ulong TlbMisses { get; init; }
    public DflptSlotInfo[] DflptSlots { get; init; } = [];
    public uint Pte2048 { get; init; }
    public ulong NandReads { get; init; }
    public ulong NandWrites { get; init; }
    public ulong NandErases { get; init; }
    public uint VdddTargetMv { get; init; }
    public uint BatteryMv { get; init; }
    public uint BattBrownoutMv { get; init; }
    public double DieTempC { get; init; }
    public bool Usb5vConnected { get; init; }
    public bool LcdOn { get; init; }
    public bool LcdInverted { get; init; }
    public byte LcdContrast { get; init; }
    public long LcdFrames { get; init; }
    public Hp39Annunciators Annunciators { get; init; }
    public bool GdbListening { get; init; }
    public bool GdbConnected { get; init; }
    public int GdbPort { get; init; }
}

/// <summary>
/// Thread-safe emulation host managing Hp39Machine, background execution loop,
/// UART log buffering, GDB RSP server, and firmware path auto-detection.
/// </summary>
public sealed class EmulatorSession : IDisposable
{
    private readonly object _machineLock = new();
    private readonly ConcurrentQueue<char> _uartQueue = new();
    private readonly Thread _emuThread;
    private volatile bool _disposed;
    private volatile bool _running;
    private volatile bool _maxSpeed;

    private ulong _lastSampleInsns;
    private long _lastSampleTicks;
    private double _currentMips;

    public Hp39Machine Machine { get; }
    public GdbRspServer Gdb { get; }

    public string LoaderPath { get; set; } = "";
    public string SystemPath { get; set; } = "";
    public string BootRomPath { get; set; } = "";
    public string NandPath { get; set; } = "";

    public bool IsRunning => _running && !Gdb.IsPausedByDebugger && !Machine.IsPoweredOff;
    public bool IsPoweredOff => Machine.IsPoweredOff;
    public bool MaxSpeed
    {
        get => _maxSpeed;
        set => _maxSpeed = value;
    }

    public EmulatorSession()
    {
        Machine = new Hp39Machine();
        Gdb = new GdbRspServer(Machine, _machineLock);

        Machine.UartDbg.CharTransmitted += b =>
        {
            char c = (char)b;
            if (c == '\r') return;
            _uartQueue.Enqueue(c);
        };

        AutoDetectDefaultPaths();

        _lastSampleTicks = Stopwatch.GetTimestamp();
        _emuThread = new Thread(EmulationLoop)
        {
            IsBackground = true,
            Name = "EmuGII-Core",
            Priority = ThreadPriority.AboveNormal,
        };
        _emuThread.Start();
    }

    private void AutoDetectDefaultPaths()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] loaderCandidates =
        [
            Path.Combine(home, "Workspace/OpenSource/ExistOS-For-HP39GII/build/Bootloader/rom.elf"),
            Path.Combine(home, "Workspace/OpenSource/ExistOS-For-HP39GII/build/OSLoader.sb"),
            Path.GetFullPath("../ExistOS-For-HP39GII/build/Bootloader/rom.elf"),
        ];
        foreach (string p in loaderCandidates)
        {
            if (File.Exists(p)) { LoaderPath = p; break; }
        }

        string[] sysCandidates =
        [
            Path.Combine(home, "Workspace/OpenSource/ExistOS-For-HP39GII/build/System/ExistOS.sys"),
            Path.GetFullPath("../ExistOS-For-HP39GII/build/System/ExistOS.sys"),
        ];
        foreach (string p in sysCandidates)
        {
            if (File.Exists(p)) { SystemPath = p; break; }
        }

        string[] romCandidates =
        [
            Path.Combine(home, "Downloads/Dump/stmp3770ROM.bin"),
            Path.Combine(home, "Downloads/Dump/maskrom64K"),
        ];
        foreach (string p in romCandidates)
        {
            if (File.Exists(p)) { BootRomPath = p; break; }
        }
    }

    public void BootFast(bool preserveNand = false)
    {
        if (string.IsNullOrWhiteSpace(LoaderPath) || !File.Exists(LoaderPath))
        {
            throw new FileNotFoundException("未找到 Bootloader 文件 (rom.elf 或 OSLoader.sb)。请先选择路径。");
        }

        byte[] loaderBytes = File.ReadAllBytes(LoaderPath);
        byte[]? sysBytes = (!string.IsNullOrWhiteSpace(SystemPath) && File.Exists(SystemPath))
            ? File.ReadAllBytes(SystemPath)
            : null;

        lock (_machineLock)
        {
            Gdb.IsPausedByDebugger = false;
            Machine.Keypad.ReleaseAllKeys();
            Machine.BootFast(loaderBytes, sysBytes, preserveNand);
            _lastSampleInsns = 0;
            _lastSampleTicks = Stopwatch.GetTimestamp();
            _running = true;
        }
        AppendSystemLog($"[EmuGII] 快速启动: {Path.GetFileName(LoaderPath)}" +
                        (sysBytes is not null ? $" + {Path.GetFileName(SystemPath)} ({sysBytes.Length / 1024} KiB)" : "") + "\n");
    }

    public void BootCold(bool writeLoaderToNand = true)
    {
        if (string.IsNullOrWhiteSpace(BootRomPath) || !File.Exists(BootRomPath))
        {
            throw new FileNotFoundException("未找到 64 KiB Mask BootROM 文件 (stmp3770ROM.bin)。请先选择路径。");
        }

        byte[] romBytes = File.ReadAllBytes(BootRomPath);
        byte[]? loaderBytes = (writeLoaderToNand && !string.IsNullOrWhiteSpace(LoaderPath) && File.Exists(LoaderPath))
            ? File.ReadAllBytes(LoaderPath)
            : null;
        byte[]? sysBytes = (!string.IsNullOrWhiteSpace(SystemPath) && File.Exists(SystemPath))
            ? File.ReadAllBytes(SystemPath)
            : null;

        lock (_machineLock)
        {
            Gdb.IsPausedByDebugger = false;
            Machine.Keypad.ReleaseAllKeys();
            Machine.LoadBootRom(romBytes);

            if (loaderBytes is not null)
            {
                byte[] sbBytes = FirmwareLoader.IsElf(loaderBytes)
                    ? FirmwareLoader.BuildUnencryptedSbFromElf(loaderBytes)
                    : loaderBytes;
                uint loaderPages = (uint)((sbBytes.Length + VirtualNandFlash.PageDataSize - 1) / VirtualNandFlash.PageDataSize);
                Machine.Nand.FormatStmpBootBlocks(Hp39Machine.ExistOsLoaderStartBlock, loaderPages);
                Machine.Nand.WriteImagePages(Hp39Machine.ExistOsLoaderStartBlock * VirtualNandFlash.PagesPerBlock, sbBytes, writeStmpMeta: true);
            }
            if (sysBytes is not null)
            {
                Machine.InstallExistOsSystemToNand(sysBytes);
            }

            Machine.BootCold();
            _lastSampleInsns = 0;
            _lastSampleTicks = Stopwatch.GetTimestamp();
            _running = true;
        }
        AppendSystemLog($"[EmuGII] 真实 BootROM 冷启动: {Path.GetFileName(BootRomPath)} (PC=0xFFFF0000)\n");
    }

    public void ToggleRunPause()
    {
        lock (_machineLock)
        {
            if (Machine.IsPoweredOff)
            {
                // Wake back up via soft reset if powered off
                if (Machine.CurrentBootMode == BootMode.ColdBootRom && Machine.Bus.IsBootRomLoaded)
                    Machine.BootCold();
                else if (File.Exists(LoaderPath))
                    BootFast(preserveNand: true);
                return;
            }
            Gdb.IsPausedByDebugger = false;
            _running = !_running;
        }
    }

    public void Pause()
    {
        _running = false;
    }

    public void StepSingle()
    {
        lock (_machineLock)
        {
            _running = false;
            if (!Machine.IsPoweredOff)
            {
                Machine.Cpu.Step();
                Machine.Timrot.AdvanceMicroseconds(1.0);
            }
        }
    }

    public void ResetPreserveNand()
    {
        if (Machine.CurrentBootMode == BootMode.ColdBootRom && Machine.Bus.IsBootRomLoaded)
        {
            BootCold(writeLoaderToNand: false);
        }
        else if (File.Exists(LoaderPath))
        {
            BootFast(preserveNand: true);
        }
    }

    public void ClearVirtualNand()
    {
        lock (_machineLock)
        {
            Machine.Nand.EraseAll();
        }
        AppendSystemLog("[EmuGII] 虚拟 NAND Flash (128 MiB) 已全部擦除为 0xFF。\n");
    }

    public void LoadNandImage(string path)
    {
        lock (_machineLock)
        {
            Machine.Nand.LoadFromFile(path);
            NandPath = path;
        }
        AppendSystemLog($"[EmuGII] 已载入虚拟 NAND 镜像: {path}\n");
    }

    public void SaveNandImage(string path)
    {
        lock (_machineLock)
        {
            Machine.Nand.SaveToFile(path);
            NandPath = path;
        }
        AppendSystemLog($"[EmuGII] 已保存虚拟 NAND 镜像: {path}\n");
    }

    public void SetKey(Hp39Key key, bool pressed)
    {
        Machine.Keypad.SetKey(key, pressed);
    }

    public void SetBatteryMv(uint mv)
    {
        lock (_machineLock)
        {
            Machine.Power.BatteryVoltageMv = mv;
        }
    }

    public void SetDieTemperatureC(double tempC)
    {
        lock (_machineLock)
        {
            Machine.Lradc.DieTemperatureC = Math.Clamp(tempC, -10.0, 110.0);
        }
    }

    public void SendUartText(string text)
    {
        foreach (byte b in Encoding.UTF8.GetBytes(text))
        {
            Machine.UartDbg.EnqueueRx(b);
        }
    }

    public void SetUsb5v(bool connected)
    {
        lock (_machineLock)
        {
            Machine.Power.Usb5vConnected = connected;
        }
    }

    public void InjectBrownout(int irq, string label)
    {
        lock (_machineLock)
        {
            Machine.Power.InjectBrownout(irq);
        }
        AppendSystemLog($"[FAULT] 已注入掉电中断: {label} (IRQ #{irq})\n");
    }

    public bool ToggleGdbServer(int port = 1234)
    {
        if (Gdb.IsListening)
        {
            Gdb.Stop();
            AppendSystemLog("[GDB] 已停止 GDB 远程调试服务器。\n");
            return false;
        }

        Gdb.Start(port);
        AppendSystemLog($"[GDB] 正在监听 127.0.0.1:{port} — 可执行: arm-none-eabi-gdb -ex \"target remote :{port}\"\n");
        return true;
    }

    public string DrainUartText()
    {
        if (_uartQueue.IsEmpty) return string.Empty;
        var sb = new StringBuilder();
        int count = 0;
        while (count++ < 8192 && _uartQueue.TryDequeue(out char c))
        {
            sb.Append(c);
        }
        return sb.ToString();
    }

    private void AppendSystemLog(string line)
    {
        foreach (char c in line) _uartQueue.Enqueue(c);
    }

    public bool CopyFramebufferIfChanged(ref long lastRevision, Span<byte> destGrayscale)
    {
        long rev = Machine.Display.FrameRevision;
        if (rev == lastRevision) return false;
        lastRevision = rev;
        Machine.Display.CopyFramebufferGrayscale(destGrayscale);
        return true;
    }

    public TelemetrySnapshot CaptureTelemetry()
    {
        lock (_machineLock)
        {
            long now = Stopwatch.GetTimestamp();
            double dt = (now - _lastSampleTicks) / (double)Stopwatch.Frequency;
            if (dt >= 0.25)
            {
                ulong curInsns = Machine.Cpu.InstructionsExecuted;
                ulong delta = curInsns >= _lastSampleInsns ? curInsns - _lastSampleInsns : 0;
                _currentMips = delta / dt / 1_000_000.0;
                _lastSampleInsns = curInsns;
                _lastSampleTicks = now;
            }

            uint[] regs = new uint[16];
            for (int i = 0; i < 16; i++) regs[i] = Machine.Cpu.GetReg(i);

            var dflpt = Machine.Bus.Dflpt;
            var slots = new DflptSlotInfo[8];
            for (int i = 0; i < 8; i++)
            {
                uint seg = dflpt.GetMpteLoc(i);
                uint val = dflpt.GetMpteValue(i);
                string kind = (val & 3u) switch
                {
                    0u => "Fault (未映射)",
                    1u => $"Coarse L2 @ 0x{val & 0xFFFF_FC00u:X8}",
                    2u => $"1MB Sec -> 0x{val & 0xFFF0_0000u:X8}",
                    3u => $"Fine L2 @ 0x{val & 0xFFFF_F000u:X8}",
                    _ => "",
                };
                slots[i] = new DflptSlotInfo(i, seg, val, kind);
            }

            return new TelemetrySnapshot
            {
                IsRunning = IsRunning,
                IsPoweredOff = Machine.IsPoweredOff,
                IsHalted = Machine.Cpu.Halted,
                BootMode = Machine.CurrentBootMode,
                Pc = Machine.Cpu.Pc,
                Cpsr = Machine.Cpu.Cpsr,
                CpuMode = Machine.Cpu.Mode,
                IsThumb = Machine.Cpu.IsThumb,
                Regs = regs,
                CpuFreqMhz = Machine.Clkctrl.CpuFrequencyMhz,
                Mips = _currentMips,
                InstructionsExecuted = Machine.Cpu.InstructionsExecuted,
                IrqCount = Machine.Cpu.IrqCount,
                SwiCount = Machine.Cpu.SwiCount,
                VirtualUs = Machine.VirtualMicroseconds,
                MmuEnabled = Machine.Cpu.Mmu.MmuEnabled,
                DataAbortCount = Machine.Cpu.DataAbortCount,
                PrefetchAbortCount = Machine.Cpu.PrefetchAbortCount,
                TlbHits = Machine.Cpu.Mmu.TlbHits,
                TlbMisses = Machine.Cpu.Mmu.TlbMisses,
                DflptSlots = slots,
                Pte2048 = dflpt.Pte2048,
                NandReads = Machine.Nand.ReadPageCount,
                NandWrites = Machine.Nand.WritePageCount,
                NandErases = Machine.Nand.EraseBlockCount,
                VdddTargetMv = Machine.Power.VdddTargetMv,
                BatteryMv = Machine.Power.BatteryVoltageMv,
                BattBrownoutMv = Machine.Power.BattBrownoutThresholdMv,
                DieTempC = Machine.Lradc.DieTemperatureC,
                Usb5vConnected = Machine.Power.Usb5vConnected,
                LcdOn = Machine.Display.DisplayOn,
                LcdInverted = Machine.Display.Inverted,
                LcdContrast = Machine.Display.Contrast,
                LcdFrames = Machine.Display.FrameRevision,
                Annunciators = Machine.Display.Annunciators,
                GdbListening = Gdb.IsListening,
                GdbConnected = Gdb.IsClientConnected,
                GdbPort = Gdb.Port,
            };
        }
    }

    private void EmulationLoop()
    {
        var sw = Stopwatch.StartNew();
        double lastWallMs = sw.Elapsed.TotalMilliseconds;

        while (!_disposed)
        {
            if (!_running || Gdb.IsPausedByDebugger || Machine.IsPoweredOff)
            {
                Thread.Sleep(10);
                lastWallMs = sw.Elapsed.TotalMilliseconds;
                continue;
            }

            double nowMs = sw.Elapsed.TotalMilliseconds;
            double dtMs = nowMs - lastWallMs;
            lastWallMs = nowMs;

            double virtualUsToRun;
            if (_maxSpeed)
            {
                virtualUsToRun = 8000.0; // 8 ms virtual bursts at full throttle
            }
            else
            {
                // Cap catch-up slice at 30 ms to prevent spiral-of-death after window drags
                double clampedMs = Math.Clamp(dtMs, 1.0, 30.0);
                virtualUsToRun = clampedMs * 1000.0;
            }

            lock (_machineLock)
            {
                if (_running && !Gdb.IsPausedByDebugger && !Machine.IsPoweredOff)
                {
                    Machine.RunForMicroseconds(virtualUsToRun);
                }
            }

            if (!_maxSpeed)
            {
                double spent = sw.Elapsed.TotalMilliseconds - nowMs;
                int sleepMs = (int)(4.0 - spent);
                if (sleepMs >= 1) Thread.Sleep(sleepMs);
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _running = false;
        Gdb.Dispose();
        if (_emuThread.IsAlive) _emuThread.Join(500);
        Machine.Dispose();
    }
}
