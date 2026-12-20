using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using EmuGII.Core.Devices;
using EmuGII.Core.Peripherals;

namespace EmuGII.App.Controls;

/// <summary>
/// Precision vector-rendered HP 39gII faceplate sized at 556 x 844 logical pixels so that at 100% scale
/// the 256 x 127 ST7586S LCD maps 1:2 pixel-for-pixel (exact 512 x 254 physical pixels on 1x displays)
/// and all text is rendered directly at pixel-snapped screen coordinates with strong hinting (never
/// through a fractional canvas scale matrix).
/// </summary>
public sealed class Hp39FaceplateControl : Control
{
    public const double DesignWidth = 556.0;
    public const double DesignHeight = 844.0;

    private enum CapKind { Pill, Nav, SciGray, WhiteNum, Alpha, Shift, OnDark }

    private readonly record struct KeyDef(
        Hp39Key Key,
        Rect Bounds,
        string Primary,
        string ShiftLabel,
        string AlphaLabel,
        CapKind Kind);

    private static readonly Point DpadCenter = new(437.0, 430.0);
    private const double DpadOuterR = 47.0;
    private const double DpadInnerR = 16.0;

    // Exact 2x integer LCD pixel viewport: 256 * 2 = 512, 127 * 2 = 254
    private static readonly Rect LcdBezelRect = new(18, 50, 520, 282);
    private static readonly Rect LcdGlassRect = new(21, 53, 514, 276);
    private static readonly Rect LcdPixelsRect = new(22, 73, 512, 254);

    private static readonly FontFamily LabelFamily = new("Inter, Noto Sans CJK SC, DejaVu Sans");
    private static readonly Typeface UiFont = new(LabelFamily, FontStyle.Normal, FontWeight.Normal);
    private static readonly Typeface UiMedFont = new(LabelFamily, FontStyle.Normal, FontWeight.Medium);
    private static readonly Typeface UiBoldFont = new(LabelFamily, FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Typeface UiHeavyFont = new(LabelFamily, FontStyle.Normal, FontWeight.Bold);
    private static readonly Typeface HpLogoFont = new(new FontFamily("Inter, DejaVu Sans"), FontStyle.Italic, FontWeight.Bold);

    private static readonly Color InkDark = Color.Parse("#1A1D22");
    private static readonly Color InkShiftBlue = Color.Parse("#1A5288");
    private static readonly Color InkAlphaTerracotta = Color.Parse("#B24022");
    private static readonly Color InkNavSub = Color.Parse("#23476B");

    private static readonly IBrush ChassisRailBrush = MakeHGrad("#C6C4BD", "#E3E1DA", "#A8A69F");
    private static readonly IBrush FaceplateBrush = MakeVGrad("#EFECE4", "#E6E3DA", "#DCD9CF");
    private static readonly IBrush WellBrush = new SolidColorBrush(Color.Parse("#56585D"));
    private static readonly IBrush StickyStrokeBrush = new SolidColorBrush(Color.Parse("#D97706"));

    private static readonly IBrush PillUp = MakeVGrad("#D8DADE", "#C4C7CD", "#B4B7BE");
    private static readonly IBrush PillDn = MakeVGrad("#AEB1B8", "#B9BCC2", "#C4C7CD");
    private static readonly IBrush NavUp = MakeVGrad("#CDCFD3", "#BBBEC4", "#ABAFB6");
    private static readonly IBrush NavDn = MakeVGrad("#9FA3AA", "#ACAFB6", "#B6B9BF");
    private static readonly IBrush SciUp = MakeVGrad("#D1D3D7", "#BFC1C7", "#B1B4BB");
    private static readonly IBrush SciDn = MakeVGrad("#A3A6AD", "#B0B3BA", "#BABDC3");
    private static readonly IBrush WhiteUp = MakeVGrad("#F9F9F6", "#F0F0EA", "#E3E3DD");
    private static readonly IBrush WhiteDn = MakeVGrad("#D3D3CC", "#DFDFD9", "#EAEAE4");
    private static readonly IBrush OnUp = MakeVGrad("#9FA3AA", "#90949C", "#82868E");
    private static readonly IBrush OnDn = MakeVGrad("#70747C", "#7C8088", "#888C94");
    private static readonly IBrush AlphaBarBrush = new SolidColorBrush(Color.Parse("#BA5234"));
    private static readonly IBrush ShiftBarBrush = new SolidColorBrush(Color.Parse("#245B8E"));
    private static readonly IBrush ModBottomUp = MakeVGrad("#AAADB3", "#9C9FA6", "#91949B");
    private static readonly IBrush ModBottomDn = MakeVGrad("#83868D", "#90939A", "#9B9EA5");

    private static readonly Pen WellBorderPen = new(new SolidColorBrush(Color.Parse("#6E7177")), 1.0);
    private static readonly Pen TopSpecularPen = new(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1.0);
    private static readonly Pen StickyRingPen = new(StickyStrokeBrush, 2.0);

    private readonly KeyDef[] _keys;
    private readonly HashSet<Hp39Key> _pointerKeys = [];
    private readonly HashSet<Hp39Key> _stickyKeys = [];
    private readonly HashSet<Hp39Key> _keyboardKeys = [];
    private Hp39Key? _activePointerKey;
    private Hp39Key? _hoveredKey;

    private readonly WriteableBitmap _lcdBitmap;
    private readonly byte[] _grayBuffer = new byte[St7586sDisplay.ScreenWidth * St7586sDisplay.ScreenHeight];
    private readonly uint[] _bgraBuffer = new uint[St7586sDisplay.ScreenWidth * St7586sDisplay.ScreenHeight];
    private LcdTheme _lcdTheme = LcdTheme.ClassicOliveStn;
    private Hp39Annunciators _annunciators;
    private bool _lcdActive;
    private byte _lcdContrast = 62;

    public event Action<Hp39Key, bool>? KeyStateChanged;

    public LcdTheme LcdTheme
    {
        get => _lcdTheme;
        set
        {
            if (_lcdTheme == value) return;
            _lcdTheme = value;
            RebuildBgraAndInvalidate();
        }
    }

    public Hp39FaceplateControl()
    {
        ClipToBounds = true;
        UseLayoutRounding = true;
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.SubpixelAntialias);
        TextOptions.SetTextHintingMode(this, TextHintingMode.Strong);

        _keys = BuildKeyTable();
        _lcdBitmap = new WriteableBitmap(
            new PixelSize(St7586sDisplay.ScreenWidth, St7586sDisplay.ScreenHeight),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);
        Array.Fill(_grayBuffer, (byte)255);
        RebuildBgraAndInvalidate();
    }

    public WriteableBitmap LcdBitmap => _lcdBitmap;

    public void UpdateDisplay(ReadOnlySpan<byte> grayscale256x127, Hp39Annunciators annunciators, bool lcdActive, byte contrast)
    {
        grayscale256x127.CopyTo(_grayBuffer);
        _annunciators = annunciators;
        _lcdActive = lcdActive;
        _lcdContrast = contrast;
        RebuildBgraAndInvalidate();
    }

    public void SetKeyboardKey(Hp39Key key, bool pressed)
    {
        bool changed = pressed ? _keyboardKeys.Add(key) : _keyboardKeys.Remove(key);
        if (changed)
        {
            EmitKeyState(key);
            InvalidateVisual();
        }
    }

    public void ReleaseAllSticky()
    {
        if (_stickyKeys.Count == 0) return;
        var prev = _stickyKeys.ToArray();
        _stickyKeys.Clear();
        foreach (var k in prev) EmitKeyState(k);
        InvalidateVisual();
    }

    private bool IsKeyVisuallyDown(Hp39Key key) =>
        _pointerKeys.Contains(key) || _stickyKeys.Contains(key) || _keyboardKeys.Contains(key);

    private void EmitKeyState(Hp39Key key) => KeyStateChanged?.Invoke(key, IsKeyVisuallyDown(key));

    private (byte BgR, byte BgG, byte BgB, byte InkR, byte InkG, byte InkB) GetThemeColors() => _lcdTheme switch
    {
        LcdTheme.ClassicOliveStn => (0xB9, 0xC6, 0x8A, 0x1A, 0x22, 0x15),
        LcdTheme.CoolSilver => (0xD7, 0xDD, 0xD2, 0x15, 0x1A, 0x17),
        LcdTheme.PaperWhite => (0xF2, 0xF3, 0xEE, 0x12, 0x14, 0x16),
        _ => (0xB9, 0xC6, 0x8A, 0x1A, 0x22, 0x15),
    };

    private void RebuildBgraAndInvalidate()
    {
        var (bgR, bgG, bgB, inkR, inkG, inkB) = GetThemeColors();
        double gain = Math.Clamp(_lcdContrast / 62.0, 0.55, 1.35);

        for (int i = 0; i < _grayBuffer.Length; i++)
        {
            double t = _lcdActive ? _grayBuffer[i] / 255.0 : 1.0;
            if (_lcdActive && gain != 1.0)
            {
                t = Math.Clamp(1.0 - (1.0 - t) * gain, 0.0, 1.0);
            }
            byte r = (byte)(inkR + (bgR - inkR) * t);
            byte g = (byte)(inkG + (bgG - inkG) * t);
            byte b = (byte)(inkB + (bgB - inkB) * t);
            _bgraBuffer[i] = 0xFF00_0000u | ((uint)r << 16) | ((uint)g << 8) | b;
        }

        using (var fb = _lcdBitmap.Lock())
        {
            unsafe
            {
                fixed (uint* src = _bgraBuffer)
                {
                    int rowBytes = St7586sDisplay.ScreenWidth * 4;
                    if (fb.RowBytes == rowBytes)
                    {
                        Buffer.MemoryCopy(src, (void*)fb.Address, (long)rowBytes * St7586sDisplay.ScreenHeight, (long)rowBytes * St7586sDisplay.ScreenHeight);
                    }
                    else
                    {
                        byte* dstBase = (byte*)fb.Address;
                        byte* srcBase = (byte*)src;
                        for (int y = 0; y < St7586sDisplay.ScreenHeight; y++)
                        {
                            Buffer.MemoryCopy(srcBase + y * rowBytes, dstBase + y * fb.RowBytes, rowBytes, rowBytes);
                        }
                    }
                }
            }
        }
        InvalidateVisual();
    }

    // -------------------------------------------------------------------------
    // Layout & Pixel-Snapped Viewport Mapping
    // -------------------------------------------------------------------------

    protected override Size MeasureOverride(Size availableSize)
    {
        if (double.IsInfinity(availableSize.Width) && double.IsInfinity(availableSize.Height))
        {
            return new Size(DesignWidth, DesignHeight);
        }
        double scaleW = double.IsInfinity(availableSize.Width) ? double.MaxValue : availableSize.Width / DesignWidth;
        double scaleH = double.IsInfinity(availableSize.Height) ? double.MaxValue : availableSize.Height / DesignHeight;
        double s = Math.Min(scaleW, scaleH);
        if (s <= 0 || double.IsInfinity(s)) s = 1.0;
        return new Size(Math.Floor(DesignWidth * s), Math.Floor(DesignHeight * s));
    }

    private (double Scale, double OffX, double OffY) GetViewportTransform()
    {
        double s = Math.Min(Bounds.Width / DesignWidth, Bounds.Height / DesignHeight);
        if (s <= 0) s = 1.0;
        // Snap near-1.0 scale to exact 1.0 so the 512x254 LCD and all keycaps sit on exact integer pixels
        if (s >= 0.99 && s <= 1.02 && Bounds.Width >= DesignWidth && Bounds.Height >= DesignHeight)
        {
            s = 1.0;
        }
        double ox = Math.Floor((Bounds.Width - DesignWidth * s) * 0.5);
        double oy = Math.Floor((Bounds.Height - DesignHeight * s) * 0.5);
        return (s, ox, oy);
    }

    private Point ToDesignPoint(Point screenPt)
    {
        var (s, ox, oy) = GetViewportTransform();
        return new Point((screenPt.X - ox) / s, (screenPt.Y - oy) / s);
    }

    private Hp39Key? HitTestKey(Point designPt)
    {
        double dx = designPt.X - DpadCenter.X;
        double dy = designPt.Y - DpadCenter.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist >= DpadInnerR && dist <= DpadOuterR + 2.0)
        {
            if (Math.Abs(dx) > Math.Abs(dy))
                return dx > 0 ? Hp39Key.Right : Hp39Key.Left;
            return dy > 0 ? Hp39Key.Down : Hp39Key.Up;
        }

        foreach (var k in _keys)
        {
            if (k.Bounds.Contains(designPt)) return k.Key;
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Pointer Handling (Left = Momentary Press, Right = Sticky Hold)
    // -------------------------------------------------------------------------

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        var hit = HitTestKey(ToDesignPoint(e.GetPosition(this)));
        if (hit != _hoveredKey)
        {
            _hoveredKey = hit;
            Cursor = hit.HasValue ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var props = e.GetCurrentPoint(this).Properties;
        var hit = HitTestKey(ToDesignPoint(e.GetPosition(this)));
        if (!hit.HasValue) return;

        if (props.IsRightButtonPressed)
        {
            if (!_stickyKeys.Add(hit.Value)) _stickyKeys.Remove(hit.Value);
            EmitKeyState(hit.Value);
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        if (props.IsLeftButtonPressed)
        {
            _activePointerKey = hit.Value;
            _pointerKeys.Add(hit.Value);
            e.Pointer.Capture(this);
            EmitKeyState(hit.Value);
            InvalidateVisual();
            e.Handled = true;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        ReleaseActivePointerKey(e.Pointer);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        ReleaseActivePointerKey(null);
    }

    private void ReleaseActivePointerKey(IPointer? pointer)
    {
        if (_activePointerKey is { } key)
        {
            _activePointerKey = null;
            if (_pointerKeys.Remove(key))
            {
                EmitKeyState(key);
                InvalidateVisual();
            }
        }
        if (pointer is not null && Equals(pointer.Captured, this))
        {
            pointer.Capture(null);
        }
    }

    // -------------------------------------------------------------------------
    // Pixel-Snapped Vector & Text Rendering (Zero Transform-Induced Font Blur)
    // -------------------------------------------------------------------------

    public override void Render(DrawingContext ctx)
    {
        var (s, ox, oy) = GetViewportTransform();

        Rect MapRect(Rect r) => new(
            Math.Round(ox + r.X * s),
            Math.Round(oy + r.Y * s),
            Math.Round(r.Width * s),
            Math.Round(r.Height * s));

        Point MapPt(double x, double y) => new(ox + x * s, oy + y * s);

        // 1. Chassis & Branding (drawn in direct screen coordinates — no fractional transform matrix!)
        DrawChassisAndBranding(ctx, s, ox, oy, MapRect, MapPt);

        // 2. Recessed STN LCD Glass + Annunciators + Pixel-Exact 2x Framebuffer
        DrawLcdAssembly(ctx, s, ox, oy, MapRect);

        // 3. Sculpted Circular 4-Way D-Pad (vector geometry)
        DrawCircularDpad(ctx, s, ox, oy);

        // 4. All 47 Keycaps with pixel-snapped text
        foreach (var key in _keys)
        {
            DrawKeycap(ctx, key, s, ox, oy, MapRect);
        }
    }

    private void DrawChassisAndBranding(
        DrawingContext ctx,
        double s,
        double ox,
        double oy,
        Func<Rect, Rect> mapRect,
        Func<double, double, Point> mapPt)
    {
        ctx.DrawRectangle(ChassisRailBrush, new Pen(new SolidColorBrush(Color.Parse("#8A8880")), 1.2),
            mapRect(new Rect(1, 1, DesignWidth - 2, DesignHeight - 2)), 20 * s, 20 * s);

        ctx.DrawRectangle(FaceplateBrush, new Pen(new SolidColorBrush(Color.Parse("#B5B2A8")), 1.0),
            mapRect(new Rect(9, 4, DesignWidth - 18, DesignHeight - 8)), 15 * s, 15 * s);

        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(145, 255, 255, 255)), 1.0),
            mapPt(24, 5.5), mapPt(DesignWidth - 24, 5.5));

        // Molded horizontal crease under LCD
        double ridgeY = Math.Round(oy + 338 * s) + 0.5;
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(95, 130, 127, 118)), 1.0),
            new Point(ox + 20 * s, ridgeY), new Point(ox + (DesignWidth - 20) * s, ridgeY));
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(135, 255, 255, 255)), 1.0),
            new Point(ox + 20 * s, ridgeY + 1.0), new Point(ox + (DesignWidth - 20) * s, ridgeY + 1.0));

        // Crisp pixel-snapped branding text
        var titleFt = MakeText("HP 39gII", UiBoldFont, 15.0 * s, new SolidColorBrush(Color.Parse("#595750")));
        var subFt = MakeText("Graphing Calculator", UiFont, 11.0 * s, new SolidColorBrush(Color.Parse("#747169")));
        ctx.DrawText(titleFt, new Point(Math.Round(ox + 22 * s), Math.Round(oy + 11 * s)));
        ctx.DrawText(subFt, new Point(Math.Round(ox + 22 * s), Math.Round(oy + 29 * s)));

        var logoCenter = new Point(Math.Round(ox + 518 * s), Math.Round(oy + 27 * s));
        double logoR = 15.0 * s;
        ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#484642")), null, logoCenter, logoR, logoR);
        var hpFt = MakeText("hp", HpLogoFont, 17.5 * s, new SolidColorBrush(Color.Parse("#EFECE4")));
        ctx.DrawText(hpFt, new Point(Math.Round(logoCenter.X - hpFt.Width * 0.52), Math.Round(logoCenter.Y - hpFt.Height * 0.52)));
    }

    private void DrawLcdAssembly(DrawingContext ctx, double s, double ox, double oy, Func<Rect, Rect> mapRect)
    {
        var (bgR, bgG, bgB, inkR, inkG, inkB) = GetThemeColors();

        ctx.DrawRectangle(
            new SolidColorBrush(Color.Parse("#444740")),
            new Pen(new SolidColorBrush(Color.Parse("#7E7D75")), 1.0),
            mapRect(LcdBezelRect), 6 * s, 6 * s);

        var glassBg = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.FromRgb((byte)Math.Min(255, bgR + 4), (byte)Math.Min(255, bgG + 4), (byte)Math.Min(255, bgB + 2)), 0.0),
                new GradientStop(Color.FromRgb(bgR, bgG, bgB), 0.35),
                new GradientStop(Color.FromRgb((byte)Math.Max(0, bgR - 6), (byte)Math.Max(0, bgG - 6), (byte)Math.Max(0, bgB - 4)), 1.0),
            ],
        };
        var glassRect = mapRect(LcdGlassRect);
        ctx.DrawRectangle(glassBg, null, glassRect, 3.5 * s, 3.5 * s);

        // Subtle recessed inner top/left cast shadow
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(52, 0, 0, 0)), 1.5),
            new Point(glassRect.Left + 1, glassRect.Top + 1), new Point(glassRect.Right - 1, glassRect.Top + 1));
        ctx.DrawLine(new Pen(new SolidColorBrush(Color.FromArgb(38, 0, 0, 0)), 1.5),
            new Point(glassRect.Left + 1, glassRect.Top + 1), new Point(glassRect.Left + 1, glassRect.Bottom - 1));

        // Hardware Annunciator Row
        DrawAnnunciators(ctx, s, ox, oy, Color.FromRgb(inkR, inkG, inkB));

        // Pixel-exact 2x integer LCD blit when s == 1.0 (512 x 254 -> 0 jagged strokes!); smooth high-quality when zoomed to non-integer
        var dstLcd = mapRect(LcdPixelsRect);
        bool isExactIntegerMultiple =
            (Math.Abs(dstLcd.Width - St7586sDisplay.ScreenWidth) < 0.5 && Math.Abs(dstLcd.Height - St7586sDisplay.ScreenHeight) < 0.5) ||
            (Math.Abs(dstLcd.Width - St7586sDisplay.ScreenWidth * 2) < 0.5 && Math.Abs(dstLcd.Height - St7586sDisplay.ScreenHeight * 2) < 0.5) ||
            (Math.Abs(dstLcd.Width - St7586sDisplay.ScreenWidth * 3) < 0.5 && Math.Abs(dstLcd.Height - St7586sDisplay.ScreenHeight * 3) < 0.5);

        var interp = isExactIntegerMultiple ? BitmapInterpolationMode.None : BitmapInterpolationMode.HighQuality;
        using (ctx.PushRenderOptions(new RenderOptions { BitmapInterpolationMode = interp }))
        {
            ctx.DrawImage(_lcdBitmap, new Rect(0, 0, St7586sDisplay.ScreenWidth, St7586sDisplay.ScreenHeight), dstLcd);
        }
    }

    private void DrawAnnunciators(DrawingContext ctx, double s, double ox, double oy, Color inkColor)
    {
        IBrush BrushFor(bool active) => new SolidColorBrush(Color.FromArgb(active ? (byte)230 : (byte)24, inkColor.R, inkColor.G, inkColor.B));
        bool on = _lcdActive;
        var a = _annunciators;

        double y = Math.Round(oy + 56 * s);
        ctx.DrawText(MakeText("←", UiHeavyFont, 11.5 * s, BrushFor(on && a.HasFlag(Hp39Annunciators.LeftShift))), new Point(Math.Round(ox + 30 * s), y));
        ctx.DrawText(MakeText("→", UiHeavyFont, 11.5 * s, BrushFor(on && a.HasFlag(Hp39Annunciators.RightShift))), new Point(Math.Round(ox + 56 * s), y));
        ctx.DrawText(MakeText("A..Z", UiBoldFont, 10.5 * s, BrushFor(on && a.HasFlag(Hp39Annunciators.AlphaUpper))), new Point(Math.Round(ox + 88 * s), y + 1));
        ctx.DrawText(MakeText("a..z", UiBoldFont, 10.5 * s, BrushFor(on && a.HasFlag(Hp39Annunciators.AlphaLower))), new Point(Math.Round(ox + 130 * s), y + 1));

        ctx.DrawText(MakeText("BUSY", UiBoldFont, 10.0 * s, BrushFor(on && a.HasFlag(Hp39Annunciators.Busy))), new Point(Math.Round(ox + 372 * s), y + 1));
        ctx.DrawText(MakeText("TX", UiBoldFont, 10.0 * s, BrushFor(on && a.HasFlag(Hp39Annunciators.Tx))), new Point(Math.Round(ox + 422 * s), y + 1));
        ctx.DrawText(MakeText("RX", UiBoldFont, 10.0 * s, BrushFor(on && a.HasFlag(Hp39Annunciators.Rx))), new Point(Math.Round(ox + 452 * s), y + 1));

        bool boxOn = on && a.HasFlag(Hp39Annunciators.BatteryBox);
        var boxBrush = BrushFor(boxOn);
        var boxPen = new Pen(boxBrush, 1.3);
        double bx = Math.Round(ox + 492 * s);
        double by = Math.Round(oy + 58 * s);
        ctx.DrawRectangle(null, boxPen, new Rect(bx, by, Math.Round(28 * s), Math.Round(12 * s)), 1, 1);
        ctx.DrawRectangle(boxBrush, null, new Rect(bx + Math.Round(28.5 * s), by + Math.Round(3 * s), Math.Round(3 * s), Math.Round(6 * s)), 0.5, 0.5);

        bool[] bars =
        [
            on && a.HasFlag(Hp39Annunciators.BatteryBar1),
            on && a.HasFlag(Hp39Annunciators.BatteryBar2),
            on && a.HasFlag(Hp39Annunciators.BatteryBar3),
            on && a.HasFlag(Hp39Annunciators.BatteryBar4),
        ];
        for (int i = 0; i < 4; i++)
        {
            ctx.DrawRectangle(BrushFor(bars[i]), null,
                new Rect(bx + Math.Round((2.8 + i * 6.0) * s), by + Math.Round(2.5 * s), Math.Round(4.5 * s), Math.Round(7 * s)));
        }
    }

    private void DrawCircularDpad(DrawingContext ctx, double s, double ox, double oy)
    {
        var center = new Point(Math.Round(ox + DpadCenter.X * s), Math.Round(oy + DpadCenter.Y * s));
        double rOut = DpadOuterR * s;
        double rIn = DpadInnerR * s;

        ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#62656B")), new Pen(new SolidColorBrush(Color.Parse("#9A9D9F")), 1.0), center, rOut + 2.5 * s, rOut + 2.5 * s);

        DrawDpadWedge(ctx, center, rOut, rIn, s, Hp39Key.Up, -135, -45);
        DrawDpadWedge(ctx, center, rOut, rIn, s, Hp39Key.Right, -45, 45);
        DrawDpadWedge(ctx, center, rOut, rIn, s, Hp39Key.Down, 45, 135);
        DrawDpadWedge(ctx, center, rOut, rIn, s, Hp39Key.Left, 135, 225);

        var seamPen = new Pen(new SolidColorBrush(Color.FromArgb(145, 72, 75, 80)), 1.0);
        double[] seamDegs = [-135, -45, 45, 135];
        foreach (double deg in seamDegs)
        {
            double rad = deg * Math.PI / 180.0;
            ctx.DrawLine(seamPen,
                new Point(center.X + Math.Cos(rad) * rIn, center.Y + Math.Sin(rad) * rIn),
                new Point(center.X + Math.Cos(rad) * rOut, center.Y + Math.Sin(rad) * rOut));
        }

        ctx.DrawEllipse(null, new Pen(new SolidColorBrush(Color.FromArgb(135, 255, 255, 255)), 1.0), center, rOut - 0.5, rOut - 0.5);

        var hubBg = new RadialGradientBrush
        {
            Center = new RelativePoint(0.4, 0.35, RelativeUnit.Relative),
            GradientStops =
            [
                new GradientStop(Color.Parse("#DCDFE4"), 0.0),
                new GradientStop(Color.Parse("#B4B8BF"), 0.7),
                new GradientStop(Color.Parse("#92969E"), 1.0),
            ],
        };
        ctx.DrawEllipse(hubBg, new Pen(new SolidColorBrush(Color.Parse("#747880")), 1.0), center, rIn, rIn);
        ctx.DrawEllipse(new SolidColorBrush(Color.Parse("#656971")), new Pen(new SolidColorBrush(Color.Parse("#C9CCD2")), 1.0), center, 4.8 * s, 4.8 * s);
    }

    private void DrawDpadWedge(DrawingContext ctx, Point center, double rOut, double rIn, double s, Hp39Key key, double startDeg, double endDeg)
    {
        bool down = IsKeyVisuallyDown(key);
        bool sticky = _stickyKeys.Contains(key);

        double midRad = (startDeg + endDeg) * 0.5 * Math.PI / 180.0;
        double startRad = startDeg * Math.PI / 180.0;
        double endRad = endDeg * Math.PI / 180.0;

        var geo = new StreamGeometry();
        using (var g = geo.Open())
        {
            var pOut1 = new Point(center.X + Math.Cos(startRad) * rOut, center.Y + Math.Sin(startRad) * rOut);
            var pOut2 = new Point(center.X + Math.Cos(endRad) * rOut, center.Y + Math.Sin(endRad) * rOut);
            var pIn2 = new Point(center.X + Math.Cos(endRad) * rIn, center.Y + Math.Sin(endRad) * rIn);
            var pIn1 = new Point(center.X + Math.Cos(startRad) * rIn, center.Y + Math.Sin(startRad) * rIn);

            g.BeginFigure(pOut1, true);
            g.ArcTo(pOut2, new Size(rOut, rOut), 0, false, SweepDirection.Clockwise);
            g.LineTo(pIn2);
            g.ArcTo(pIn1, new Size(rIn, rIn), 0, false, SweepDirection.CounterClockwise);
            g.EndFigure(true);
        }

        IBrush fill = down
            ? MakeVGrad("#989CA4", "#A7ABB3", "#B4B8BF")
            : MakeVGrad("#E4E6EA", "#C8CBD1", "#A8ACB4");
        ctx.DrawGeometry(fill, sticky ? StickyRingPen : null, geo);

        double rMid = (32.0 + (down ? 0.8 : 0.0)) * s;
        var tip = new Point(center.X + Math.Cos(midRad) * (rMid + 3.8 * s), center.Y + Math.Sin(midRad) * (rMid + 3.8 * s));
        double perpRad = midRad + Math.PI * 0.5;
        var baseCenter = new Point(center.X + Math.Cos(midRad) * (rMid - 3.0 * s), center.Y + Math.Sin(midRad) * (rMid - 3.0 * s));
        var wing1 = new Point(baseCenter.X + Math.Cos(perpRad) * 5.2 * s, baseCenter.Y + Math.Sin(perpRad) * 5.2 * s);
        var wing2 = new Point(baseCenter.X - Math.Cos(perpRad) * 5.2 * s, baseCenter.Y - Math.Sin(perpRad) * 5.2 * s);

        var chev = new StreamGeometry();
        using (var g = chev.Open())
        {
            g.BeginFigure(wing1, false);
            g.LineTo(tip);
            g.LineTo(wing2);
            g.EndFigure(false);
        }
        ctx.DrawGeometry(null, new Pen(new SolidColorBrush(Color.Parse("#44474E")), 1.8, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), chev);
    }

    private void DrawKeycap(DrawingContext ctx, KeyDef k, double s, double ox, double oy, Func<Rect, Rect> mapRect)
    {
        bool down = IsKeyVisuallyDown(k.Key);
        bool sticky = _stickyKeys.Contains(k.Key);
        double radius = (k.Kind == CapKind.Pill ? 4.0 : 5.0) * s;

        var rawCap = mapRect(k.Bounds);
        var wellRect = rawCap.Inflate(1.0);
        ctx.DrawRectangle(WellBrush, null, wellRect, radius + 0.8, radius + 0.8);

        var cap = down ? rawCap.Translate(new Vector(0, Math.Max(1.0, Math.Round(1.2 * s)))) : rawCap;

        if (k.Kind is CapKind.Alpha or CapKind.Shift)
        {
            DrawModifierKeycap(ctx, k, cap, down, sticky, radius, s);
            return;
        }

        IBrush fill = (k.Kind, down) switch
        {
            (CapKind.Pill, false) => PillUp,
            (CapKind.Pill, true) => PillDn,
            (CapKind.Nav, false) => NavUp,
            (CapKind.Nav, true) => NavDn,
            (CapKind.SciGray, false) => SciUp,
            (CapKind.SciGray, true) => SciDn,
            (CapKind.WhiteNum, false) => WhiteUp,
            (CapKind.WhiteNum, true) => WhiteDn,
            (CapKind.OnDark, false) => OnUp,
            (CapKind.OnDark, true) => OnDn,
            _ => SciUp,
        };

        ctx.DrawRectangle(fill, sticky ? StickyRingPen : WellBorderPen, cap, radius, radius);
        if (!down)
        {
            ctx.DrawLine(TopSpecularPen, new Point(cap.Left + radius, cap.Top + 1.0), new Point(cap.Right - radius, cap.Top + 1.0));
        }

        bool hasSub = !string.IsNullOrEmpty(k.ShiftLabel) || !string.IsNullOrEmpty(k.AlphaLabel);
        var primaryBrush = new SolidColorBrush(InkDark);

        double primarySize = (k.Kind switch
        {
            CapKind.Pill => 12.0,
            CapKind.Nav => 12.5,
            CapKind.WhiteNum when k.Primary.Length == 1 => 17.5,
            CapKind.WhiteNum when k.Primary == "(−)" => 14.0,
            CapKind.WhiteNum => 12.0,
            CapKind.OnDark => 12.5,
            _ when k.Primary.Length > 5 => 11.2,
            _ => 12.5,
        }) * s;

        var primaryFont = k.Kind is CapKind.WhiteNum or CapKind.OnDark ? UiHeavyFont : UiBoldFont;
        var primaryFt = MakeText(k.Primary, primaryFont, primarySize, primaryBrush);

        double primaryY = hasSub
            ? cap.Top + (cap.Height * 0.58 - primaryFt.Height) * 0.5 + 1.0 * s
            : cap.Top + (cap.Height - primaryFt.Height) * 0.5;
        ctx.DrawText(primaryFt, new Point(Math.Round(cap.Left + (cap.Width - primaryFt.Width) * 0.5), Math.Round(primaryY)));

        if (!string.IsNullOrEmpty(k.ShiftLabel))
        {
            Color shiftColor = k.Kind == CapKind.Nav ? InkNavSub : (k.Kind == CapKind.OnDark ? Color.Parse("#133A63") : InkShiftBlue);
            var shiftFt = MakeText(k.ShiftLabel, UiMedFont, 10.2 * s, new SolidColorBrush(shiftColor));
            double sx = string.IsNullOrEmpty(k.AlphaLabel)
                ? cap.Left + (cap.Width - shiftFt.Width) * 0.5
                : cap.Left + 6.0 * s;
            ctx.DrawText(shiftFt, new Point(Math.Round(sx), Math.Round(cap.Bottom - shiftFt.Height - 2.5 * s)));
        }

        if (!string.IsNullOrEmpty(k.AlphaLabel))
        {
            var alphaFt = MakeText(k.AlphaLabel, UiBoldFont, 10.5 * s, new SolidColorBrush(InkAlphaTerracotta));
            ctx.DrawText(alphaFt, new Point(Math.Round(cap.Right - alphaFt.Width - 6.0 * s), Math.Round(cap.Bottom - alphaFt.Height - 2.5 * s)));
        }
    }

    private void DrawModifierKeycap(DrawingContext ctx, KeyDef k, Rect cap, bool down, bool sticky, double radius, double s)
    {
        bool isAlpha = k.Kind == CapKind.Alpha;
        ctx.DrawRectangle(down ? ModBottomDn : ModBottomUp, sticky ? StickyRingPen : WellBorderPen, cap, radius, radius);

        var barRect = new Rect(Math.Round(cap.Left + 2.5 * s), Math.Round(cap.Top + 2.5 * s), Math.Round(cap.Width - 5.0 * s), Math.Round(cap.Height * 0.48));
        ctx.DrawRectangle(isAlpha ? AlphaBarBrush : ShiftBarBrush, null, barRect, 3.0 * s, 3.0 * s);

        var topFt = MakeText(k.Primary, UiHeavyFont, 11.2 * s, new SolidColorBrush(Color.Parse("#F5F4F0")));
        ctx.DrawText(topFt, new Point(Math.Round(barRect.Left + (barRect.Width - topFt.Width) * 0.5), Math.Round(barRect.Top + (barRect.Height - topFt.Height) * 0.5)));

        if (!string.IsNullOrEmpty(k.ShiftLabel))
        {
            var botFt = MakeText(k.ShiftLabel, UiMedFont, 10.2 * s, new SolidColorBrush(InkDark));
            ctx.DrawText(botFt, new Point(Math.Round(cap.Left + (cap.Width - botFt.Width) * 0.5), Math.Round(cap.Bottom - botFt.Height - 2.5 * s)));
        }
    }

    // -------------------------------------------------------------------------
    // Clean 556 x 844 Key Layout (47 keycaps + 4 D-pad = 51 physical keys)
    // -------------------------------------------------------------------------

    private static KeyDef[] BuildKeyTable()
    {
        var list = new List<KeyDef>(47);
        const double left = 22.0;
        const double totalW = 512.0;

        // 1. Function Row: F1..F6
        Hp39Key[] fKeys = [Hp39Key.F1, Hp39Key.F2, Hp39Key.F3, Hp39Key.F4, Hp39Key.F5, Hp39Key.F6];
        const double fGap = 10.0;
        double fW = (totalW - fGap * 5) / 6.0;
        for (int i = 0; i < 6; i++)
        {
            list.Add(new KeyDef(fKeys[i], new Rect(left + i * (fW + fGap), 348, fW, 25), $"F{i + 1}", "", "", CapKind.Pill));
        }

        // 2. Navigation 2x3 Block on left (aligned with 3 columns next to circular D-pad)
        const double navGapX = 11.0;
        const double navGapY = 9.0;
        const double navW = 94.0;
        const double navH = 41.0;
        const double navY0 = 385.0;

        list.Add(new KeyDef(Hp39Key.Symb, new Rect(left + 0 * (navW + navGapX), navY0, navW, navH), "Symb", "Setup", "", CapKind.Nav));
        list.Add(new KeyDef(Hp39Key.Plot, new Rect(left + 1 * (navW + navGapX), navY0, navW, navH), "Plot", "Setup", "", CapKind.Nav));
        list.Add(new KeyDef(Hp39Key.Num, new Rect(left + 2 * (navW + navGapX), navY0, navW, navH), "Num", "Setup", "", CapKind.Nav));

        double navY1 = navY0 + navH + navGapY;
        list.Add(new KeyDef(Hp39Key.Home, new Rect(left + 0 * (navW + navGapX), navY1, navW, navH), "Home", "Modes", "", CapKind.Nav));
        list.Add(new KeyDef(Hp39Key.Apps, new Rect(left + 1 * (navW + navGapX), navY1, navW, navH), "Apps", "Info", "", CapKind.Nav));
        list.Add(new KeyDef(Hp39Key.Views, new Rect(left + 2 * (navW + navGapX), navY1, navW, navH), "Views", "Help", "", CapKind.Nav));

        // 3. Scientific 3x5 Grid
        const double colGap = 10.5;
        double colW = (totalW - colGap * 4) / 5.0; // 94.0 px
        const double sciH = 39.0;
        const double sciGapY = 8.0;
        const double sciY0 = 490.0;

        (Hp39Key Key, string P, string S, string A, CapKind K)[,] sci =
        {
            {
                (Hp39Key.Vars, "Vars", "Chars", "A", CapKind.SciGray),
                (Hp39Key.Math, "Math", "Cmds", "B", CapKind.SciGray),
                (Hp39Key.Abc, "a b/c", "# i ‖", "C", CapKind.SciGray),
                (Hp39Key.XtThetaN, "X,T,θ,N", "ΣSEX", "D", CapKind.SciGray),
                (Hp39Key.Backspace, "←", "Clear", "", CapKind.SciGray),
            },
            {
                (Hp39Key.Sin, "SIN", "ASIN", "E", CapKind.SciGray),
                (Hp39Key.Cos, "COS", "ACOS", "F", CapKind.SciGray),
                (Hp39Key.Tan, "TAN", "ATAN", "G", CapKind.SciGray),
                (Hp39Key.Ln, "LN", "eˣ", "H", CapKind.SciGray),
                (Hp39Key.Log, "LOG", "10ˣ", "I", CapKind.SciGray),
            },
            {
                (Hp39Key.X2, "x²", "√", "J", CapKind.SciGray),
                (Hp39Key.Xy, "xʸ", "ˣ√", "K", CapKind.SciGray),
                (Hp39Key.LeftParen, "(", "Copy", "L", CapKind.SciGray),
                (Hp39Key.RightParen, ")", "Paste", "M", CapKind.SciGray),
                (Hp39Key.Divide, "÷", "x⁻¹", "N", CapKind.WhiteNum),
            },
        };

        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 5; c++)
            {
                var item = sci[r, c];
                var rect = new Rect(left + c * (colW + colGap), sciY0 + r * (sciH + sciGapY), colW, sciH);
                list.Add(new KeyDef(item.Key, rect, item.P, item.S, item.A, item.K));
            }
        }

        // 4. Lower 4x5 Numeric & Modifier Grid
        const double numH = 42.0;
        const double numGapY = 8.5;
        const double numY0 = 635.0;

        (Hp39Key Key, string P, string S, string A, CapKind K)[,] num =
        {
            {
                (Hp39Key.Comma, ",", "Mem", "O", CapKind.SciGray),
                (Hp39Key.Num7, "7", "List", "P", CapKind.WhiteNum),
                (Hp39Key.Num8, "8", "{", "Q", CapKind.WhiteNum),
                (Hp39Key.Num9, "9", "}", "R", CapKind.WhiteNum),
                (Hp39Key.Multiply, "×", "!", "S", CapKind.WhiteNum),
            },
            {
                (Hp39Key.Alpha, "ALPHA", "alpha", "", CapKind.Alpha),
                (Hp39Key.Num4, "4", "Matrix", "T", CapKind.WhiteNum),
                (Hp39Key.Num5, "5", "[", "U", CapKind.WhiteNum),
                (Hp39Key.Num6, "6", "]", "V", CapKind.WhiteNum),
                (Hp39Key.Subtract, "−", "∠", "W", CapKind.WhiteNum),
            },
            {
                (Hp39Key.Shift, "SHIFT", "", "", CapKind.Shift),
                (Hp39Key.Num1, "1", "Prgm", "X", CapKind.WhiteNum),
                (Hp39Key.Num2, "2", "i", "Y", CapKind.WhiteNum),
                (Hp39Key.Num3, "3", "π", "Z", CapKind.WhiteNum),
                (Hp39Key.Add, "+", "Σ", "", CapKind.WhiteNum),
            },
            {
                (Hp39Key.On, "ON/C", "OFF", "", CapKind.OnDark),
                (Hp39Key.Num0, "0", "Notes", "\"", CapKind.WhiteNum),
                (Hp39Key.Dot, ".", "=", ":", CapKind.WhiteNum),
                (Hp39Key.Negative, "(−)", "ABS", ";", CapKind.WhiteNum),
                (Hp39Key.Enter, "ENTER", "ANS", "", CapKind.WhiteNum),
            },
        };

        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 5; c++)
            {
                var item = num[r, c];
                var rect = new Rect(left + c * (colW + colGap), numY0 + r * (numH + numGapY), colW, numH);
                list.Add(new KeyDef(item.Key, rect, item.P, item.S, item.A, item.K));
            }
        }

        return [.. list];
    }

    private static FormattedText MakeText(string text, Typeface tf, double size, IBrush brush) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, tf, size, brush);

    private static LinearGradientBrush MakeVGrad(string c0, string c1, string c2) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.Parse(c0), 0.0),
            new GradientStop(Color.Parse(c1), 0.55),
            new GradientStop(Color.Parse(c2), 1.0),
        ],
    };

    private static LinearGradientBrush MakeHGrad(string c0, string c1, string c2) => new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 0, RelativeUnit.Relative),
        GradientStops =
        [
            new GradientStop(Color.Parse(c0), 0.0),
            new GradientStop(Color.Parse(c1), 0.5),
            new GradientStop(Color.Parse(c2), 1.0),
        ],
    };
}
