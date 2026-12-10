using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using EcgCalipers.Core;

namespace EcgCalipers.App;

/// <summary>
/// Live QTc readout. Watches the RR and QT calipers and updates as they are dragged; no Calculate button.
/// The preferred formula is shown large, the other three beside it. Drag the panel by its header.
/// </summary>
public sealed class QtcPanel : Border
{
    private readonly TextBlock _rr = Value(), _hr = Value(), _qt = Value(), _pr = Value(), _qrs = Value();
    private readonly TextBlock _title = new() { Text = "QTc", FontWeight = FontWeights.Bold, Foreground = Ink, Margin = new Thickness(0, 0, 0, 4) };
    private DockPanel? _prRow, _qrsRow;
    private readonly TextBlock _headName = new() { FontSize = 12, Foreground = Muted };
    private readonly TextBlock _headValue = new() { FontSize = 30, FontWeight = FontWeights.SemiBold, Foreground = Ink };
    private readonly StackPanel _others = new() { Margin = new Thickness(0, 4, 0, 6) };
    private readonly TextBlock _beatsHint = new() { FontSize = 11, Foreground = Muted, TextWrapping = TextWrapping.Wrap };
    private Point? _dragFrom;
    private Thickness _marginAtDrag;

    private static readonly Brush Ink = Frozen(Color.FromRgb(0x26, 0x32, 0x38));
    private static readonly Brush Muted = Frozen(Color.FromRgb(0x60, 0x7D, 0x8B));

    public event EventHandler? CopyRequested;

    public QtcPanel()
    {
        Background = Frozen(Color.FromArgb(245, 255, 255, 255));
        BorderBrush = Frozen(Color.FromRgb(0xB0, 0xBE, 0xC5));
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12, 8, 12, 10);
        Width = 200;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(0, 10, 10, 0);
        Visibility = Visibility.Collapsed;
        Cursor = Cursors.SizeAll;

        var stack = new StackPanel();
        stack.Children.Add(_title);
        stack.Children.Add(Row("RR", _rr, CaliperLayer.ColourOf(new Caliper { Role = CaliperRole.RR })));
        stack.Children.Add(Row("Heart rate", _hr, null));
        _prRow = Row("PR", _pr, CaliperLayer.ColourOf(new Caliper { Role = CaliperRole.PR }));
        _qrsRow = Row("QRS", _qrs, CaliperLayer.ColourOf(new Caliper { Role = CaliperRole.QRS }));
        _prRow.Visibility = _qrsRow.Visibility = Visibility.Collapsed;
        stack.Children.Add(_prRow);
        stack.Children.Add(_qrsRow);
        stack.Children.Add(Row("QT", _qt, CaliperLayer.ColourOf(new Caliper { Role = CaliperRole.QT })));
        stack.Children.Add(new Border { Height = 1, Background = Frozen(Color.FromRgb(0xCF, 0xD8, 0xDC)), Margin = new Thickness(0, 6, 0, 4) });
        stack.Children.Add(_headName);
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(_headValue);
        head.Children.Add(new TextBlock { Text = " msec", Foreground = Muted, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 6) });
        stack.Children.Add(head);
        stack.Children.Add(_others);

        var copy = new Button { Content = "Copy  (Ctrl+C)", Padding = new Thickness(8, 3, 8, 3), Focusable = false, Cursor = Cursors.Hand };
        copy.Click += (_, _) => CopyRequested?.Invoke(this, EventArgs.Empty);
        stack.Children.Add(copy);
        stack.Children.Add(_beatsHint);
        _beatsHint.Margin = new Thickness(0, 6, 0, 0);
        Child = stack;
    }

    public void Update(QtcReadout? r, QtcFormula preferred, string? emptyReason = null)
    {
        if (r is null)
        {
            _rr.Text = _hr.Text = _qt.Text = "–";
            _headName.Text = emptyReason ?? "Not calibrated";
            _headValue.Text = "–";
            _others.Visibility = Visibility.Collapsed;
            return;
        }
        bool full = r.PrMs is not null || r.QrsMs is not null;
        _title.Text = full ? "Intervals" : "QTc";
        _prRow!.Visibility = r.PrMs is null ? Visibility.Collapsed : Visibility.Visible;
        _qrsRow!.Visibility = r.QrsMs is null ? Visibility.Collapsed : Visibility.Visible;
        if (r.PrMs is { } pr) _pr.Text = $"{pr:0} ms";
        if (r.QrsMs is { } qrs) _qrs.Text = $"{qrs:0} ms";
        _rr.Text = r.Beats > 1 ? $"{r.RrMs:0} ms (×{r.Beats})" : $"{r.RrMs:0} ms";
        _hr.Text = $"{r.HeartRate:0} bpm";
        _qt.Text = $"{r.QtMs:0} ms";
        _headName.Text = $"{Qtc.Abbrev(preferred)} ({preferred})";
        _headValue.Text = $"{r.Get(preferred):0}";
        var others = Enum.GetValues<QtcFormula>().Where(f => f != preferred).ToList();
        EnsureOtherRows(others.Count);
        for (int i = 0; i < others.Count; i++)
        {
            _otherNames[i].Text = others[i].ToString();
            _otherValues[i].Text = $"{r.Get(others[i]):0}";
        }
        _others.Visibility = Visibility.Visible;
        _beatsHint.Text = r.Beats > 1
            ? $"RR caliper spans {r.Beats} beats; RR is the mean. Press 1 for a single beat."
            : "Irregular rhythm? Stretch RR over several beats and press 2–9.";
    }

    private readonly List<TextBlock> _otherNames = new(), _otherValues = new();

    private void EnsureOtherRows(int n)
    {
        while (_otherNames.Count < n)
        {
            var row = new DockPanel();
            var v = new TextBlock { Foreground = Ink, FontWeight = FontWeights.SemiBold };
            var name = new TextBlock { Foreground = Muted };
            DockPanel.SetDock(v, Dock.Right);
            row.Children.Add(v);
            row.Children.Add(name);
            _others.Children.Add(row);
            _otherNames.Add(name);
            _otherValues.Add(v);
        }
    }

    // Drag the panel out of the way of the tracing.
    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Parent is not FrameworkElement parent) return;
        var topLeft = TranslatePoint(new Point(0, 0), parent);
        HorizontalAlignment = HorizontalAlignment.Left;
        Margin = new Thickness(topLeft.X, topLeft.Y, 0, 0);
        _marginAtDrag = Margin;
        _dragFrom = e.GetPosition(parent);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_dragFrom is not { } from || Parent is not FrameworkElement parent) return;
        var p = e.GetPosition(parent);
        double x = Math.Clamp(_marginAtDrag.Left + p.X - from.X, 0, Math.Max(0, parent.ActualWidth - ActualWidth));
        double y = Math.Clamp(_marginAtDrag.Top + p.Y - from.Y, 0, Math.Max(0, parent.ActualHeight - ActualHeight));
        Margin = new Thickness(x, y, 0, 0);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        _dragFrom = null;
        ReleaseMouseCapture();
    }

    private static TextBlock Value() => new() { FontWeight = FontWeights.SemiBold, Foreground = Ink };

    private static DockPanel Row(string label, TextBlock value, Color? swatch)
    {
        var row = new DockPanel { Margin = new Thickness(0, 1, 0, 1) };
        DockPanel.SetDock(value, Dock.Right);
        row.Children.Add(value);
        var name = new StackPanel { Orientation = Orientation.Horizontal };
        if (swatch is { } s)
            name.Children.Add(new Border { Width = 10, Height = 3, Background = Frozen(s), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
        name.Children.Add(new TextBlock { Text = label, Foreground = Muted });
        row.Children.Add(name);
        return row;
    }

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
