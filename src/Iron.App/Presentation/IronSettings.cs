using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Iron.App.Presentation;

/// <summary>
/// What IRON remembers between runs (settings.json). Display choices, thresholds and explicit case output. Loading preferences does not configure Windows,
/// a device or another program. Values outside a setting's range are clamped when loaded (<see cref="NumericSetting.Restore"/>).
/// </summary>
public sealed class IronSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public bool FluxEnabled { get; set; }
    public bool CloseToTray { get; set; } = true;
    public double GpuTemperatureLimitC { get; set; } = 72;
    public double PinCurrentLimitA { get; set; } = 7.0;

    /// <summary>₩/kWh; null = not set (no cost is shown; nothing is assumed).</summary>
    public double? TariffKrwPerKwh { get; set; }

    public double RefreshIntervalMs { get; set; } = 1000;
    public bool HalfWidth { get; set; }
    public bool StartMaximized { get; set; }

    /// <summary>overview | processes | settings (power | devices only with the external devices on).</summary>
    public string LastTab { get; set; } = "overview";

    /// <summary>The process list's GPU filter ("전체" or a GPU name; a GPU no longer present falls back to 전체).</summary>
    public string ProcessFilter { get; set; } = ProcessListViewModel.All;

    public bool ShowSoftwareAdapter { get; set; }
    public bool ShowExternalDevices { get; set; }

    /// <summary>Fields of a newer version: kept and written back unchanged.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }
}

/// <param name="Notes">What happened while loading (a damaged file kept aside, a clamped value); shown in 설정 › 진단.</param>
public sealed record LoadedIronSettings(IronSettings Settings, IReadOnlyList<string> Notes, bool WasCreated);

/// <summary>
/// Loads and saves <c>settings.json</c> in one folder (default <c>%LOCALAPPDATA%\IRON</c>). Writes atomically (temp file +
/// move); a damaged file is kept aside as <c>settings.corrupt-&lt;time&gt;.json</c>, never deleted. Writes nowhere else.
/// </summary>
public sealed class IronSettingsStore(string directory)
{
    public const string FileName = "settings.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.Strict,
    };

    /// <summary>%LOCALAPPDATA%\IRON.</summary>
    public static string DefaultDirectory =>
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IRON");

    public string Directory { get; } = directory;
    public string Path => System.IO.Path.Combine(Directory, FileName);

    public LoadedIronSettings Load()
    {
        if (!File.Exists(Path))
        {
            return new LoadedIronSettings(new IronSettings(), [], WasCreated: true);
        }

        try
        {
            var settings = JsonSerializer.Deserialize<IronSettings>(File.ReadAllText(Path), Json) ?? throw new JsonException("empty");
            var notes = new List<string>();
            if (settings.SchemaVersion > IronSettings.CurrentSchemaVersion)
            {
                notes.Add($"설정 파일이 더 새 버전(스키마 {settings.SchemaVersion})에서 저장되었습니다. 알 수 없는 항목은 저장할 때 보존합니다.");
            }

            return new LoadedIronSettings(settings, notes, WasCreated: false);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            var aside = KeepAside();
            return new LoadedIronSettings(new IronSettings(),
                [$"설정 파일을 읽지 못해 기본값을 사용합니다 ({ex.GetType().Name}). 원래 파일은 {(aside is null ? "그대로 두었습니다" : $"'{System.IO.Path.GetFileName(aside)}'로 보관했습니다")}."],
                WasCreated: false);
        }
    }

    public void Save(IronSettings settings)
    {
        System.IO.Directory.CreateDirectory(Directory);
        var temp = $"{Path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, Serialize(settings));
            File.Move(temp, Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                File.Delete(temp);
            }
        }
    }

    public static string Serialize(IronSettings settings) => JsonSerializer.Serialize(settings, Json);

    private string? KeepAside()
    {
        try
        {
            var aside = System.IO.Path.Combine(Directory, $"settings.corrupt-{DateTime.Now:yyyyMMdd-HHmmss}.json");
            File.Move(Path, aside, overwrite: false);
            return aside;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// Saves the shell's settings about one second after the last change (several changes, one write) and once more on exit.
/// A failed write is reported in <see cref="LastError"/>, never thrown at the UI.
/// </summary>
public sealed class SettingsAutoSave : IDisposable
{
    public static readonly TimeSpan Delay = TimeSpan.FromSeconds(1);

    private readonly ShellViewModel _vm;
    private readonly IronSettingsStore _store;
    private readonly IUiScheduler _scheduler;
    private IDisposable? _pending;
    private string _lastSaved;

    public SettingsAutoSave(ShellViewModel vm, IronSettingsStore store, IUiScheduler scheduler)
    {
        _vm = vm;
        _store = store;
        _scheduler = scheduler;
        _lastSaved = IronSettingsStore.Serialize(vm.CaptureSettings());
        vm.SettingsChanged += OnChanged;
    }

    /// <summary>Why the last write failed; null after a successful one.</summary>
    public string? LastError { get; private set; }

    public int Writes { get; private set; }

    private void OnChanged()
    {
        _pending?.Dispose();
        _pending = _scheduler.Schedule(Delay, Flush);
    }

    /// <summary>Writes now when something changed since the last write.</summary>
    public void Flush()
    {
        _pending?.Dispose();
        _pending = null;
        var settings = _vm.CaptureSettings();
        var json = IronSettingsStore.Serialize(settings);
        if (json == _lastSaved)
        {
            return;
        }

        try
        {
            _store.Save(settings);
            _lastSaved = json;
            LastError = null;
            Writes++;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LastError = $"설정을 저장하지 못했습니다 ({ex.GetType().Name}).";
        }

        _vm.SettingsNote = LastError;
    }

    public void Dispose()
    {
        _vm.SettingsChanged -= OnChanged;
        _pending?.Dispose();
    }
}
