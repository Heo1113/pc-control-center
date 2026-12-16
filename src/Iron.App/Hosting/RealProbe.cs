using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using Iron.App.Presentation;
using Iron.ProcessIdentity;
using Iron.Stage2;

namespace Iron.App.Hosting;

/// <summary>
/// --probe-real DIR: starts the Stage 2 readers without a window, waits, and writes what they read into DIR/probe.json —
/// the frame the window would show, the state of every source, the identities of the running processes (redacted
/// command lines only) and IRON's own CPU time, memory and handles. For CI and for the user-PC verification.
/// </summary>
internal static partial class RealProbe
{
    private static bool HwInfoOff(AppOptions o) => o.HwInfoUrl.Equals("off", StringComparison.OrdinalIgnoreCase);

    /// <summary>HWiNFO processes running now: names and count only (no path, no command line).</summary>
    private static object HwInfoProcesses()
    {
        var names = new List<string>();
        foreach (var name in new[] { "HWiNFO64", "HWiNFO32", "HWiNFO" })
        {
            var found = System.Diagnostics.Process.GetProcessesByName(name);
            foreach (var p in found)
            {
                names.Add(p.ProcessName);
                p.Dispose();
            }
        }

        return new { running = names.Count > 0, count = names.Count, names = names.Distinct().ToList() };
    }

    public static Stage2Options OptionsOf(AppOptions o) => new()
    {
        HwInfoUrl = o.HwInfoUrl.Equals("off", StringComparison.OrdinalIgnoreCase) ? null : new Uri(o.HwInfoUrl),
    };

    public static int Run(AppOptions options)
    {
        var dir = Path.GetFullPath(options.ProbeRealTo!);
        Directory.CreateDirectory(dir);
        using var me = Process.GetCurrentProcess();
        var cpu0 = me.TotalProcessorTime;
        var wall = Stopwatch.StartNew();
        var samples = new List<object>();
        using var collector = new Stage2Collector(OptionsOf(options));
        collector.Start();
        Stage2Frame frame;
        do
        {
            Thread.Sleep(1000);
            frame = collector.Latest(DateTimeOffset.Now);
            var clock = collector.HwInfoClock;
            var hwState = frame.Sources.FirstOrDefault(s => s.Name == "HWiNFO REST");
            me.Refresh();
            samples.Add(new
            {
                t = Math.Round(wall.Elapsed.TotalSeconds, 1),
                // wall clock and each GPU's NVML memory (nvmlDeviceGetMemoryInfo v1, GiB = 1024³ bytes, 0.01 rounding) so a
                // nvidia-smi query taken at the same moment can be lined up with it
                utc = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                gpuVram = frame.Gpus.Select(g => new { g.Index, usedGiB = g.VramUsedGb, totalGiB = g.VramTotalGb }),
                phase = frame.Phase.ToString(),
                gpus = frame.Gpus.Count,
                processes = frame.Processes.Count,
                cpuLoad = frame.Cpu.LoadPercent,
                tctlC = frame.Cpu.TctlC,
                packageW = frame.Cpu.PackagePowerW,
                nvmeC = frame.SsdTemperatureC,
                nvmeSource = frame.SsdTemperatureSource.ToString(),
                wireView = frame.WireView.Completeness,
                // HWiNFO's own clock (re-audit IRON-01/02): the CI combination checks read these
                hwState = hwState?.State.ToString(),
                hwMeasuredMs = clock?.MeasuredMs,
                hwGeneration = clock?.Generation,
                hwSequence = clock?.Sequence,
                pinRun = frame.WireView.PinRun?.Count ?? 0,
                wireViewSequence = frame.WireView.Sequence,
                privateMb = Math.Round(me.PrivateMemorySize64 / 1048576.0, 1),
                handles = me.HandleCount,
                gdi = GetGuiResources(me.Handle, 0),
            });
        }
        while (wall.Elapsed < TimeSpan.FromSeconds(options.ProbeSeconds));

        me.Refresh();
        var cpuPct = (me.TotalProcessorTime - cpu0).TotalMilliseconds / wall.Elapsed.TotalMilliseconds / Environment.ProcessorCount * 100;
        var telemetry = RealTelemetrySource.Map(frame);
        var identities = new List<object>();
        if (collector.Resolver is { } resolver)
        {
            foreach (var e in resolver.TakeSnapshot())
            {
                if (resolver.TryGet(e.Key, out var info))
                {
                    identities.Add(Describe(info));
                }
            }
        }

        var report = new
        {
            generated = DateTimeOffset.Now,
            os = RuntimeInformation.OSDescription,
            uiCulture = System.Globalization.CultureInfo.CurrentUICulture.Name,
            elevated = Environment.IsPrivilegedProcess,
            // two different facts: whether IRON's HWiNFO REST reader is switched on (--hwinfo-url) and whether an HWiNFO process
            // runs on the PC (read only by name; IRON never starts, stops or reads it when the reader is off)
            hwinfoRest = new
            {
                setting = HwInfoOff(options) ? "off" : "on",
                url = HwInfoOff(options) ? null : options.HwInfoUrl,
            },
            hwinfoProcess = HwInfoProcesses(),
            vramApi = "NVML nvmlDeviceGetMemoryInfo (v1): used = total - free, driver-reserved memory included; GiB",
            seconds = options.ProbeSeconds,
            sources = frame.Sources.Select(s => new { s.Name, State = s.State.ToString(), s.Detail }),
            // the REST connection (sources) and each HWiNFO sensor's mapping are separate: OK, or why it is N/A
            hwinfoMapping = collector.HwInfoMapping,
            // each HWiNFO drive group matched to a Windows physical disk (NVMe only when the disk's bus is NVMe) and the disk list
            // used (number, model, Plug and Play name, bus, drive letters — no serial numbers)
            hwinfoDrives = collector.HwInfoDrives,
            diskList = collector.DiskList,
            diskListError = collector.DiskListError,
            diskCache = collector.DiskCache,
            stats = collector.Stats,
            // SSD temperature: Windows' storage driver first, HWiNFO second; each NVMe disk as the driver reported it
            nvmeTemperature = new
            {
                source = frame.SsdTemperatureSource.ToString(),
                valueC = frame.SsdTemperatureC,
                detail = frame.SsdTemperatureDetail,
                disks = frame.NvmeDisks,
            },
            intervals = collector.Intervals,
            // which readers had a current value in the last frame (the window judges each part by its own source)
            perSource = new { frame.HardwareFresh, frame.GpuSensorAvailable, frame.ProcessCountersFresh },
            iron = new
            {
                cpuPercent = Math.Round(cpuPct, 3),
                privateMb = Math.Round(me.PrivateMemorySize64 / 1048576.0, 1),
                workingSetMb = Math.Round(me.WorkingSet64 / 1048576.0, 1),
                handles = me.HandleCount,
                threads = me.Threads.Count,
                gdi = GetGuiResources(me.Handle, 0),
                user = GetGuiResources(me.Handle, 1),
            },
            samples,
            frame = new
            {
                phase = telemetry.Phase.ToString(),
                gpus = telemetry.Gpus,
                cpu = telemetry.Cpu,
                ram = telemetry.Ram,
                ssd = telemetry.Ssd,
                wireView = telemetry.WireView,
                flux = telemetry.Flux,
                processes = frame.Processes.Select(p => new
                {
                    p.Pid, p.ImageName, p.Adapter, p.DedicatedGb, p.SharedGb, p.UtilizationPercent, p.Engine, p.CommandLine, p.IsSoftwareAdapter,
                    otherAdapters = p.OtherAdapters ?? [], // memory on a second GPU: not in the window row (dual-GPU review)
                    identity = p.Identity is null ? null : Describe(p.Identity),
                }),
            },
            identities,
        };
        File.WriteAllText(Path.Combine(dir, "probe.json"), JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals,
        }));
        return 0;
    }

    /// <summary>What the cell and the tooltip show for a process; the command line is the redacted one.</summary>
    public static object Describe(ProcessIdentityInfo i) => new
    {
        pid = i.Key.Pid,
        image = i.ImageName,
        cell = i.CellName,
        detail = i.CellDetail,
        inferred = i.Title.Confidence != IdentityConfidence.Confirmed,
        titleBasis = i.Title.Basis,
        role = i.Role?.Text,
        executor = i.Executor?.Text,
        shared = i.IsSharedHost,
        hosted = i.Hosted.Select(h => h.Kind + ": " + h.Name),
        product = i.ProductName,
        company = i.CompanyName,
        icon = i.Icon is { } icon ? $"{icon.Width}x{icon.Height}" : null,
        commandLine = i.RedactedCommandLine,
        notes = i.Notes,
    };

    [LibraryImport("user32.dll")]
    internal static partial uint GetGuiResources(IntPtr process, uint flags);

    /// <summary>--soak-log: one CSV line (header first) with IRON's own resource use and the state of each source.</summary>
    public static void AppendSoakLine(string file, string sources)
    {
        using var me = Process.GetCurrentProcess();
        var line = string.Join(",",
            DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
            (me.PrivateMemorySize64 / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            (me.WorkingSet64 / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            (GC.GetTotalMemory(false) / 1048576.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            me.HandleCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
            me.Threads.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
            GetGuiResources(me.Handle, 0).ToString(System.Globalization.CultureInfo.InvariantCulture),
            GetGuiResources(me.Handle, 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
            me.TotalProcessorTime.TotalSeconds.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
            GC.CollectionCount(2).ToString(System.Globalization.CultureInfo.InvariantCulture),
            HeapAfterLastFullGcMb().ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
            "\"" + sources.Replace("\"", "'", StringComparison.Ordinal).Replace("\n", " | ", StringComparison.Ordinal) + "\"");
        if (!File.Exists(file))
        {
            File.AppendAllText(file, "time,privateMb,workingSetMb,managedMb,handles,threads,gdi,user,cpuSeconds,gen2,heapAfterFullGcMb,sources" + Environment.NewLine);
        }

        File.AppendAllText(file, line + Environment.NewLine);
    }

    /// <summary>
    /// Managed heap left by the most recent full (gen 2) collection, blocking or background; 0 before the first one. Read from
    /// the GC's own record, so the soak log never forces a collection. A leak grows this; garbage the GC has not reached yet
    /// raises only Private and managedMb.
    /// </summary>
    internal static double HeapAfterLastFullGcMb()
    {
        var blocking = GC.GetGCMemoryInfo(GCKind.FullBlocking);
        var background = GC.GetGCMemoryInfo(GCKind.Background);
        var last = background.Index > blocking.Index ? background : blocking;
        return last.Index == 0 ? 0 : (last.HeapSizeBytes - last.FragmentedBytes) / 1048576.0;
    }
}
