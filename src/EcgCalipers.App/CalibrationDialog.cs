using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using EcgCalipers.Core;

namespace EcgCalipers.App;

/// <summary>
/// Manual calibration, as in EP Calipers: the selected caliper spans a known interval.
/// Used when auto-detection isn't confident, or to override it.
/// </summary>
public sealed class CalibrationDialog : Window
{
    /// <summary>msec for a time caliper, mV for an amplitude caliper.</summary>
    public double Value { get; private set; }

    private readonly RadioButton _opt1, _opt2, _custom;
    private readonly TextBox _customBox;
    private readonly double _v1, _v2;

    public CalibrationDialog(CaliperKind kind, double spanPoints)
    {
        Title = "Calibrate";
        SizeToContent = SizeToContent.WidthAndHeight;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        Topmost = true;

        bool time = kind == CaliperKind.Time;
        string unit = time ? "msec" : "mV";
        (_v1, _v2) = time ? (1000.0, 200.0) : (1.0, 0.5);

        var stack = new StackPanel { Margin = new Thickness(16), MinWidth = 300 };
        stack.Children.Add(new TextBlock
        {
            Text = $"The selected caliper spans {spanPoints:0.0} pts.\nWhat does that span measure?",
            Margin = new Thickness(0, 0, 0, 10),
        });
        _opt1 = new RadioButton { Content = time ? "1000 msec (5 large boxes)" : "1 mV (2 large boxes)", IsChecked = true, Margin = new Thickness(0, 2, 0, 2) };
        _opt2 = new RadioButton { Content = time ? "200 msec (1 large box)" : "0.5 mV (1 large box)", Margin = new Thickness(0, 2, 0, 2) };
        _custom = new RadioButton { Content = "Custom:", VerticalAlignment = VerticalAlignment.Center };
        _customBox = new TextBox { Width = 70, Margin = new Thickness(6, 0, 6, 0) };
        _customBox.GotKeyboardFocus += (_, _) => _custom.IsChecked = true;
        var customRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        customRow.Children.Add(_custom);
        customRow.Children.Add(_customBox);
        customRow.Children.Add(new TextBlock { Text = unit, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(_opt1);
        stack.Children.Add(_opt2);
        stack.Children.Add(customRow);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "Calibrate", IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 80 };
        ok.Click += (_, _) => Accept();
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        Content = stack;
    }

    private void Accept()
    {
        double v;
        if (_opt1.IsChecked == true) v = _v1;
        else if (_opt2.IsChecked == true) v = _v2;
        else if (!double.TryParse(_customBox.Text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v) || v <= 0)
        {
            MessageBox.Show(this, "Enter a positive number.", "Calibrate", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Value = v;
        DialogResult = true;
    }
}
