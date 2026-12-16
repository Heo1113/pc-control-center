using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace Iron.App.Views;

/// <summary>Fit the full identified name first, then the executable. The tooltip, search index
/// and UI Automation retain the entire identity even when this text is abbreviated.</summary>
public sealed class ProcessLabel : Decorator
{
    public static readonly DependencyProperty FullNameProperty = Label(nameof(FullName));
    public static readonly DependencyProperty FallbackProperty = Label(nameof(Fallback));
    public static readonly DependencyProperty AbbreviatedProperty =
        DependencyProperty.Register(nameof(Abbreviated), typeof(bool), typeof(ProcessLabel), new PropertyMetadata(false));

    private static DependencyProperty Label(string name) => DependencyProperty.Register(name, typeof(string), typeof(ProcessLabel),
        new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsMeasure));

    public string? FullName { get => (string?)GetValue(FullNameProperty); set => SetValue(FullNameProperty, value); }
    public string? Fallback { get => (string?)GetValue(FallbackProperty); set => SetValue(FallbackProperty, value); }
    public bool Abbreviated { get => (bool)GetValue(AbbreviatedProperty); private set => SetValue(AbbreviatedProperty, value); }

    private string? _lastFull;
    private string? _lastShort;
    private double _lastWidth = double.NaN;
    private double _lastFontSize = double.NaN;
    private FontWeight _lastFontWeight;
    private System.Windows.Media.FontFamily? _lastFontFamily;
    private string _cachedText = "";
    private bool _cachedAbbreviated;

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not TextBlock text)
        {
            return default;
        }

        var unconstrained = new Size(double.PositiveInfinity, constraint.Height);
        var full = FullName ?? "";
        var shortName = string.IsNullOrWhiteSpace(Fallback) ? full : Fallback;
        var fontSize = text.FontSize;
        var fontWeight = text.FontWeight;
        var fontFamily = text.FontFamily;

        if (_lastFull == full && _lastShort == shortName && _lastWidth == constraint.Width
            && _lastFontSize == fontSize && _lastFontWeight == fontWeight && Equals(_lastFontFamily, fontFamily))
        {
            if (!string.Equals(text.Text, _cachedText, StringComparison.Ordinal))
            {
                text.Text = _cachedText;
            }

            if (!text.IsMeasureValid)
            {
                text.Measure(unconstrained);
            }

            if (Abbreviated != _cachedAbbreviated)
            {
                Abbreviated = _cachedAbbreviated;
            }

            return text.DesiredSize;
        }

        bool Fits(string value)
        {
            text.Text = value;
            text.Measure(unconstrained);
            return text.DesiredSize.Width + 2 <= constraint.Width;
        }

        if (!Fits(full) && !Fits(shortName))
        {
            var stem = shortName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? shortName[..^4] : shortName;
            if (!Fits(stem))
            {
                var starts = StringInfo.ParseCombiningCharacters(stem);
                var low = 0;
                var high = starts.Length;
                while (low + 1 < high)
                {
                    var middle = (low + high) / 2;
                    if (Fits(stem[..starts[middle]] + "…"))
                    {
                        low = middle;
                    }
                    else
                    {
                        high = middle;
                    }
                }
                if (starts.Length > 0 && !Fits(stem[..starts[low]] + "…"))
                {
                    Fits("");
                }
            }
        }

        _lastFull = full;
        _lastShort = shortName;
        _lastWidth = constraint.Width;
        _lastFontSize = fontSize;
        _lastFontWeight = fontWeight;
        _lastFontFamily = fontFamily;
        _cachedText = text.Text;
        _cachedAbbreviated = text.Text != full;
        if (Abbreviated != _cachedAbbreviated)
        {
            Abbreviated = _cachedAbbreviated;
        }

        return text.DesiredSize;
    }
}
