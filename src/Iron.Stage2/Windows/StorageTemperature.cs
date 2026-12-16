using System.Buffers.Binary;

namespace Iron.Stage2.Windows;

/// <summary>
/// Parses STORAGE_TEMPERATURE_DATA_DESCRIPTOR, the answer to IOCTL_STORAGE_QUERY_PROPERTY with
/// PropertyId = StorageDeviceTemperatureProperty (52). Pure (no I/O): tested with synthetic buffers on any OS.
/// <code>
/// STORAGE_TEMPERATURE_DATA_DESCRIPTOR (24-byte header)       STORAGE_TEMPERATURE_INFO (16 bytes each, from offset 24)
///   0 DWORD Version   4 DWORD Size                            0 WORD  Index        2 SHORT Temperature (°C)
///   8 SHORT CriticalTemperature  10 SHORT WarningTemperature  4 SHORT OverThreshold 6 SHORT UnderThreshold
///  12 WORD  InfoCount 14 BYTE[2] Reserved0                     8..10 BOOLEAN flags 11 BYTE Reserved0
///  16 DWORD[2] Reserved1                                      12 DWORD Reserved1
/// </code>
/// <para>
/// Which value is the drive's temperature: the entry with Index 0. For NVMe, Windows' storage stack reports the NVMe
/// "Composite Temperature" (SMART / Health Information log) as index 0 and the optional sensors 1–8 after it; IRON shows
/// the composite only (the same value the drive itself uses for its warning and critical thresholds). No entry with
/// Index 0 → no value (the other sensors are not taken in its place). [A] that index 0 is the composite on the user's
/// driver (stornvme or a vendor driver) has not been verified on the user's PC.
/// </para>
/// <para>
/// Plausibility: a value outside <see cref="MinPlausibleC"/>…<see cref="MaxPlausibleC"/> °C, and 0 and -1 (0xFFFF), which
/// drivers return for a sensor that does not report (NVMe reports Kelvin and 0 K means "not implemented"), are N/A with the
/// reason, never shown.
/// </para>
/// </summary>
internal static class StorageTemperature
{
    public const int StorageDeviceTemperatureProperty = 52;
    public const int BusTypeNvme = 17;
    public const int HeaderSize = 24;
    public const int InfoSize = 16;
    public const double MinPlausibleC = -40;
    public const double MaxPlausibleC = 150;

    /// <summary>The composite temperature (°C) or why there is none, and how many entries the driver reported.</summary>
    public static (double? TemperatureC, string? Reason, int SensorCount) Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize)
        {
            return (null, $"드라이버 응답이 너무 짧음 ({data.Length}바이트 < {HeaderSize})", 0);
        }

        var size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[12..]);
        if (count == 0)
        {
            return (null, "드라이버가 온도 센서를 보고하지 않음 (InfoCount 0)", 0);
        }

        if (size != 0 && size < HeaderSize)
        {
            return (null, $"드라이버 응답 크기 필드가 올바르지 않음 (Size {size})", count);
        }

        // only the entries that are really in the buffer (and inside the size the driver declared, when it declared one)
        var limit = size == 0 ? data.Length : (int)Math.Min(size, (uint)data.Length);
        var present = Math.Min(count, (limit - HeaderSize) / InfoSize);
        if (present <= 0)
        {
            return (null, $"드라이버 응답에 센서 항목 없음 (InfoCount {count}, {data.Length}바이트)", count);
        }

        for (var i = 0; i < present; i++)
        {
            var entry = data.Slice(HeaderSize + (i * InfoSize), InfoSize);
            if (BinaryPrimitives.ReadUInt16LittleEndian(entry) != 0)
            {
                continue;
            }

            var t = BinaryPrimitives.ReadInt16LittleEndian(entry[2..]);
            return Plausible(t);
        }

        return (null, $"복합 온도(Index 0) 항목 없음 (센서 {count}개)", count);

        (double?, string?, int) Plausible(short t)
        {
            if (t is 0 or -1)
            {
                return (null, $"센서 값 {t} — 보고되지 않은 값으로 취급", count);
            }

            if (t < MinPlausibleC || t > MaxPlausibleC)
            {
                return (null, $"범위 밖 값 {t}°C (허용 {MinPlausibleC:0}…{MaxPlausibleC:0})", count);
            }

            return (t, null, count);
        }
    }

    /// <summary>A failed IOCTL as a reason the user can act on (the Win32 error code is kept).</summary>
    public static string Win32Reason(int error) => error switch
    {
        1 or 50 => $"드라이버가 온도 질의를 지원하지 않음 (Win32 오류 {error})",
        5 => "권한 없음 — 관리자 권한 없이 읽을 수 없음 (Win32 오류 5)",
        87 => "드라이버가 이 질의 형식을 받지 않음 (Win32 오류 87)",
        _ => $"온도 질의 실패 (Win32 오류 {error})",
    };

    /// <summary>The source state of one read (status tooltip and probe).</summary>
    public static SourceStatus Status(NvmeTemperatureReading r)
    {
        const string name = SourceName;
        if (r.Error is { Length: > 0 } e)
        {
            return new SourceStatus(name, SourceState.Offline, e);
        }

        var note = r.Note is { Length: > 0 } n ? " · " + n : "";
        if (r.Disks.Count == 0)
        {
            return new SourceStatus(name, SourceState.Unavailable, "NVMe 디스크 없음 (버스 형식이 NVMe인 디스크가 없음)" + note);
        }

        var missing = r.Disks.Where(d => d.TemperatureC is null).Select(d => $"디스크 {d.DiskNumber?.ToString() ?? "?"}: {d.Reason}").ToList();
        if (r.ValidCount == 0)
        {
            return new SourceStatus(name, SourceState.Unavailable, $"NVMe {r.Disks.Count}개 모두 온도 없음 — " + string.Join("; ", missing) + note);
        }

        return missing.Count > 0
            ? new SourceStatus(name, SourceState.Partial, $"NVMe {r.ValidCount}/{r.Disks.Count}개 — " + string.Join("; ", missing) + note)
            : new SourceStatus(name, SourceState.Live, $"NVMe {r.Disks.Count}개" + note);
    }

    public const string SourceName = "Windows 저장장치 온도(NVMe)";
}

/// <summary>
/// Runs a native read on a single reusable background worker thread and waits for it at most <paramref name="timeout"/>
/// (the disk inventory rule): a call Windows does not return from is left to finish on its own (it cannot be cancelled),
/// no second read starts while it runs, and its late result is never used.
/// </summary>
internal sealed class BoundedRead<T>(Func<T> read, TimeSpan timeout) : IDisposable where T : class
{
    private readonly AutoResetEvent _start = new(false);
    private readonly ManualResetEventSlim _done = new(true);
    private Thread? _worker;
    private volatile bool _disposed;
    private int _inFlight;
    private T? _result;
    private Exception? _error;

    public TimeSpan Timeout => timeout;

    /// <summary>The value, or null with why (did not finish in time, still running from before, failed, stopping).</summary>
    public (T? Value, string? Error) Read(CancellationToken ct)
    {
        if (_disposed)
        {
            return (null, "종료 중");
        }

        if (Volatile.Read(ref _inFlight) != 0)
        {
            return (null, $"이전 조회가 아직 끝나지 않음 ({timeout.TotalSeconds:0}초 초과) — 새 조회를 시작하지 않음");
        }

        if (_worker is null)
        {
            _worker = new Thread(Loop) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "IRON storage io" };
            _worker.Start();
        }

        _result = null;
        _error = null;
        _done.Reset();
        Volatile.Write(ref _inFlight, 1);
        _start.Set();

        try
        {
            if (!_done.Wait(timeout, ct))
            {
                return (null, $"조회가 {timeout.TotalSeconds:0}초 안에 끝나지 않음 — 결과를 기다리지 않음");
            }
        }
        catch (OperationCanceledException)
        {
            return (null, "종료 중");
        }

        if (_error is { } ex)
        {
            return (null, ex.GetType().Name + ": " + ex.Message);
        }

        return (_result, null);
    }

    private void Loop()
    {
        while (!_disposed && _start.WaitOne())
        {
            if (_disposed)
            {
                break;
            }

            try
            {
                _result = read();
            }
            catch (Exception ex)
            {
                _error = ex;
            }
            finally
            {
                Volatile.Write(ref _inFlight, 0);
                _done.Set();
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _start.Set();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_worker is null || _worker.Join(500))
        {
            _start.Dispose();
            _done.Dispose();
        }
    }
}
