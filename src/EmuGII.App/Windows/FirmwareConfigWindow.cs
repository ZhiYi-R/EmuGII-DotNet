using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;

namespace EmuGII.App.Windows;

/// <summary>
/// Clean native firmware &amp; BootROM path configuration dialog.
/// </summary>
public sealed class FirmwareConfigWindow : Window
{
    private readonly EmulatorSession _session;
    private readonly TextBox _txtLoader;
    private readonly TextBox _txtSys;
    private readonly TextBox _txtBootRom;

    public FirmwareConfigWindow(EmulatorSession session, Action<bool> onRequestBoot)
    {
        _session = session;
        Title = "固件与 BootROM 路径配置";
        Width = 600;
        Height = 250;
        CanResize = false;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Strong);

        _txtLoader = new TextBox { Text = session.LoaderPath, PlaceholderText = "rom.elf 或 OSLoader.sb" };
        _txtSys = new TextBox { Text = session.SystemPath, PlaceholderText = "ExistOS.sys (写入 NAND Block 31)" };
        _txtBootRom = new TextBox { Text = session.BootRomPath, PlaceholderText = "stmp3770ROM.bin (64 KiB Mask BootROM)" };

        var btnFast = new Button { Content = "保存并快速启动", Padding = new Thickness(12, 5) };
        btnFast.Click += (_, _) => { SavePaths(); onRequestBoot(false); Close(); };

        var btnCold = new Button { Content = "保存并 BootROM 冷启动", Padding = new Thickness(12, 5) };
        btnCold.Click += (_, _) => { SavePaths(); onRequestBoot(true); Close(); };

        var btnOk = new Button { Content = "仅保存", Padding = new Thickness(12, 5) };
        btnOk.Click += (_, _) => { SavePaths(); Close(); };

        var btnRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 10, 0, 0),
            Children = { btnOk, btnFast, btnCold },
        };

        Content = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(16),
            Children =
            {
                MakeRow("Bootloader:", _txtLoader, "选择 Bootloader", ["*.elf", "*.sb", "*.bin"]),
                MakeRow("ExistOS.sys:", _txtSys, "选择 ExistOS.sys", ["*.sys", "*.bin"]),
                MakeRow("Mask BootROM:", _txtBootRom, "选择 STMP3770 Mask BootROM", ["*.bin", "*"]),
                new TextBlock { Text = "提示：所有 ROM / NAND 镜像仅在本机读取，不纳入代码仓库。", FontSize = 11.5, Opacity = 0.7 },
                btnRow,
            },
        };
    }

    private void SavePaths()
    {
        _session.LoaderPath = _txtLoader.Text?.Trim() ?? "";
        _session.SystemPath = _txtSys.Text?.Trim() ?? "";
        _session.BootRomPath = _txtBootRom.Text?.Trim() ?? "";
    }

    private Grid MakeRow(string label, TextBox box, string dialogTitle, string[] patterns)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("105,*,Auto"),
            ColumnSpacing = 8,
        };
        var lbl = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, FontSize = 12.5 };
        var browse = new Button { Content = "浏览...", Padding = new Thickness(10, 4) };
        browse.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = dialogTitle,
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("固件文件") { Patterns = patterns }],
            });
            if (files.Count > 0) box.Text = files[0].Path.LocalPath;
        };

        Grid.SetColumn(lbl, 0);
        Grid.SetColumn(box, 1);
        Grid.SetColumn(browse, 2);
        grid.Children.Add(lbl);
        grid.Children.Add(box);
        grid.Children.Add(browse);
        return grid;
    }
}
