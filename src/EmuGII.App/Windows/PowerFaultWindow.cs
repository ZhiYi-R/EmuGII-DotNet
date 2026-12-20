using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EmuGII.Core.Peripherals;

namespace EmuGII.App.Windows;

/// <summary>
/// Detachable native Power Supply / LRADC Sensor / Brownout Fault Injection window.
/// </summary>
public sealed class PowerFaultWindow : Window
{
    private readonly EmulatorSession _session;
    private readonly TextBlock _txtBatt;
    private readonly TextBlock _txtRails;
    private readonly TextBlock _txtTemp;
    private readonly Slider _sliderBatt;
    private readonly Slider _sliderTemp;
    private readonly CheckBox _chkUsb5v;
    private bool _syncing;

    public PowerFaultWindow(EmulatorSession session)
    {
        _session = session;
        Title = "电源与故障注入";
        Width = 430;
        Height = 360;
        CanResize = false;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Strong);

        _txtBatt = new TextBlock { Text = "电池电压: 1450 mV", FontSize = 12.5 };
        _txtRails = new TextBlock { Text = "目标 VDDD: 1475 mV  |  BATT_BO 阈值: 790 mV", FontSize = 12, Opacity = 0.8 };

        _sliderBatt = new Slider
        {
            Minimum = 700,
            Maximum = 1600,
            Value = session.Machine.Power.BatteryVoltageMv,
            TickFrequency = 25,
            IsSnapToTickEnabled = true,
        };
        _sliderBatt.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            uint mv = (uint)Math.Round(e.NewValue);
            _session.SetBatteryMv(mv);
            _txtBatt.Text = $"电池电压: {mv} mV";
        };

        _txtTemp = new TextBlock { Text = $"芯片结温 (LRADC Ch8/Ch9): {session.Machine.Lradc.DieTemperatureC:F0} °C", FontSize = 12.5 };
        _sliderTemp = new Slider
        {
            Minimum = 10,
            Maximum = 85,
            Value = session.Machine.Lradc.DieTemperatureC,
            TickFrequency = 1,
            IsSnapToTickEnabled = true,
        };
        _sliderTemp.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            double c = Math.Round(e.NewValue);
            _session.SetDieTemperatureC(c);
            _txtTemp.Text = $"芯片结温 (LRADC Ch8/Ch9): {c:F0} °C";
        };

        _chkUsb5v = new CheckBox
        {
            Content = "接入 USB 5V 外部电源 (VBUSVALID / VDD5V)",
            IsChecked = session.Machine.Power.Usb5vConnected,
        };
        _chkUsb5v.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            _session.SetUsb5v(_chkUsb5v.IsChecked == true);
        };

        var boButtons = new WrapPanel { Orientation = Orientation.Horizontal };
        boButtons.Children.Add(MakeFaultBtn("VDDD_BO", StmpIrq.VdddBrownout));
        boButtons.Children.Add(MakeFaultBtn("VDD18_BO", StmpIrq.Vdd18Brownout));
        boButtons.Children.Add(MakeFaultBtn("VDDIO_BO", StmpIrq.VddioBrownout));
        boButtons.Children.Add(MakeFaultBtn("BATT_BO", StmpIrq.BattBrownout));

        Content = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(14),
            Children =
            {
                new TextBlock { Text = "电源轨与模拟传感", FontWeight = FontWeight.SemiBold, FontSize = 13 },
                _txtBatt,
                _sliderBatt,
                _txtRails,
                _txtTemp,
                _sliderTemp,
                _chkUsb5v,
                new Separator { Margin = new Thickness(0, 4) },
                new TextBlock { Text = "掉电中断故障注入 (POWER_CTRL IRQ)", FontWeight = FontWeight.SemiBold, FontSize = 13 },
                new TextBlock { Text = "用于在不损伤实机的前提下验证 stmp_power.cpp 的掉电降频与关机保护。", FontSize = 11.5, Opacity = 0.75, TextWrapping = TextWrapping.Wrap },
                boButtons,
            },
        };
    }

    public void Refresh(TelemetrySnapshot t)
    {
        if (!IsVisible) return;
        _syncing = true;
        _txtBatt.Text = $"电池电压: {t.BatteryMv} mV";
        _txtRails.Text = $"目标 VDDD: {t.VdddTargetMv} mV  |  硬件 BATT_BO 阈值: {t.BattBrownoutMv} mV";
        _txtTemp.Text = $"芯片结温 (LRADC Ch8/Ch9): {t.DieTempC:F0} °C";
        _chkUsb5v.IsChecked = t.Usb5vConnected;
        _syncing = false;
    }

    private Button MakeFaultBtn(string label, int irq)
    {
        var btn = new Button
        {
            Content = label,
            Padding = new Thickness(10, 5),
            Margin = new Thickness(0, 0, 8, 6),
        };
        btn.Click += (_, _) => _session.InjectBrownout(irq, label);
        return btn;
    }
}
