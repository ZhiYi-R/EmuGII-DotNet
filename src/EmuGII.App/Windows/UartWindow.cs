using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;

namespace EmuGII.App.Windows;

/// <summary>
/// Detachable native UARTDBG (115200 8N1) serial console window with RX input injection.
/// </summary>
public sealed class UartWindow : Window
{
    private readonly EmulatorSession _session;
    private readonly TextBox _logBox;
    private readonly TextBox _txInput;
    private readonly CheckBox _chkAutoScroll;
    private readonly StringBuilder _buffer = new();

    public UartWindow(EmulatorSession session)
    {
        _session = session;
        Title = "UARTDBG 串口终端";
        Width = 640;
        Height = 440;
        MinWidth = 420;
        MinHeight = 260;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Strong);

        var btnClear = new Button { Content = "清空", Padding = new Thickness(10, 4) };
        btnClear.Click += (_, _) => { _buffer.Clear(); if (_logBox is not null) _logBox.Text = ""; };

        var btnCopy = new Button { Content = "复制全部", Padding = new Thickness(10, 4) };
        btnCopy.Click += async (_, _) =>
        {
            if (Clipboard is not null) await Clipboard.SetTextAsync(_buffer.ToString());
        };

        _chkAutoScroll = new CheckBox { Content = "自动滚动", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };

        var topBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(10, 8, 10, 6),
            Children = { btnClear, btnCopy, _chkAutoScroll },
        };

        _logBox = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Noto Sans Mono CJK SC, DejaVu Sans Mono, Liberation Mono, Consolas, Menlo"),
            FontSize = 12,
            Margin = new Thickness(10, 0, 10, 0),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_logBox, Avalonia.Controls.Primitives.ScrollBarVisibility.Auto);

        _txInput = new TextBox { PlaceholderText = "输入串口字符并回车发送到 UARTDBG RX...", FontFamily = _logBox.FontFamily, FontSize = 12 };
        _txInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { SendTxInput(); e.Handled = true; }
        };
        var btnSend = new Button { Content = "发送", Padding = new Thickness(12, 4) };
        btnSend.Click += (_, _) => SendTxInput();

        var bottomGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(10, 6, 10, 10),
        };
        Grid.SetColumn(_txInput, 0);
        Grid.SetColumn(btnSend, 1);
        bottomGrid.Children.Add(_txInput);
        bottomGrid.Children.Add(btnSend);

        var root = new DockPanel();
        DockPanel.SetDock(topBar, Dock.Top);
        DockPanel.SetDock(bottomGrid, Dock.Bottom);
        root.Children.Add(topBar);
        root.Children.Add(bottomGrid);
        root.Children.Add(_logBox);

        Content = root;
    }

    public void AppendChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk)) return;
        _buffer.Append(chunk);
        if (_buffer.Length > 48_000)
        {
            _buffer.Remove(0, _buffer.Length - 36_000);
        }
        if (!IsVisible) return;

        _logBox.Text = _buffer.ToString();
        if (_chkAutoScroll.IsChecked == true)
        {
            _logBox.CaretIndex = _logBox.Text.Length;
        }
    }

    public void SyncFullBufferOnShow()
    {
        _logBox.Text = _buffer.ToString();
        if (_chkAutoScroll.IsChecked == true)
        {
            _logBox.CaretIndex = _logBox.Text.Length;
        }
    }

    private void SendTxInput()
    {
        string txt = _txInput.Text ?? "";
        if (txt.Length == 0) return;
        _session.SendUartText(txt + "\r\n");
        _txInput.Text = "";
    }
}
