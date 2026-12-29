using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.Kernel.Engine;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.ViewModels;

public sealed partial class SystemPerfWidgetViewModel : WidgetViewModelBase
{
    private const int HistoryCapacity = 36;

    // Restrained Win11 Fluent semantic palette (Dark)
    private static readonly SolidColorBrush CpuDarkBrush = Freeze(Color.FromRgb(76, 194, 255));
    private static readonly SolidColorBrush RamDarkBrush = Freeze(Color.FromRgb(90, 214, 157));
    private static readonly SolidColorBrush GpuDarkBrush = Freeze(Color.FromRgb(167, 139, 250));
    private static readonly SolidColorBrush NetDarkBrush = Freeze(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush DiskDarkBrush = Freeze(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush WarnDarkBrush = Freeze(Color.FromRgb(245, 183, 0));
    private static readonly SolidColorBrush HighDarkBrush = Freeze(Color.FromRgb(255, 107, 122));

    // Restrained Win11 Fluent semantic palette (Light, high legibility)
    private static readonly SolidColorBrush CpuLightBrush = Freeze(Color.FromRgb(0, 103, 192));
    private static readonly SolidColorBrush RamLightBrush = Freeze(Color.FromRgb(15, 123, 79));
    private static readonly SolidColorBrush GpuLightBrush = Freeze(Color.FromRgb(124, 58, 237));
    private static readonly SolidColorBrush NetLightBrush = Freeze(Color.FromRgb(2, 132, 199));
    private static readonly SolidColorBrush DiskLightBrush = Freeze(Color.FromRgb(180, 83, 9));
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
    private readonly List<double> _memoryHistoryBuffer = new(HistoryCapacity);
    private bool _isActive = true;
    private bool _disposed;
    private bool _settingsInitialized;

    public override double MinWidth => 220;
    public override double MinHeight => 104;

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
    public partial string GpuVramPercentNumber { get; set; } = "--";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIoSection))]
    public partial bool HasNetworkData { get; set; }

    [ObservableProperty]
    public partial string NetworkRxText { get; set; } = "0 B/s";

    [ObservableProperty]
    public partial string NetworkTxText { get; set; } = "0 B/s";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIoSection))]
    public partial bool HasDiskData { get; set; }

    [ObservableProperty]
    public partial string DiskReadText { get; set; } = "0 B/s";

    [ObservableProperty]
    public partial string DiskWriteText { get; set; } = "0 B/s";

    [ObservableProperty]
    public partial int SamplingIntervalMs { get; set; } = 1000;

    [ObservableProperty]
    public partial bool ShowMemoryTrend { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIoSection))]
    public partial bool ShowIoMetrics { get; set; } = true;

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
    public partial Brush MemorySeriesBrush { get; set; } = RamDarkBrush;

    [ObservableProperty]
    public partial Brush NetworkAccentBrush { get; set; } = NetDarkBrush;

    [ObservableProperty]
    public partial Brush DiskAccentBrush { get; set; } = DiskDarkBrush;

    [ObservableProperty]
    public partial IReadOnlyList<double> CpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> GpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> MemoryHistory { get; set; } = [];

    public bool ShowIoSection => ShowIoMetrics && (HasNetworkData || HasDiskData);

    public string CpuLabel => "CPU";
    public string MemoryLabel => IsChineseUi ? "内存" : "RAM";
    public string GpuLabel => "GPU";
    public string VramLabel => IsChineseUi ? "显存" : "VRAM";
    public string NetworkLabel => IsChineseUi ? "网络" : "NET";
    public string DiskLabel => IsChineseUi ? "磁盘" : "DISK";
    public string DiskReadPrefix => IsChineseUi ? "读" : "R";
    public string DiskWritePrefix => IsChineseUi ? "写" : "W";
    public string HistoryCaption => IsChineseUi ? "实时趋势" : "Live Trend";

    // Widget-specific settings labels
    public string SamplingIntervalLabel => IsChineseUi ? "采样频率" : "Sampling";
    public string ShowMemoryTrendLabel => IsChineseUi ? "内存趋势" : "RAM trend";
    public string ShowIoMetricsLabel => IsChineseUi ? "网络与磁盘" : "Net & disk";

    public SystemPerfWidgetViewModel(
        WidgetInstanceConfig config,
        IWidgetHostContext host,
        ISystemPerfEngine engine,
        Dispatcher? dispatcher = null)
        : base(config, host)
    {
        _engine = engine;
        SamplingIntervalMs = Math.Clamp(config.SamplingIntervalMs <= 0 ? 1000 : config.SamplingIntervalMs, 500, 10_000);
        ShowMemoryTrend = config.ShowMemoryTrend;
        ShowIoMetrics = config.ShowIoMetrics;
        _settingsInitialized = true;

        IsEngineAvailable = _engine.IsAvailable;
        if (!IsEngineAvailable)
        {
            StatusMessage = IsChineseUi
                ? $"未加载原生引擎 ({_engine.UnavailableReason})"
                : $"Native engine unavailable ({_engine.UnavailableReason})";
        }

        _pollTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(SamplingIntervalMs),
            DispatcherPriority.Background,
            (_, _) => PollEngineSnapshot(),
            dispatcher ?? Dispatcher.CurrentDispatcher);

        if (IsEngineAvailable)
        {
            PollEngineSnapshot();
            _pollTimer.Start();
        }
    }

    protected override (double Width, double Height) GetPresetSize(WidgetSizePreset preset) => preset switch
    {
        WidgetSizePreset.Compact => (264, 124),
        WidgetSizePreset.Expanded => (432, 326),
        _ => (360, 252)
    };

    protected override (double Width, double Height) GetMinLogicalSizeForTier(WidgetLayoutTier tier) => tier switch
    {
        WidgetLayoutTier.Compact => (MinWidth, MinHeight),
        WidgetLayoutTier.Expanded => (352, 288),
        _ => (296, 184)
    };

    protected override WidgetLayoutTier ComputeLayoutTier(double width, double height)
    {
        if (height < 184 || width < 296)
            return WidgetLayoutTier.Compact;
        if (height >= 288 && width >= 352)
            return WidgetLayoutTier.Expanded;
        return WidgetLayoutTier.Standard;
    }

    protected override bool ComputeIsWideCompact(double width, double height, WidgetLayoutTier tier)
        => tier == WidgetLayoutTier.Compact && width >= 316 && height < 184;

    partial void OnShowMemoryTrendChanged(bool value)
    {
        if (!_settingsInitialized)
            return;
        Config.ShowMemoryTrend = value;
        Host.NotifyConfigChanged();
    }

    partial void OnShowIoMetricsChanged(bool value)
    {
        if (!_settingsInitialized)
            return;
        Config.ShowIoMetrics = value;
        Host.NotifyConfigChanged();
    }

    [RelayCommand]
    public void SetSamplingInterval(int intervalMs)
    {
        var clamped = Math.Clamp(intervalMs, 500, 10_000);
        if (SamplingIntervalMs == clamped && Config.SamplingIntervalMs == clamped)
            return;

        SamplingIntervalMs = clamped;
        Config.SamplingIntervalMs = clamped;
        _pollTimer.Interval = TimeSpan.FromMilliseconds(clamped);
        if (IsEngineAvailable)
            _engine.SetSamplingInterval(TimeSpan.FromMilliseconds(clamped));
        Host.NotifyConfigChanged();
    }

    protected override void RebuildThemeBrushes()
    {
        base.RebuildThemeBrushes();
        CpuSeriesBrush = IsLightTheme ? CpuLightBrush : CpuDarkBrush;
        GpuSeriesBrush = IsLightTheme ? GpuLightBrush : GpuDarkBrush;
        MemorySeriesBrush = IsLightTheme ? RamLightBrush : RamDarkBrush;
        NetworkAccentBrush = IsLightTheme ? NetLightBrush : NetDarkBrush;
        DiskAccentBrush = IsLightTheme ? DiskLightBrush : DiskDarkBrush;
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
        base.RefreshNow();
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

            AppendHistory(_memoryHistoryBuffer, snap.MemoryUsedPercent);
            MemoryHistory = _memoryHistoryBuffer.ToArray();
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
            GpuVramPercentNumber = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.GpuVramUsedPercent):0}");
            GpuVramPercentText = $"{GpuVramPercentNumber}%";
            GpuVramDetailText = string.Create(
                CultureInfo.InvariantCulture,
                $"{snap.GpuVramUsedGiB:F1} / {snap.GpuVramTotalGiB:F1} GB");
        }
        else
        {
            GpuVramPercent = 0;
            GpuVramPercentNumber = "--";
            GpuVramPercentText = "--%";
            GpuVramDetailText = IsChineseUi ? "不可用" : "N/A";
        }

        HasNetworkData = snap.HasNetworkData;
        if (snap.HasNetworkData)
        {
            NetworkRxText = FormatByteRate(snap.NetworkRxBytesPerSec);
            NetworkTxText = FormatByteRate(snap.NetworkTxBytesPerSec);
        }

        HasDiskData = snap.HasDiskData;
        if (snap.HasDiskData)
        {
            DiskReadText = FormatByteRate(snap.DiskReadBytesPerSec);
            DiskWriteText = FormatByteRate(snap.DiskWriteBytesPerSec);
        }

        UpdateSemanticMetricBrushes();
    }

    internal static string FormatByteRate(ulong bytesPerSec)
    {
        if (bytesPerSec < 1024UL)
            return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec} B/s");

        var kb = bytesPerSec / 1024.0;
        if (kb < 1024.0)
        {
            return kb < 100.0
                ? string.Create(CultureInfo.InvariantCulture, $"{kb:F1} KB/s")
                : string.Create(CultureInfo.InvariantCulture, $"{kb:F0} KB/s");
        }

        var mb = kb / 1024.0;
        if (mb < 1024.0)
        {
            return mb < 100.0
                ? string.Create(CultureInfo.InvariantCulture, $"{mb:F1} MB/s")
                : string.Create(CultureInfo.InvariantCulture, $"{mb:F0} MB/s");
        }

        var gb = mb / 1024.0;
        return string.Create(CultureInfo.InvariantCulture, $"{gb:F2} GB/s");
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
