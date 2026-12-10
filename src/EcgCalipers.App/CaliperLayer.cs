using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using EcgCalipers.Core;

namespace EcgCalipers.App;

public enum CaliperPart { None, Bar1, Bar2, Cross }

/// <summary>
/// Draws the calipers, march-out lines and grid tick marks, and handles dragging.
/// All coordinates are WPF device-independent units ("points"), relative to this element.
/// </summary>
public sealed class CaliperLayer : FrameworkElement
{
    private const double BarGrab = 5, CrossGrab = 6;

    public List<Caliper> Calipers { get; } = new();
    public Caliper? Selected { get; private set; }
    public CaliperPart SelectedPart { get; private set; } = CaliperPart.Cross;
    public bool IsDragging => _drag != null;

    private Calibration _calibration = Calibration.None;
    public Calibration Calibration
    {
        get => _calibration;
        set { _calibration = value; InvalidateVisual(); }
    }

    private bool _unverified;
    /// <summary>The calibration can't currently be confirmed (grid lost): readings are flagged with "?".</summary>
    public bool Unverified
    {
        get => _unverified;
        set { if (_unverified != value) { _unverified = value; InvalidateVisual(); } }
    }

    private bool _showTicks = true;
    public bool ShowTicks { get => _showTicks; set { _showTicks = value; InvalidateVisual(); } }

    // Detected grid in this element's coordinates (points).
    private double _gridX, _gridY, _phaseX, _phaseY;
    public bool GridLocked => _gridX > 0 && _gridY > 0;

    /// <summary>Raised whenever a caliper is added, removed, moved or selected.</summary>
    public event EventHandler? Changed;

    /// <summary>Raised when a caliper is right-clicked (the window shows its menu).</summary>
    public event EventHandler<Caliper>? ContextRequested;

    private Caliper? _drag;
    private CaliperPart _dragPart;
    private Point _dragStart;
    private double _b1, _b2, _cr;
    private readonly Dictionary<Caliper, Rect> _labelRects = new();

    private static readonly Typeface LabelFace = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
    private static readonly Brush LabelBack = Freeze(new SolidColorBrush(Color.FromArgb(235, 255, 255, 255)));
    private static readonly Pen TickPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromArgb(200, 0x00, 0x7A, 0xCC))), 1.5));

    public CaliperLayer()
    {
        Focusable = true;
        ClipToBounds = true;
        FocusVisualStyle = null;
    }

    // ------------------------------------------------------------ grid ticks

    public void SetGrid(double spacingX, double spacingY, double phaseX, double phaseY)
    {
        _gridX = spacingX; _gridY = spacingY; _phaseX = phaseX; _phaseY = phaseY;
        InvalidateVisual();
    }

    public void ClearGrid()
    {
        _gridX = _gridY = 0;
        InvalidateVisual();
    }

    // ------------------------------------------------------------ caliper management

    public void Add(Caliper c)
    {
        Calipers.Add(c);
        Select(c, CaliperPart.Cross);
    }

    public void Remove(Caliper c)
    {
        Calipers.Remove(c);
        _labelRects.Remove(c);
        if (Selected == c) Selected = Calipers.LastOrDefault();
        RaiseChanged();
    }

    public void Select(Caliper? c, CaliperPart part)
    {
        Selected = c;
        SelectedPart = c is null ? CaliperPart.None : part;
        RaiseChanged();
    }

    public void SelectNext()
    {
        if (Calipers.Count == 0) return;
        int i = Selected is null ? -1 : Calipers.IndexOf(Selected);
        Select(Calipers[(i + 1) % Calipers.Count], CaliperPart.Cross);
    }

    /// <summary>Arrow-key nudge in screen axes. A selected bar moves alone; the crossbar moves the whole caliper.</summary>
    public void Nudge(double dx, double dy)
    {
        var c = Selected;
        if (c is null) return;
        double along = c.Kind == CaliperKind.Time ? dx : dy;
        double across = c.Kind == CaliperKind.Time ? dy : dx;
        switch (SelectedPart)
        {
            case CaliperPart.Bar1: c.Bar1 += along; c.Cross += across; break;
            case CaliperPart.Bar2: c.Bar2 += along; c.Cross += across; break;
            default: c.Move(along, across); break;
        }
        ClampCross(c);
        RaiseChanged();
    }

    public void RaiseChanged()
    {
        InvalidateVisual();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------ mouse

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        var p = e.GetPosition(this);
        var (c, part) = HitTestCaliper(p);
        Select(c, part);
        if (c != null)
        {
            _drag = c; _dragPart = part; _dragStart = p;
            _b1 = c.Bar1; _b2 = c.Bar2; _cr = c.Cross;
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var p = e.GetPosition(this);
        if (_drag is { } c)
        {
            double dx = p.X - _dragStart.X, dy = p.Y - _dragStart.Y;
            double along = c.Kind == CaliperKind.Time ? dx : dy;
            double across = c.Kind == CaliperKind.Time ? dy : dx;
            switch (_dragPart)
            {
                case CaliperPart.Bar1: c.Bar1 = _b1 + along; break;
                case CaliperPart.Bar2: c.Bar2 = _b2 + along; break;
                default:
                    c.Bar1 = _b1 + along; c.Bar2 = _b2 + along; c.Cross = _cr + across;
                    break;
            }
            ClampCross(c);
            RaiseChanged();
            return;
        }

        var (hit, part) = HitTestCaliper(p);
        Cursor = hit is null ? null
               : part == CaliperPart.Cross ? Cursors.SizeAll
               : hit.Kind == CaliperKind.Time ? Cursors.SizeWE : Cursors.SizeNS;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (_drag != null)
        {
            _drag = null;
            ReleaseMouseCapture();
            RaiseChanged();
        }
    }

    protected override void OnLostMouseCapture(MouseEventArgs e) => _drag = null;

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        var (c, part) = HitTestCaliper(e.GetPosition(this));
        if (c is null) return;
        Select(c, part);
        ContextRequested?.Invoke(this, c);
        e.Handled = true;
    }

    private (Caliper? c, CaliperPart part) HitTestCaliper(Point p)
    {
        for (int i = Calipers.Count - 1; i >= 0; i--)
        {
            var c = Calipers[i];
            double along = c.Kind == CaliperKind.Time ? p.X : p.Y;
            double across = c.Kind == CaliperKind.Time ? p.Y : p.X;
            double d1 = Math.Abs(along - c.Bar1), d2 = Math.Abs(along - c.Bar2);
            if (Math.Min(d1, d2) <= BarGrab) return (c, d1 <= d2 ? CaliperPart.Bar1 : CaliperPart.Bar2);
            if (Math.Abs(across - c.Cross) <= CrossGrab && along >= c.Low - 2 && along <= c.High + 2) return (c, CaliperPart.Cross);
            if (_labelRects.TryGetValue(c, out var r) && r.Contains(p)) return (c, CaliperPart.Cross);
        }
        return (null, CaliperPart.None);
    }

    private void ClampCross(Caliper c)
    {
        double limit = c.Kind == CaliperKind.Time ? ActualHeight : ActualWidth;
        if (limit > 20) c.Cross = Math.Clamp(c.Cross, 10, limit - 10);
    }

    // ------------------------------------------------------------ drawing

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h)); // makes the whole area clickable
        double pxPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        if (ShowTicks && GridLocked) DrawTicks(dc, w, h);

        foreach (var c in Calipers.Where(c => c.MarchOut && c.Kind == CaliperKind.Time))
            DrawMarchOut(dc, c, w, h);

        _labelRects.Clear();
        foreach (var c in Calipers)
            DrawCaliper(dc, c, w, h, pxPerDip);
    }

    private void DrawTicks(DrawingContext dc, double w, double h)
    {
        const double len = 9;
        if (_gridX >= 4)
            for (double x = _phaseX % _gridX; x <= w; x += _gridX)
            {
                dc.DrawLine(TickPen, new Point(x, 0), new Point(x, len));
                dc.DrawLine(TickPen, new Point(x, h - len), new Point(x, h));
            }
        if (_gridY >= 4)
            for (double y = _phaseY % _gridY; y <= h; y += _gridY)
            {
                dc.DrawLine(TickPen, new Point(0, y), new Point(len, y));
                dc.DrawLine(TickPen, new Point(w - len, y), new Point(w, y));
            }
    }

    private static void DrawMarchOut(DrawingContext dc, Caliper c, double w, double h)
    {
        double interval = c.Span / c.Beats;
        if (interval < 3) return;
        var pen = ToolsFor(ColourOf(c)).March;
        double start = c.Low - Math.Floor(c.Low / interval) * interval;
        for (double x = start; x <= w; x += interval)
        {
            if (Math.Abs(x - c.Bar1) < 0.5 || Math.Abs(x - c.Bar2) < 0.5) continue;
            dc.DrawLine(pen, new Point(x, 0), new Point(x, h));
        }
    }

    private void DrawCaliper(DrawingContext dc, Caliper c, double w, double h, double pxPerDip)
    {
        bool sel = c == Selected;
        var tools = ToolsFor(ColourOf(c));
        var brush = tools.Brush;
        var pen = sel ? tools.Selected : tools.Normal;
        Pen BarPen(CaliperPart part) => sel && SelectedPart == part ? tools.Heavy : pen;

        string text = Unverified ? "? " + c.Label(Calibration) : c.Label(Calibration);
        var ft = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, LabelFace, 12.5, brush, pxPerDip);

        if (c.Kind == CaliperKind.Time)
        {
            double y = c.Cross;
            dc.DrawLine(BarPen(CaliperPart.Bar1), new Point(c.Bar1, 0), new Point(c.Bar1, h));
            dc.DrawLine(BarPen(CaliperPart.Bar2), new Point(c.Bar2, 0), new Point(c.Bar2, h));
            dc.DrawLine(BarPen(CaliperPart.Cross), new Point(c.Bar1, y), new Point(c.Bar2, y));
            if (sel)
            {
                dc.DrawEllipse(brush, null, new Point(c.Bar1, y), 3, 3);
                dc.DrawEllipse(brush, null, new Point(c.Bar2, y), 3, 3);
            }
            double lx = (c.Bar1 + c.Bar2) / 2 - ft.Width / 2;
            double ly = y - ft.Height - 6;
            if (ly < 2) ly = y + 6;
            DrawLabel(dc, c, ft, lx, ly, pen);
        }
        else
        {
            double x = c.Cross;
            dc.DrawLine(BarPen(CaliperPart.Bar1), new Point(0, c.Bar1), new Point(w, c.Bar1));
            dc.DrawLine(BarPen(CaliperPart.Bar2), new Point(0, c.Bar2), new Point(w, c.Bar2));
            dc.DrawLine(BarPen(CaliperPart.Cross), new Point(x, c.Bar1), new Point(x, c.Bar2));
            if (sel)
            {
                dc.DrawEllipse(brush, null, new Point(x, c.Bar1), 3, 3);
                dc.DrawEllipse(brush, null, new Point(x, c.Bar2), 3, 3);
            }
            double lx = x + 8;
            if (lx + ft.Width > w - 4) lx = x - 8 - ft.Width;
            double ly = (c.Bar1 + c.Bar2) / 2 - ft.Height / 2;
            DrawLabel(dc, c, ft, lx, ly, pen);
        }
    }

    private void DrawLabel(DrawingContext dc, Caliper c, FormattedText ft, double x, double y, Pen border)
    {
        var r = new Rect(x - 5, y - 2, ft.Width + 10, ft.Height + 4);
        dc.DrawRoundedRectangle(Unverified ? UnverifiedBack : LabelBack, Unverified ? UnverifiedPen : border, r, 4, 4);
        dc.DrawText(ft, new Point(x, y));
        _labelRects[c] = r;
    }

    public static Color ColourOf(Caliper c) => c.Kind == CaliperKind.Amplitude
        ? Color.FromRgb(0xE6, 0x51, 0x00)          // orange
        : c.Role switch
        {
            CaliperRole.RR => Color.FromRgb(0x00, 0x79, 0x6B), // teal
            CaliperRole.QT => Color.FromRgb(0xAD, 0x14, 0x57), // magenta
            CaliperRole.PR => Color.FromRgb(0x6A, 0x1B, 0x9A), // purple
            CaliperRole.QRS => Color.FromRgb(0x5D, 0x40, 0x37), // brown
            _ => Color.FromRgb(0x15, 0x65, 0xC0),              // blue
        };

    private static readonly Brush UnverifiedBack = Freeze(new SolidColorBrush(Color.FromArgb(240, 0xFF, 0xF3, 0xCD)));
    private static readonly Pen UnverifiedPen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(0xE6, 0x51, 0x00))), 1.6) { DashStyle = DashStyles.Dash });

    /// <summary>Brushes and pens per caliper colour, made once (dragging redraws many times a second).</summary>
    private sealed record Tools(Brush Brush, Pen Normal, Pen Selected, Pen Heavy, Pen March);
    private static readonly Dictionary<Color, Tools> ToolCache = new();

    private static Tools ToolsFor(Color colour)
    {
        if (ToolCache.TryGetValue(colour, out var t)) return t;
        var brush = Freeze(new SolidColorBrush(colour));
        var faint = Freeze(new SolidColorBrush(Color.FromArgb(150, colour.R, colour.G, colour.B)));
        t = new Tools(brush, Freeze(new Pen(brush, 1.2)), Freeze(new Pen(brush, 1.6)), Freeze(new Pen(brush, 2.4)),
                      Freeze(new Pen(faint, 1) { DashStyle = DashStyles.Dash }));
        return ToolCache[colour] = t;
    }

    private static T Freeze<T>(T f) where T : Freezable { f.Freeze(); return f; }
}
