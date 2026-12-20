using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace EmuGII.App.Windows;

/// <summary>
/// Detachable native ARM926EJ-S / CP15 MMU / STMP3770 Hardware DFLPT Inspector window.
/// </summary>
public sealed class InspectorWindow : Window
{
    private static readonly FontFamily MonoFont = new("Noto Sans Mono CJK SC, DejaVu Sans Mono, Liberation Mono, Consolas, Menlo");

    private readonly Button _btnRunPause;
    private readonly TextBlock _txtCore;
    private readonly TextBlock _txtRegs;
    private readonly TextBlock _txtDflpt;
    private readonly TextBlock _txtPeripherals;

    public InspectorWindow(EmulatorSession session)
    {
        Title = "CPU / MMU / DFLPT 监视器";
        Width = 620;
        Height = 560;
        MinWidth = 520;
        MinHeight = 420;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Strong);

        _btnRunPause = new Button { Content = "暂停", Padding = new Thickness(12, 4) };
        _btnRunPause.Click += (_, _) => session.ToggleRunPause();

        var btnStep = new Button { Content = "单步", Padding = new Thickness(12, 4) };
        btnStep.Click += (_, _) => session.StepSingle();

        var btnReset = new Button { Content = "复位", Padding = new Thickness(12, 4) };
        btnReset.Click += (_, _) =>
        {
            try { session.ResetPreserveNand(); } catch { }
        };

        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(12, 10, 12, 8),
            Children = { _btnRunPause, btnStep, btnReset },
        };

        _txtCore = MakeMonoBlock();
        _txtRegs = MakeMonoBlock();
        _txtDflpt = MakeMonoBlock(11.5);
        _txtPeripherals = MakeMonoBlock();

        var body = new StackPanel
        {
            Spacing = 12,
            Margin = new Thickness(12, 2, 12, 12),
            Children =
            {
                MakeSection("ARM926EJ-S 状态", _txtCore),
                MakeSection("寄存器 (R0-R15 / CPSR)", _txtRegs),
                MakeSection("STMP3770 硬件 DFLPT (0x800C_0000)", _txtDflpt),
                MakeSection("MMU / NAND / ST7586S 遥测", _txtPeripherals),
            },
        };

        var root = new DockPanel();
        DockPanel.SetDock(controls, Dock.Top);
        root.Children.Add(controls);
        root.Children.Add(new ScrollViewer { Content = body });
        Content = root;
    }

    public void Refresh(TelemetrySnapshot t)
    {
        if (!IsVisible) return;

        _btnRunPause.Content = t.IsPoweredOff ? "开机" : (t.IsRunning ? "暂停" : "继续");

        string state = t.IsPoweredOff ? "POWER-OFF" : (t.IsHalted ? "WFI" : (t.IsRunning ? "RUN" : "PAUSED"));
        _txtCore.Text =
            $"State : {state,-10} Mode  : {t.CpuMode,-10} ISA   : {(t.IsThumb ? "Thumb-1" : "ARM32")}\n" +
            $"Freq  : {t.CpuFreqMhz,3} MHz    Speed : {t.Mips,5:F1} MIPS   Time  : {t.VirtualUs / 1000.0:F1} ms\n" +
            $"Insns : {t.InstructionsExecuted:N0}   IRQs: {t.IrqCount:N0}   SWIs: {t.SwiCount:N0}";

        var r = t.Regs;
        uint c = t.Cpsr;
        _txtRegs.Text =
            $"R0  {r[0]:X8}   R4  {r[4]:X8}   R8  {r[8]:X8}   R12 {r[12]:X8}\n" +
            $"R1  {r[1]:X8}   R5  {r[5]:X8}   R9  {r[9]:X8}   SP  {r[13]:X8}\n" +
            $"R2  {r[2]:X8}   R6  {r[6]:X8}   R10 {r[10]:X8}   LR  {r[14]:X8}\n" +
            $"R3  {r[3]:X8}   R7  {r[7]:X8}   R11 {r[11]:X8}   PC  {r[15]:X8}\n" +
            $"CPSR {c:X8}   [{(B(c, 31) ? 'N' : '-')}{(B(c, 30) ? 'Z' : '-')}{(B(c, 29) ? 'C' : '-')}{(B(c, 28) ? 'V' : '-')} " +
            $"{(B(c, 7) ? 'I' : '-')}{(B(c, 6) ? 'F' : '-')}{(B(c, 5) ? 'T' : '-')}]";

        var sb = new StringBuilder();
        sb.AppendLine("Slot    Seg     VA Base      L1 PTE       Mapping");
        sb.AppendLine("---------------------------------------------------------------");
        foreach (var s in t.DflptSlots)
        {
            uint vaBase = s.Segment << 20;
            sb.AppendLine($"MPTE[{s.Slot}] 0x{s.Segment:X3}   0x{vaBase:X8}   0x{s.RawValue:X8}   {s.Summary}");
        }
        sb.Append($"PTE2048 0x800   0x80000000   0x{t.Pte2048:X8}   Fixed PIO Section");
        _txtDflpt.Text = sb.ToString();

        double totalTlb = t.TlbHits + t.TlbMisses;
        double hitRate = totalTlb > 0 ? (t.TlbHits * 100.0 / totalTlb) : 100.0;
        _txtPeripherals.Text =
            $"MMU   : {(t.MmuEnabled ? "Enabled" : "Disabled"),-8}  DAB: {t.DataAbortCount,-6}  PAB: {t.PrefetchAbortCount,-6}  TLB Hit: {hitRate:F2}%\n" +
            $"NAND  : Read {t.NandReads:N0} pg   Write {t.NandWrites:N0} pg   Erase {t.NandErases:N0} blk\n" +
            $"LCD   : {(t.LcdOn ? "ON" : "OFF"),-3}  Inv={(t.LcdInverted ? 1 : 0)}  Contrast={t.LcdContrast}  Frames={t.LcdFrames:N0}";
    }

    private static bool B(uint v, int bit) => ((v >> bit) & 1u) != 0;

    private static TextBlock MakeMonoBlock(double fontSize = 12) => new()
    {
        FontFamily = MonoFont,
        FontSize = fontSize,
        LineHeight = fontSize * 1.4,
    };

    private static Control MakeSection(string header, Control content) => new StackPanel
    {
        Spacing = 4,
        Children =
        {
            new TextBlock { Text = header, FontWeight = FontWeight.SemiBold, FontSize = 12.5 },
            new Border
            {
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(64, 128, 128, 128)),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(10, 8),
                Child = content,
            },
        },
    };
}
