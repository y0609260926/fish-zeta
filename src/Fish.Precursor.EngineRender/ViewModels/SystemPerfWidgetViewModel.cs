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

    private static readonly SolidColorBrush CpuNormalBrush = Freeze(Color.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush RamNormalBrush = Freeze(Color.FromRgb(74, 222, 128));
    private static readonly SolidColorBrush GpuNormalBrush = Freeze(Color.FromRgb(192, 132, 252));
    private static readonly SolidColorBrush LoadWarnBrush = Freeze(Color.FromRgb(251, 191, 36));
    private static readonly SolidColorBrush LoadHighBrush = Freeze(Color.FromRgb(248, 113, 113));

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

    public override double MinWidth => 316;
    public override double MinHeight => 216;

    [ObservableProperty]
    public partial bool IsEngineAvailable { get; set; }

    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double CpuPercent { get; set; }

    [ObservableProperty]
    public partial string CpuPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial string CpuDetailText { get; set; } = "--";

    [ObservableProperty]
    public partial double MemoryPercent { get; set; }

    [ObservableProperty]
    public partial string MemoryPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial string MemoryDetailText { get; set; } = "-- / -- GB";

    [ObservableProperty]
    public partial bool GpuAvailable { get; set; }

    [ObservableProperty]
    public partial string GpuName { get; set; } = "GPU";

    [ObservableProperty]
    public partial double GpuPercent { get; set; }

    [ObservableProperty]
    public partial string GpuPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial double GpuVramPercent { get; set; }

    [ObservableProperty]
    public partial string GpuVramDetailText { get; set; } = "-- / -- GB";

    [ObservableProperty]
    public partial string GpuVramPercentText { get; set; } = "--%";

    [ObservableProperty]
    public partial Brush CpuGaugeBrush { get; set; } = CpuNormalBrush;

    [ObservableProperty]
    public partial Brush MemoryGaugeBrush { get; set; } = RamNormalBrush;

    [ObservableProperty]
    public partial Brush GpuGaugeBrush { get; set; } = GpuNormalBrush;

    [ObservableProperty]
    public partial IReadOnlyList<double> CpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> GpuHistory { get; set; } = [];

    public string CpuLabel => "CPU";
    public string MemoryLabel => IsChineseUi ? "内存" : "RAM";
    public string GpuLabel => "GPU";
    public string VramLabel => IsChineseUi ? "显存" : "VRAM";
    public string HistoryCaption => IsChineseUi ? "CPU / GPU 趋势" : "CPU / GPU Trend";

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
            CpuGaugeBrush = ResolveLoadBrush(snap.CpuTotalPercent, CpuNormalBrush, warnAt: 75, highAt: 90);
            CpuPercentText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.CpuTotalPercent):0}%");

            var freqText = snap.CpuFrequencyMhz >= 1000
                ? string.Create(CultureInfo.InvariantCulture, $"{snap.CpuFrequencyMhz / 1000.0:F2} GHz")
                : snap.CpuFrequencyMhz > 0 ? $"{snap.CpuFrequencyMhz} MHz" : "--";

            CpuDetailText = snap.CpuLogicalCores > 0
                ? (IsChineseUi ? $"{freqText} · {snap.CpuLogicalCores}T" : $"{freqText} · {snap.CpuLogicalCores}T")
                : freqText;

            AppendHistory(_cpuHistoryBuffer, snap.CpuTotalPercent);
            CpuHistory = _cpuHistoryBuffer.ToArray();
        }

        if (snap.HasMemoryData)
        {
            MemoryPercent = snap.MemoryUsedPercent;
            MemoryGaugeBrush = ResolveLoadBrush(snap.MemoryUsedPercent, RamNormalBrush, warnAt: 80, highAt: 92);
            MemoryPercentText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.MemoryUsedPercent):0}%");
            MemoryDetailText = string.Create(
                CultureInfo.InvariantCulture,
                $"{snap.MemoryUsedGiB:F1} / {snap.MemoryTotalGiB:F1} GB");
        }

        GpuAvailable = snap.GpuAvailable;
        GpuName = string.IsNullOrWhiteSpace(snap.GpuName) ? "GPU" : snap.GpuName;

        if (snap.HasGpuUtilData)
        {
            GpuPercent = snap.GpuUtilizationPercent;
            GpuGaugeBrush = ResolveLoadBrush(snap.GpuUtilizationPercent, GpuNormalBrush, warnAt: 80, highAt: 92);
            GpuPercentText = string.Create(CultureInfo.InvariantCulture, $"{Math.Round(snap.GpuUtilizationPercent):0}%");
            AppendHistory(_gpuHistoryBuffer, snap.GpuUtilizationPercent);
            GpuHistory = _gpuHistoryBuffer.ToArray();
        }
        else
        {
            GpuPercent = 0;
            GpuGaugeBrush = GpuNormalBrush;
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
    }

    private static Brush ResolveLoadBrush(double pct, Brush normal, double warnAt, double highAt)
    {
        if (pct >= highAt) return LoadHighBrush;
        if (pct >= warnAt) return LoadWarnBrush;
        return normal;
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
