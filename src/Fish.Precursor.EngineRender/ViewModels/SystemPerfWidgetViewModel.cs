using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.Kernel.Engine;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.ViewModels;

public sealed partial class SystemPerfWidgetViewModel : WidgetViewModelBase
{
    private const int HistoryCapacity = 32;

    // Restrained Win11 Fluent semantic palette (Dark)
    private static readonly SolidColorBrush CpuDarkBrush = Freeze(Color.FromRgb(76, 194, 255));
    private static readonly SolidColorBrush RamDarkBrush = Freeze(Color.FromRgb(90, 214, 157));
    private static readonly SolidColorBrush GpuDarkBrush = Freeze(Color.FromRgb(167, 139, 250));
    private static readonly SolidColorBrush WarnDarkBrush = Freeze(Color.FromRgb(245, 183, 0));
    private static readonly SolidColorBrush HighDarkBrush = Freeze(Color.FromRgb(255, 107, 122));

    // Restrained Win11 Fluent semantic palette (Light, high legibility)
    private static readonly SolidColorBrush CpuLightBrush = Freeze(Color.FromRgb(0, 103, 192));
    private static readonly SolidColorBrush RamLightBrush = Freeze(Color.FromRgb(15, 123, 79));
    private static readonly SolidColorBrush GpuLightBrush = Freeze(Color.FromRgb(124, 58, 237));
    private static readonly SolidColorBrush WarnLightBrush = Freeze(Color.FromRgb(200, 112, 0));
    private static readonly SolidColorBrush HighLightBrush = Freeze(Color.FromRgb(196, 43, 28));

    private static SolidColorBrush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private readonly ISystemPerfEngine _engine;
    private readonly DispatcherTimer _pollTimer;
    private readonly List<double> _cpuHistoryBuffer = new(HistoryCapacity);
    private readonly List<double> _gpuHistoryBuffer = new(HistoryCapacity);
    private bool _isActive = true;
    private bool _disposed;

    public override double MinWidth => 304;
    public override double MinHeight => 210;

    [ObservableProperty]
    public partial bool IsEngineAvailable { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double CpuPercent { get; set; }

    [ObservableProperty]
    public partial string CpuPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial string CpuPercentNumber { get; set; } = "--";

    [ObservableProperty]
    public partial string CpuDetailText { get; set; } = "--";

    [ObservableProperty]
    public partial double MemoryPercent { get; set; }

    [ObservableProperty]
    public partial string MemoryPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial string MemoryPercentNumber { get; set; } = "--";

    [ObservableProperty]
    public partial string MemoryDetailText { get; set; } = "-- / -- GB";

    [ObservableProperty]
    public partial bool GpuAvailable { get; set; }

    [ObservableProperty]
    public partial string GpuName { get; set; } = "GPU";

    [ObservableProperty]
    public partial string GpuDisplayName { get; set; } = "GPU";

    [ObservableProperty]
    public partial double GpuPercent { get; set; }

    [ObservableProperty]
    public partial string GpuPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial string GpuPercentNumber { get; set; } = "--";

    [ObservableProperty]
    public partial double GpuVramPercent { get; set; }

    [ObservableProperty]
    public partial string GpuVramDetailText { get; set; } = "-- / -- GB";

    [ObservableProperty]
    public partial string GpuVramPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial Brush CpuGaugeBrush { get; set; } = CpuDarkBrush;

    [ObservableProperty]
    public partial Brush MemoryGaugeBrush { get; set; } = RamDarkBrush;

    [ObservableProperty]
    public partial Brush GpuGaugeBrush { get; set; } = GpuDarkBrush;

    [ObservableProperty]
    public partial Brush CpuSeriesBrush { get; set; } = CpuDarkBrush;

    [ObservableProperty]
    public partial Brush GpuSeriesBrush { get; set; } = GpuDarkBrush;

    [ObservableProperty]
    public partial IReadOnlyList<double> CpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> GpuHistory { get; set; } = [];

    public string CpuLabel => "CPU";
    public string MemoryLabel => IsChineseUi ? "内存" : "RAM";
    public string GpuLabel => "GPU";
    public string VramLabel => IsChineseUi ? "显存" : "VRAM";
    public string HistoryCaption => IsChineseUi ? "实时趋势" : "Live Trend";

    public SystemPerfWidgetViewModel(
        WidgetInstanceConfig config,
        IWidgetHostContext host,
        ISystemPerfEngine engine,
        Dispatcher? dispatcher = null)
        : base(config, host)
    {
        _engine = engine;
        IsEngineAvailable = _engine.IsAvailable;
        if (!IsEngineAvailable)
        {
            StatusMessage = IsChineseUi
                ? $"未加载原生引擎 ({_engine.UnavailableReason})"
                : $"Native engine unavailable ({_engine.UnavailableReason})";
        }

        var intervalMs = Math.Clamp(config.SamplingIntervalMs, 500, 10_000);
        _pollTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(intervalMs),
            DispatcherPriority.Background,
            (_, _) => PollEngineSnapshot(),
            dispatcher ?? Dispatcher.CurrentDispatcher);

        if (IsEngineAvailable)
        {
            PollEngineSnapshot();
            _pollTimer.Start();
        }
    }

    protected override void RebuildThemeBrushes()
    {
        base.RebuildThemeBrushes();
        CpuSeriesBrush = IsLightTheme ? CpuLightBrush : CpuDarkBrush;
        GpuSeriesBrush = IsLightTheme ? GpuLightBrush : GpuDarkBrush;
        UpdateSemanticMetricBrushes();
    }

    private void UpdateSemanticMetricBrushes()
    {
        CpuGaugeBrush = ResolveLoadBrush(CpuPercent, IsLightTheme ? CpuLightBrush : CpuDarkBrush, warnAt: 75, highAt: 90);
        MemoryGaugeBrush = ResolveLoadBrush(MemoryPercent, IsLightTheme ? RamLightBrush : RamDarkBrush, warnAt: 80, highAt: 92);
        GpuGaugeBrush = ResolveLoadBrush(GpuPercent, IsLightTheme ? GpuLightBrush : GpuDarkBrush, warnAt: 80, highAt: 92);
    }

    public override void SetActive(bool active)
    {
        _isActive = active;
        if (_disposed || !IsEngineAvailable)
            return;

        if (active)
        {
            PollEngineSnapshot();
            if (!_pollTimer.IsEnabled)
                _pollTimer.Start();
        }
        else
        {
            _pollTimer.Stop();
        }
    }

    public override void RefreshNow()
    {
        if (_disposed || !IsEngineAvailable)
            return;

        if (_engine.TrySampleNow(out var snap))
            ApplySnapshot(snap);
    }

    private void PollEngineSnapshot()
    {
        if (_disposed || !_isActive || !IsEngineAvailable)
            return;

        if (Host.IsFullScreenPaused())
            return;

        if (_engine.TryGetSnapshot(out var snap))
            ApplySnapshot(snap);
    }

    internal void ApplySnapshot(SystemPerfSnapshot snap)
    {
        if (snap.HasCpuData)
        {
            CpuPercent = snap.CpuTotalPercent;
            CpuPercentNumber = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.CpuTotalPercent):0}");
            CpuPercentText = $"{CpuPercentNumber}%";

            var freqText = snap.CpuFrequencyMhz >= 1000
                ? string.Create(CultureInfo.InvariantCulture, $"{snap.CpuFrequencyMhz / 1000.0:F2} GHz")
                : snap.CpuFrequencyMhz > 0 ? $"{snap.CpuFrequencyMhz} MHz" : "--";

            CpuDetailText = snap.CpuLogicalCores > 0
                ? $"{freqText} · {snap.CpuLogicalCores}T"
                : freqText;

            AppendHistory(_cpuHistoryBuffer, snap.CpuTotalPercent);
            CpuHistory = _cpuHistoryBuffer.ToArray();
        }

        if (snap.HasMemoryData)
        {
            MemoryPercent = snap.MemoryUsedPercent;
            MemoryPercentNumber = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.MemoryUsedPercent):0}");
            MemoryPercentText = $"{MemoryPercentNumber}%";
            MemoryDetailText = string.Create(
                CultureInfo.InvariantCulture,
                $"{snap.MemoryUsedGiB:F1} / {snap.MemoryTotalGiB:F1} GB");
        }

        GpuAvailable = snap.GpuAvailable;
        GpuName = string.IsNullOrWhiteSpace(snap.GpuName) ? "GPU" : snap.GpuName;
        GpuDisplayName = CompactGpuName(GpuName);

        if (snap.HasGpuUtilData)
        {
            GpuPercent = snap.GpuUtilizationPercent;
            GpuPercentNumber = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.GpuUtilizationPercent):0}");
            GpuPercentText = $"{GpuPercentNumber}%";
            AppendHistory(_gpuHistoryBuffer, snap.GpuUtilizationPercent);
            GpuHistory = _gpuHistoryBuffer.ToArray();
        }
        else
        {
            GpuPercent = 0;
            GpuPercentNumber = "--";
            GpuPercentText = "--%";
        }

        if (snap.HasGpuVramData && snap.GpuVramTotalBytes > 0)
        {
            GpuVramPercent = snap.GpuVramUsedPercent;
            GpuVramPercentText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.GpuVramUsedPercent):0}%");
            GpuVramDetailText = string.Create(
                CultureInfo.InvariantCulture,
                $"{snap.GpuVramUsedGiB:F1} / {snap.GpuVramTotalGiB:F1} GB");
        }
        else
        {
            GpuVramPercent = 0;
            GpuVramPercentText = "--%";
            GpuVramDetailText = IsChineseUi ? "不可用" : "N/A";
        }

        UpdateSemanticMetricBrushes();
    }

    private Brush ResolveLoadBrush(double pct, Brush normal, double warnAt, double highAt)
    {
        if (pct >= highAt) return IsLightTheme ? HighLightBrush : HighDarkBrush;
        if (pct >= warnAt) return IsLightTheme ? WarnLightBrush : WarnDarkBrush;
        return normal;
    }

    private static string CompactGpuName(string fullName)
    {
        var trimmed = fullName.Trim();
        ReadOnlySpan<string> prefixes = ["NVIDIA GeForce ", "AMD Radeon(TM) ", "AMD Radeon ", "Intel(R) ", "Intel "];
        foreach (var prefix in prefixes)
        {
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && trimmed.Length > prefix.Length)
                return trimmed[prefix.Length..];
        }
        return trimmed;
    }

    private static void AppendHistory(List<double> buffer, double value)
    {
        if (buffer.Count >= HistoryCapacity)
            buffer.RemoveAt(0);
        buffer.Add(Math.Clamp(value, 0.0, 100.0));
    }

    public override void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _pollTimer.Stop();
        base.Dispose();
    }
}
