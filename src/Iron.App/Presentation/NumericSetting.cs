using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Iron.App.Presentation;

/// <summary>
/// A number typed by the user (UI thresholds, tariff, interval). The text is checked as it is typed: a valid value is
/// applied at once, anything else (not a number, out of range, too many decimals) shows why and keeps the last valid
/// value in effect, so an invalid entry never reaches the screen logic.
/// An optional setting (<see cref="Optional"/>, the tariff) starts unset: an empty text is valid and means "not set"
/// (<see cref="IsSet"/> false, <see cref="Current"/> null), so no value is ever assumed for it.
/// </summary>
public sealed partial class NumericSetting : ObservableObject
{
    private readonly Action<double>? _applied;
    private bool _syncing;

    /// <summary>An optional setting: unset until the user enters a value; clearing the text unsets it again.</summary>
    public static NumericSetting Optional(string label, string unit, double min, double max, int decimals, Action<double>? applied = null)
        => new(label, unit, min, max, min, decimals, applied, allowUnset: true);

    public NumericSetting(string label, string unit, double min, double max, double defaultValue, int decimals, Action<double>? applied = null)
        : this(label, unit, min, max, defaultValue, decimals, applied, allowUnset: false)
    {
    }

    private NumericSetting(string label, string unit, double min, double max, double defaultValue, int decimals, Action<double>? applied, bool allowUnset)
    {
        if (min > max || defaultValue < min || defaultValue > max || decimals < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultValue));
        }

        Label = label;
        Unit = unit;
        Min = min;
        Max = max;
        Default = defaultValue;
        Decimals = decimals;
        _applied = applied;
        AllowUnset = allowUnset;
        IsSet = !allowUnset;
        Value = defaultValue;
        _syncing = true;
        Text = allowUnset ? "" : Format(defaultValue);
        _syncing = false;
    }

    /// <summary>An empty text is valid and means "not set" (the tariff).</summary>
    public bool AllowUnset { get; }

    /// <summary>False only for an optional setting the user has not entered (or cleared).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Current), nameof(ShowUnsetHint))]
    public partial bool IsSet { get; private set; }

    /// <summary>The value in effect, or null when an optional setting is not set.</summary>
    public double? Current => IsSet ? Value : null;

    /// <summary>The input shows the "미설정" hint (optional and empty).</summary>
    public bool ShowUnsetHint => AllowUnset && !IsSet;

    public string Label { get; }
    public string Unit { get; }
    public double Min { get; }
    public double Max { get; }
    public double Default { get; }
    public int Decimals { get; }

    /// <summary>The value in effect (always within range).</summary>
    public double Value
    {
        get;
        private set => SetProperty(ref field, value);
    }

    public string RangeText => $"{Format(Min)}~{Format(Max)}{(Unit.Length > 0 ? " " + Unit : "")}";

    [ObservableProperty] public partial string Text { get; set; }

    /// <summary>Why the current text is not applied; null when it is.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string? Error { get; private set; }

    public bool HasError => Error is not null;

    public string Format(double value) => value.ToString(Decimals == 0 ? "0" : "0." + new string('0', Decimals), CultureInfo.InvariantCulture);

    /// <summary>Checks a text without applying it.</summary>
    public string? Validate(string? text, out double value)
    {
        value = double.NaN;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return AllowUnset ? null : $"값을 입력하세요 ({RangeText}).";
        }

        if (!double.TryParse(trimmed, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed)
            || !double.IsFinite(parsed))
        {
            return $"숫자로 입력하세요 ({RangeText}).";
        }

        var dot = trimmed.IndexOf('.');
        var decimals = dot < 0 ? 0 : trimmed.Length - dot - 1;
        if (decimals > Decimals)
        {
            return Decimals == 0 ? $"정수로 입력하세요 ({RangeText})." : $"소수점 {Decimals}자리까지 입력하세요 ({RangeText}).";
        }

        if (parsed < Min || parsed > Max)
        {
            return $"허용 범위 {RangeText}를 벗어났습니다. 이전 값 {Format(Value)}{UnitSuffix}을(를) 유지합니다.";
        }

        value = parsed;
        return null;
    }

    /// <summary>Back to the default (an optional setting: back to "not set").</summary>
    [RelayCommand]
    public void ResetToDefault()
    {
        if (AllowUnset)
        {
            Unset();
            return;
        }

        Set(Default);
    }

    /// <summary>
    /// Restores a stored value (the settings file): null unsets an optional setting (a required one keeps its default); a value
    /// outside the range is clamped into it and rounded to the allowed decimals. Returns false when the stored value had to be
    /// changed (clamped, rounded, not a number) so the caller can say so.
    /// </summary>
    public bool Restore(double? stored)
    {
        if (stored is not double v || !double.IsFinite(v))
        {
            if (AllowUnset)
            {
                Unset();
            }

            return stored is null;
        }

        var clamped = Math.Round(Math.Clamp(v, Min, Max), Decimals, MidpointRounding.AwayFromZero);
        Set(clamped);
        return clamped == v;
    }

    private void Unset()
    {
        var changed = IsSet;
        _syncing = true;
        Text = "";
        _syncing = false;
        Error = null;
        IsSet = false;
        if (changed)
        {
            _applied?.Invoke(Value);
        }
    }

    /// <summary>Sets a value from code (command line, tests); out-of-range values are refused the same way.</summary>
    public bool TrySet(double value)
    {
        var error = Validate(Format(value), out var parsed);
        if (error is not null)
        {
            return false;
        }

        Set(parsed);
        return true;
    }

    partial void OnTextChanged(string value)
    {
        if (_syncing)
        {
            return;
        }

        Error = Validate(value, out var parsed);
        if (Error is not null)
        {
            return;
        }

        if (double.IsNaN(parsed))
        {
            // an optional setting cleared by the user: not set (nothing is assumed)
            if (IsSet)
            {
                IsSet = false;
                _applied?.Invoke(Value);
            }

            return;
        }

        if (parsed != Value || !IsSet)
        {
            Value = parsed;
            IsSet = true;
            _applied?.Invoke(parsed);
        }
    }

    private string UnitSuffix => Unit.Length > 0 ? " " + Unit : "";

    private void Set(double value)
    {
        var changed = value != Value || !IsSet;
        Value = value;
        IsSet = true;
        _syncing = true;
        Text = Format(value);
        _syncing = false;
        Error = null;
        if (changed)
        {
            _applied?.Invoke(value);
        }
    }
}
