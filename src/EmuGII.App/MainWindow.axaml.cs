using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using EmuGII.App.Controls;
using EmuGII.App.Windows;
using EmuGII.Core.Devices;
using EmuGII.Core.Peripherals;

namespace EmuGII.App;

public partial class MainWindow : Window
{
    private readonly EmulatorSession _session;
    private readonly byte[] _grayBuffer = new byte[St7586sDisplay.ScreenWidth * St7586sDisplay.ScreenHeight];
    private readonly DispatcherTimer _uiTimer;

    private UartWindow? _uartWindow;
    private InspectorWindow? _inspectorWindow;
    private PowerFaultWindow? _powerWindow;
    private bool _isClosingApp;

    private long _lastLcdRevision = -1;
    private int _telemetryTick;
    private bool _forceLcdRedraw = true;
    private string _lastRunPauseHeader = "";
    private string _lastStatusRight = "";

    public MainWindow()
    {
        InitializeComponent();
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Strong);

        _session = new EmulatorSession();
        Faceplate.KeyStateChanged += (key, down) => _session.SetKey(key, down);

        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Normal, OnUiTimerTick);
        _uiTimer.Start();

        Opened += (_, _) => TryAutoBootOnStartup();
        Closing += (_, _) =>
        {
            _isClosingApp = true;
            _uiTimer.Stop();
            _uartWindow?.Close();
            _inspectorWindow?.Close();
            _powerWindow?.Close();
            _session.Dispose();
        };
    }

    private void TryAutoBootOnStartup()
    {
        if (!string.IsNullOrWhiteSpace(_session.LoaderPath) && File.Exists(_session.LoaderPath))
        {
            try
            {
                _session.BootFast();
                TxtStatusLeft.Text = "ExistOS 已启动";
            }
            catch (Exception ex)
            {
                TxtStatusLeft.Text = $"启动失败: {ex.Message}";
            }
        }
        else
        {
            TxtStatusLeft.Text = "请配置固件路径 (文件 -> 固件与路径配置)";
        }
    }

    private void OnUiTimerTick(object? sender, EventArgs e)
    {
        // 1. Drain UART stream into detachable UART console (even when hidden so boot logs are never lost)
        string uartChunk = _session.DrainUartText();
        if (uartChunk.Length > 0)
        {
            EnsureUartWindow().AppendChunk(uartChunk);
        }

        // 2. Blit LCD only when ST7586S framebuffer revision increments
        bool changed = _session.CopyFramebufferIfChanged(ref _lastLcdRevision, _grayBuffer);
        if (changed || _forceLcdRedraw)
        {
            _forceLcdRedraw = false;
            var disp = _session.Machine.Display;
            Faceplate.UpdateDisplay(_grayBuffer, disp.Annunciators, disp.DisplayOn && !_session.IsPoweredOff, disp.Contrast);
        }

        // 3. Refresh status bar & open tool windows at ~10 Hz
        if (++_telemetryTick >= 6)
        {
            _telemetryTick = 0;
            var t = _session.CaptureTelemetry();
            string nextHeader = t.IsPoweredOff ? "开机" : (t.IsRunning ? "暂停" : "继续");
            if (nextHeader != _lastRunPauseHeader)
            {
                _lastRunPauseHeader = nextHeader;
                MenuRunPause.Header = nextHeader;
            }
            string tag = t.IsPoweredOff ? "OFF" : (t.IsHalted ? "WFI" : (t.IsRunning ? "RUN" : "PAU"));
            string gdbTag = t.GdbListening ? (t.GdbConnected ? " GDB*" : " GDB") : "";
            string nextStatus = $"{tag} {t.CpuFreqMhz,3} MHz {t.Mips,5:F1} MIPS MMU {(t.MmuEnabled ? "ON " : "OFF")}{gdbTag}";
            if (nextStatus != _lastStatusRight)
            {
                _lastStatusRight = nextStatus;
                TxtStatusRight.Text = nextStatus;
            }

            _inspectorWindow?.Refresh(t);
            _powerWindow?.Refresh(t);
        }
    }

    // -------------------------------------------------------------------------
    // Detachable Tool Windows
    // -------------------------------------------------------------------------

    private UartWindow EnsureUartWindow()
    {
        if (_uartWindow is null)
        {
            _uartWindow = new UartWindow(_session);
            _uartWindow.Closing += (_, e) =>
            {
                if (!_isClosingApp) { e.Cancel = true; _uartWindow.Hide(); }
            };
        }
        return _uartWindow;
    }

    private void OnOpenUartClick(object? sender, RoutedEventArgs e)
    {
        var w = EnsureUartWindow();
        if (!w.IsVisible) w.Show(this);
        w.SyncFullBufferOnShow();
        w.Activate();
    }

    private void OnOpenInspectorClick(object? sender, RoutedEventArgs e)
    {
        if (_inspectorWindow is null)
        {
            _inspectorWindow = new InspectorWindow(_session);
            _inspectorWindow.Closing += (_, ev) =>
            {
                if (!_isClosingApp) { ev.Cancel = true; _inspectorWindow.Hide(); }
            };
        }
        if (!_inspectorWindow.IsVisible) _inspectorWindow.Show(this);
        _inspectorWindow.Refresh(_session.CaptureTelemetry());
        _inspectorWindow.Activate();
    }

    private void OnOpenPowerFaultClick(object? sender, RoutedEventArgs e)
    {
        if (_powerWindow is null)
        {
            _powerWindow = new PowerFaultWindow(_session);
            _powerWindow.Closing += (_, ev) =>
            {
                if (!_isClosingApp) { ev.Cancel = true; _powerWindow.Hide(); }
            };
        }
        if (!_powerWindow.IsVisible) _powerWindow.Show(this);
        _powerWindow.Refresh(_session.CaptureTelemetry());
        _powerWindow.Activate();
    }

    private async void OnFirmwareConfigClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new FirmwareConfigWindow(_session, coldBoot =>
        {
            if (coldBoot) BootColdSafe();
            else BootFastSafe();
        });
        await dlg.ShowDialog(this);
    }

    // -------------------------------------------------------------------------
    // File / Machine / View / Debug Actions
    // -------------------------------------------------------------------------

    private void BootFastSafe()
    {
        try
        {
            _session.BootFast(preserveNand: false);
            _forceLcdRedraw = true;
            TxtStatusLeft.Text = "快速启动完成";
        }
        catch (Exception ex) { TxtStatusLeft.Text = $"快速启动失败: {ex.Message}"; }
    }

    private void BootColdSafe()
    {
        try
        {
            _session.BootCold(writeLoaderToNand: true);
            _forceLcdRedraw = true;
            TxtStatusLeft.Text = "已从 0xFFFF0000 Mask BootROM 冷启动";
        }
        catch (Exception ex) { TxtStatusLeft.Text = $"BootROM 冷启动失败: {ex.Message}"; }
    }

    private void OnFastBootClick(object? sender, RoutedEventArgs e) => BootFastSafe();
    private void OnColdBootClick(object? sender, RoutedEventArgs e) => BootColdSafe();
    private void OnRunPauseClick(object? sender, RoutedEventArgs e) => _session.ToggleRunPause();
    private void OnStepClick(object? sender, RoutedEventArgs e) => _session.StepSingle();
    private void OnExitClick(object? sender, RoutedEventArgs e) => Close();

    private void OnResetClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            _session.ResetPreserveNand();
            _forceLcdRedraw = true;
            TxtStatusLeft.Text = "已软复位（保留虚拟 NAND）";
        }
        catch (Exception ex) { TxtStatusLeft.Text = $"复位失败: {ex.Message}"; }
    }

    private void OnToggleMaxSpeedClick(object? sender, RoutedEventArgs e)
    {
        _session.MaxSpeed = MenuMaxSpeed.IsChecked;
        TxtStatusLeft.Text = _session.MaxSpeed ? "运行速度: 全速" : "运行速度: 1x 实时";
    }

    private void OnReleaseStickyClick(object? sender, RoutedEventArgs e)
    {
        Faceplate.ReleaseAllSticky();
        TxtStatusLeft.Text = "已释放所有锁定按键";
    }

    private void OnThemeOliveClick(object? sender, RoutedEventArgs e) => Faceplate.LcdTheme = LcdTheme.ClassicOliveStn;
    private void OnThemeSilverClick(object? sender, RoutedEventArgs e) => Faceplate.LcdTheme = LcdTheme.CoolSilver;
    private void OnThemeWhiteClick(object? sender, RoutedEventArgs e) => Faceplate.LcdTheme = LcdTheme.PaperWhite;

    private void ApplyWindowScale(double scale)
    {
        Width = Math.Round(Hp39FaceplateControl.DesignWidth * scale + 20);
        Height = Math.Round(Hp39FaceplateControl.DesignHeight * scale + 70);
    }

    private void OnScale90Click(object? sender, RoutedEventArgs e) => ApplyWindowScale(0.80);
    private void OnScale100Click(object? sender, RoutedEventArgs e) => ApplyWindowScale(1.00);
    private void OnScale125Click(object? sender, RoutedEventArgs e) => ApplyWindowScale(1.15);
    private void OnScale150Click(object? sender, RoutedEventArgs e) => ApplyWindowScale(1.30);

    private void OnToggleStatusBarClick(object? sender, RoutedEventArgs e)
    {
        StatusBarBorder.IsVisible = MenuShowStatus.IsChecked;
    }

    private async void OnLoadNandClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "载入虚拟 NAND Flash 镜像",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("EmuGII NAND 镜像") { Patterns = ["*.nand", "*.bin"] }],
        });
        if (files.Count == 0) return;
        try
        {
            _session.LoadNandImage(files[0].Path.LocalPath);
            TxtStatusLeft.Text = $"已载入 NAND: {Path.GetFileName(files[0].Path.LocalPath)}";
        }
        catch (Exception ex) { TxtStatusLeft.Text = $"载入失败: {ex.Message}"; }
    }

    private async void OnSaveNandClick(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存虚拟 NAND Flash 镜像",
            SuggestedFileName = "hp39gii.nand",
            DefaultExtension = "nand",
            FileTypeChoices = [new FilePickerFileType("EmuGII NAND 镜像") { Patterns = ["*.nand"] }],
        });
        if (file is null) return;
        try
        {
            _session.SaveNandImage(file.Path.LocalPath);
            TxtStatusLeft.Text = $"已保存 NAND: {Path.GetFileName(file.Path.LocalPath)}";
        }
        catch (Exception ex) { TxtStatusLeft.Text = $"保存失败: {ex.Message}"; }
    }

    private void OnClearNandClick(object? sender, RoutedEventArgs e)
    {
        _session.ClearVirtualNand();
        TxtStatusLeft.Text = "虚拟 NAND 已擦除为全 0xFF";
    }

    private async void OnScreenshotClick(object? sender, RoutedEventArgs e)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "保存液晶截图 (PNG)",
            SuggestedFileName = $"hp39gii_{DateTime.Now:yyyyMMdd_HHmmss}.png",
            DefaultExtension = "png",
            FileTypeChoices = [new FilePickerFileType("PNG 图片") { Patterns = ["*.png"] }],
        });
        if (file is null) return;
        try
        {
            Faceplate.LcdBitmap.Save(file.Path.LocalPath, new PngBitmapEncoderOptions());
            TxtStatusLeft.Text = $"已保存截图: {Path.GetFileName(file.Path.LocalPath)}";
        }
        catch (Exception ex) { TxtStatusLeft.Text = $"保存截图失败: {ex.Message}"; }
    }

    private void OnToggleGdbClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            bool listening = _session.ToggleGdbServer(1234);
            MenuGdbServer.IsChecked = listening;
            TxtStatusLeft.Text = listening
                ? "GDB 服务监听中: 127.0.0.1:1234"
                : "GDB 服务已停止";
        }
        catch (Exception ex)
        {
            MenuGdbServer.IsChecked = false;
            TxtStatusLeft.Text = $"GDB 启动失败: {ex.Message}";
        }
    }

    private async void OnCopyGdbCmdClick(object? sender, RoutedEventArgs e)
    {
        string elf = File.Exists(_session.LoaderPath) ? _session.LoaderPath : "build/Bootloader/rom.elf";
        string cmd = $"arm-none-eabi-gdb \"{elf}\" -ex \"target remote :1234\"";
        if (Clipboard is not null)
        {
            await Clipboard.SetTextAsync(cmd);
            TxtStatusLeft.Text = "已复制 GDB 连接命令";
        }
    }

    // -------------------------------------------------------------------------
    // PC Keyboard -> HP 39gII Keypad Matrix Mapping
    // -------------------------------------------------------------------------

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        // Allow Ctrl/Alt menu shortcuts to route to MenuItem InputGestures
        if ((e.KeyModifiers & KeyModifiers.Control) != 0) return;

        if (TryMapPcKey(e.Key, out Hp39Key calcKey))
        {
            Faceplate.SetKeyboardKey(calcKey, true);
            e.Handled = true;
        }
    }

    private void OnWindowKeyUp(object? sender, KeyEventArgs e)
    {
        if (TryMapPcKey(e.Key, out Hp39Key calcKey))
        {
            Faceplate.SetKeyboardKey(calcKey, false);
        }
    }

    private static bool TryMapPcKey(Key key, out Hp39Key calcKey)
    {
        calcKey = key switch
        {
            Key.D0 or Key.NumPad0 => Hp39Key.Num0,
            Key.D1 or Key.NumPad1 => Hp39Key.Num1,
            Key.D2 or Key.NumPad2 => Hp39Key.Num2,
            Key.D3 or Key.NumPad3 => Hp39Key.Num3,
            Key.D4 or Key.NumPad4 => Hp39Key.Num4,
            Key.D5 or Key.NumPad5 => Hp39Key.Num5,
            Key.D6 or Key.NumPad6 => Hp39Key.Num6,
            Key.D7 or Key.NumPad7 => Hp39Key.Num7,
            Key.D8 or Key.NumPad8 => Hp39Key.Num8,
            Key.D9 or Key.NumPad9 => Hp39Key.Num9,
            Key.OemPeriod or Key.Decimal => Hp39Key.Dot,
            Key.Add or Key.OemPlus => Hp39Key.Add,
            Key.Subtract or Key.OemMinus => Hp39Key.Subtract,
            Key.Multiply => Hp39Key.Multiply,
            Key.Divide or Key.OemQuestion => Hp39Key.Divide,
            Key.OemComma => Hp39Key.Comma,
            Key.OemOpenBrackets => Hp39Key.LeftParen,
            Key.OemCloseBrackets => Hp39Key.RightParen,
            Key.Enter => Hp39Key.Enter,
            Key.Back => Hp39Key.Backspace,
            Key.Escape => Hp39Key.On,
            Key.Up => Hp39Key.Up,
            Key.Down => Hp39Key.Down,
            Key.Left => Hp39Key.Left,
            Key.Right => Hp39Key.Right,
            Key.F1 => Hp39Key.F1,
            Key.F2 => Hp39Key.F2,
            Key.F3 => Hp39Key.F3,
            Key.F4 => Hp39Key.F4,
            Key.F5 => Hp39Key.F5,
            Key.F6 => Hp39Key.F6,
            Key.F7 => Hp39Key.Symb,
            Key.F8 => Hp39Key.Plot,
            Key.F9 => Hp39Key.Num,
            Key.F10 => Hp39Key.Apps,
            Key.F11 => Hp39Key.Views,
            Key.Home => Hp39Key.Home,
            Key.LeftShift or Key.RightShift => Hp39Key.Shift,
            Key.LeftAlt or Key.RightAlt => Hp39Key.Alpha,
            _ => (Hp39Key)0xFF,
        };
        return (byte)calcKey != 0xFF;
    }
}
