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

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is not TextBlock text)
        {
            return default;
        }

        var unconstrained = new Size(double.PositiveInfinity, constraint.Height);
        bool Fits(string value)
        {
            text.Text = value;
            text.Measure(unconstrained);
            return text.DesiredSize.Width + 2 <= constraint.Width;
        }

        var full = FullName ?? "";
        var shortName = string.IsNullOrWhiteSpace(Fallback) ? full : Fallback;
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

        Abbreviated = text.Text != full;
        return text.DesiredSize;
    }
}
