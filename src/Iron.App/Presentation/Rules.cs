using System.Globalization;

namespace Iron.App.Presentation;

/// <summary>
/// The sum of the GPUs' board power (NVML) and the hourly cost estimate. The total exists only when every GPU reported power: one missing value makes it "일부 미확인" and the cost "미합산",
/// never a smaller sum (the backend invariant; Stage 2 uses the shared library's implementation).
/// </summary>
public sealed record PowerTotal(double? TotalW, int Reported, int Expected)
{
    public bool IsComplete => TotalW is not null;
    public bool IsPartial => TotalW is null && Reported > 0;

    public static PowerTotal Of(IReadOnlyList<GpuReading> gpus)
    {
        var sum = 0.0;
        var reported = 0;
        for (var i = 0; i < gpus.Count; i++)
        {
            if (gpus[i].PowerW is double w && double.IsFinite(w) && w >= 0)
            {
                sum += w;
                reported++;
            }
        }

        var complete = gpus.Count > 0 && reported == gpus.Count;
        return new PowerTotal(complete ? sum : null, reported, gpus.Count);
    }

    /// <summary>Board power × rate for one hour (an estimate of GPU board power only). Null unless complete.</summary>
    public decimal? CostPerHour(decimal rateKrwPerKwh)
        => TotalW is double w && rateKrwPerKwh >= 0 ? Math.Round((decimal)(w / 1000.0) * rateKrwPerKwh, 0, MidpointRounding.AwayFromZero) : null;
}

/// <summary>
/// The 12-byte HID report of the Antec FLUX PRO side-panel display (docs/06 §1.2): header 55 AA 01 01 06, CPU and GPU
/// temperature as tens/ones/tenths digits, and a checksum (sum of bytes 0..10, low byte). Stage 1 only shows the report
/// it would send; nothing is sent.
/// </summary>
public static class FluxPacket
{
    public const int Length = 12;
    private static readonly byte[] Header = [0x55, 0xAA, 0x01, 0x01, 0x06];

    public static byte[] Build(double? cpuC, double? gpuC)
    {
        var packet = new byte[Length];
        Header.CopyTo(packet, 0);
        Digits(cpuC, packet, 5);
        Digits(gpuC, packet, 8);
        var sum = 0;
        for (var i = 0; i < Length - 1; i++)
        {
            sum += packet[i];
        }

        packet[Length - 1] = (byte)(sum & 0xFF);
        return packet;
    }

    public static string Hex(byte[] packet) => string.Join(' ', packet.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));

    /// <summary>A missing value is sent as 00.0 (the display has no "unknown"); values are clamped to 0..99.9.</summary>
    private static void Digits(double? celsius, byte[] packet, int offset)
    {
        var tenths = celsius is double c && double.IsFinite(c) ? (int)Math.Round(Math.Clamp(c, 0, 99.9) * 10, MidpointRounding.AwayFromZero) : 0;
        packet[offset] = (byte)(tenths / 100);
        packet[offset + 1] = (byte)(tenths / 10 % 10);
        packet[offset + 2] = (byte)(tenths % 10);
    }
}

/// <summary>Window width → layout (docs/03 §4, tokens dpi.halfWidthBreakpointDip). Sizes are never fixed: they follow the window.</summary>
public enum LayoutMode
{
    /// <summary>≥ 1200 DIP (4K 175 % maximized = 2194 DIP).</summary>
    Full,

    /// <summary>960–1199 DIP (4K 175 % half width = 1097 DIP): compact type, 4 system modules in one row.</summary>
    Compact,

    /// <summary>&lt; 960 DIP: work area stacked, system modules 2×2.</summary>
    Narrow,
}

/// <summary>
/// How one GPU card is drawn (UI_SPEC §2.2): L = one wide card with four blocks, M = the A-final card (사용률 | VRAM),
/// S = a narrow card with stacked blocks, Row = one 44 DIP line per GPU (many GPUs or narrow windows).
/// </summary>
public enum GpuCardSize
{
    L,
    M,
    S,
    Row,
}

public static class LayoutRules
{
    public static double WindowInset(double width) => Math.Clamp(Math.Round(width * .0125), 12, 30);

    public const double CompactBelowDip = 1200;
    public const double NarrowBelowDip = 960;

    /// <summary>Full-mode windows shorter than this use the compact type metrics (FHD 150 % maximized ≈ 1280×688 DIP).</summary>
    public const double ShortHeightDip = 820;

    /// <summary>A card at least this wide is L, at least <see cref="CardMediumDip"/> is M, narrower is S.</summary>
    public const double CardLargeDip = 1200;

    public const double CardMediumDip = 440;

    public static LayoutMode For(double widthDip)
        => widthDip >= CompactBelowDip ? LayoutMode.Full : widthDip >= NarrowBelowDip ? LayoutMode.Compact : LayoutMode.Narrow;

    /// <summary>
    /// Which metrics dictionary is merged: the layout's own, except a Full window shorter than <see cref="ShortHeightDip"/> gets
    /// the compact type (its arrangement stays Full).
    /// </summary>
    public static LayoutMode MetricsFor(LayoutMode mode, double heightDip)
        => mode == LayoutMode.Full && heightDip > 0 && heightDip < ShortHeightDip ? LayoutMode.Compact : mode;

    /// <summary>
    /// Near the lower edge of a layout the number columns are narrowed (Theme/Metrics.Tight.*.xaml) so process names keep their
    /// room (IRON-09): Compact below 1080 DIP, Full below 1400 DIP. The design widths (2194 / 1097 DIP) are not in these bands.
    /// </summary>
    public static bool Tight(LayoutMode mode, double widthDip) => mode switch
    {
        LayoutMode.Compact => widthDip < 1080,
        LayoutMode.Full => widthDip < 1400,
        _ => false,
    };

    /// <summary>Left + right body padding (Theme/Metrics.*.xaml Iron.BodyPad).</summary>
    public static double BodyPadding(LayoutMode mode) => mode == LayoutMode.Full ? 40 : 24;

    /// <summary>Gap between cards (Theme/Metrics.*.xaml Iron.ColGap).</summary>
    public static double ColumnGap(LayoutMode mode) => mode == LayoutMode.Full ? 14 : 10;

    /// <summary>The overview's content width for a window width.</summary>
    public static double ContentWidth(LayoutMode mode, double windowWidthDip) => Math.Max(0, windowWidthDip - BodyPadding(mode));

    /// <summary>
    /// GPU strip for <paramref name="count"/> GPUs (UI_SPEC §2.2). A grid row is never partly filled: the column count divides
    /// the count, or is 1. Five or more GPUs, and three or more in a narrow window, are rows.
    /// </summary>
    public static (int Columns, GpuCardSize Size) GpuArrangement(LayoutMode mode, int count, double contentWidthDip)
    {
        var n = Math.Max(1, count);
        var columns = (mode, n) switch
        {
            (_, >= 5) => 0,
            (LayoutMode.Narrow, >= 3) => 0,
            (LayoutMode.Compact, 4) => 2,
            _ => n,
        };
        if (columns == 0)
        {
            return (1, GpuCardSize.Row);
        }

        var card = (contentWidthDip - (columns - 1) * ColumnGap(mode)) / columns;
        return (columns, card >= CardLargeDip ? GpuCardSize.L : card >= CardMediumDip ? GpuCardSize.M : GpuCardSize.S);
    }

    /// <summary>Four modules in one row, or an even 2×2 — never 3 + 1 (independent review).</summary>
    public static int SystemColumns(LayoutMode mode) => mode == LayoutMode.Narrow ? 2 : 4;

    /// <summary>VRAM processes | 최근 60초 side by side down to the half-width window; stacked below 960 DIP.</summary>
    public static bool WorkAreaSideBySide(LayoutMode mode) => mode != LayoutMode.Narrow;

    /// <summary>
    /// Width-aware: a Compact window narrower than <see cref="WorkAreaSideBySideMinWidth"/> DIP stacks the trend panel under the
    /// table, so the process names keep their width (CI layout audit at 960 DIP: a long identity name was cut beside the trend).
    /// The 4K half width (1097 DIP) stays side by side. Width 0 = not laid out yet: the mode decides.
    /// </summary>
    public static bool WorkAreaSideBySide(LayoutMode mode, double widthDip) =>
        mode == LayoutMode.Full || (mode == LayoutMode.Compact && (widthDip <= 0 || widthDip >= WorkAreaSideBySideMinWidth));

    public const double WorkAreaSideBySideMinWidth = 1060;

    public static double WorkAreaFirstShare(LayoutMode mode, double widthDip) =>
        WorkAreaSideBySide(mode, widthDip) ? WorkAreaFirstShare(mode) : 0.9;

    /// <summary>
    /// The process table's share of the work area: Full 62 %, Compact 60 %. Stacked (Narrow) the table takes everything but the
    /// trend panel's fixed height (the panel's SecondMinHeight), so the share is high.
    /// </summary>
    public static double WorkAreaFirstShare(LayoutMode mode) => mode switch
    {
        LayoutMode.Full => 0.62,
        LayoutMode.Compact => 0.60,
        _ => 0.9,
    };

    /// <summary>Two cards side by side (devices, settings, power panels) unless narrow.</summary>
    public static bool PanelsSideBySide(LayoutMode mode) => mode != LayoutMode.Narrow;

    /// <summary>A chart ceiling: <paramref name="observed"/> rounded up to <paramref name="step"/>, at least <paramref name="minimum"/>.</summary>
    public static double NiceCeiling(double observed, double step, double minimum)
        => double.IsFinite(observed) && observed > 0 ? Math.Max(minimum, Math.Ceiling(observed / step) * step) : minimum;
}

/// <summary>Number formatting of the instrument (tabular digits come from the font; missing values are "—").</summary>
public static class Fmt
{
    public const string Missing = "—";

    /// <summary>A size or limit the reader did not report (VRAM, installed RAM): never replaced by an assumed value.</summary>
    public const string Unknown = "N/A";
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    public static string Int(double? value) => value is double v ? (Math.Round(v) + 0.0).ToString("0", C) : Missing; // + 0.0: no "-0"
    public static string One(double? value) => value is double v ? v.ToString("0.0", C) : Missing;
    public static string Two(double? value) => value is double v ? v.ToString("0.00", C) : Missing;
    public static string Celsius(double? value) => value is double v ? v.ToString("0", C) + "°C" : Missing;
    public static string Watts(double? value) => value is double v ? v.ToString("0", C) + "W" : "N/A";
    public static string Mhz(double? value) => value is double v ? v.ToString("0", C) + " MHz" : Missing;
    public static string Percent2(double? value) => value is double v ? (Math.Round(v) + 0.0).ToString("00", C) + "%" : Missing;
    public static string Gb(double value) => value.ToString("0.00", C) + " GB";

    /// <summary>A WDDM memory value; "—" when the counter was not read (never "0.00 GB").</summary>
    public static string Gb(double? value) => value is double v ? Gb(v) : Missing;
    public static string Krw(decimal value) => value.ToString("#,0", C);

    /// <summary>
    /// A live value by the N/A rules (UI_SPEC §6.3): the formatted value; "N/A" while measuring when no source reported it;
    /// "—" before values flow (initializing, no device).
    /// </summary>
    public static string Of(double? value, bool measuring, Func<double, string> format)
        => value is double v && double.IsFinite(v) ? format(v) : measuring ? Unknown : Missing;

    /// <summary>A whole number (no unit) by <see cref="Of"/>.</summary>
    public static string IntOr(double? value, bool measuring) => Of(value, measuring, v => Int(v));
}
