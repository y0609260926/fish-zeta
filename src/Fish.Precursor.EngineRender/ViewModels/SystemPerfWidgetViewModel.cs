using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.Kernel.Engine;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.ViewModels;

public enum PerfChartChannel
{
    Overview = 0,
    Cpu = 1,
    Gpu = 2,
    Memory = 3
}

public sealed partial class SystemPerfWidgetViewModel : WidgetViewModelBase
{
    private const int HistoryCapacity = 40;
    private const double MinNetworkScaleBytesPerSec = 1024.0 * 1024.0;      // 1 MB/s floor
    private const double MinDiskScaleBytesPerSec = 10.0 * 1024.0 * 1024.0;  // 10 MB/s floor

    // Restrained Win11 Fluent semantic palette (Dark)
    private static readonly SolidColorBrush CpuDarkBrush = Freeze(Color.FromRgb(76, 194, 255));
    private static readonly SolidColorBrush RamDarkBrush = Freeze(Color.FromRgb(74, 214, 154));
    private static readonly SolidColorBrush GpuDarkBrush = Freeze(Color.FromRgb(168, 139, 250));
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
    private double _networkPeakBps = MinNetworkScaleBytesPerSec;
    private double _diskPeakBps = MinDiskScaleBytesPerSec;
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
    [NotifyPropertyChangedFor(nameof(HasBothIoChannels))]
    public partial bool HasNetworkData { get; set; }

    [ObservableProperty]
    public partial string NetworkRxText { get; set; } = "0 B/s";

    [ObservableProperty]
    public partial string NetworkTxText { get; set; } = "0 B/s";

    [ObservableProperty]
    public partial double NetworkActivityPercent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIoSection))]
    [NotifyPropertyChangedFor(nameof(HasBothIoChannels))]
    public partial bool HasDiskData { get; set; }

    [ObservableProperty]
    public partial string DiskReadText { get; set; } = "0 B/s";

    [ObservableProperty]
    public partial string DiskWriteText { get; set; } = "0 B/s";

    [ObservableProperty]
    public partial double DiskActivityPercent { get; set; }

    [ObservableProperty]
    public partial int SamplingIntervalMs { get; set; } = 1000;

    [ObservableProperty]
    public partial bool ShowMemoryTrend { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowIoSection))]
    public partial bool ShowIoMetrics { get; set; } = true;

    // Interactive focus channel state (Overview vs single-series deep inspection)
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverviewChannel))]
    [NotifyPropertyChangedFor(nameof(IsFocusedChannel))]
    [NotifyPropertyChangedFor(nameof(IsCpuFocused))]
    [NotifyPropertyChangedFor(nameof(IsGpuFocused))]
    [NotifyPropertyChangedFor(nameof(IsMemoryFocused))]
    public partial PerfChartChannel SelectedChannel { get; set; } = PerfChartChannel.Overview;

    [ObservableProperty]
    public partial IReadOnlyList<double> FocusedSeriesHistory { get; set; } = [];

    [ObservableProperty]
    public partial Brush FocusedSeriesBrush { get; set; } = CpuDarkBrush;

    [ObservableProperty]
    public partial string FocusedChannelStatText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string FocusedChannelMetaText { get; set; } = string.Empty;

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
    public partial Brush GaugeTickBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush BarNotchBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush InteractiveHoverBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush InteractivePressedBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush InteractiveSelectedBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush AmbientTintBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial IReadOnlyList<double> CpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> GpuHistory { get; set; } = [];

    [ObservableProperty]
    public partial IReadOnlyList<double> MemoryHistory { get; set; } = [];

    // Smooth responsive typography & gauge sizing across arbitrary resize dimensions
    [ObservableProperty]
    public partial double CompactHeroFontSize { get; set; } = 22.0;

    [ObservableProperty]
    public partial double CompactHeroLineHeight { get; set; } = 24.0;

    [ObservableProperty]
    public partial double StandardHeroFontSize { get; set; } = 28.0;

    [ObservableProperty]
    public partial double StandardHeroLineHeight { get; set; } = 30.0;

    [ObservableProperty]
    public partial double StandardGaugeSize { get; set; } = 44.0;

    [ObservableProperty]
    public partial double ExpandedHeroFontSize { get; set; } = 32.0;

    [ObservableProperty]
    public partial double ExpandedHeroLineHeight { get; set; } = 34.0;

    [ObservableProperty]
    public partial double ExpandedGaugeSize { get; set; } = 58.0;

    public bool ShowIoSection => ShowIoMetrics && (HasNetworkData || HasDiskData);
    public bool HasBothIoChannels => HasNetworkData && HasDiskData;
    public bool IsOverviewChannel => SelectedChannel == PerfChartChannel.Overview;
    public bool IsFocusedChannel => SelectedChannel != PerfChartChannel.Overview;
    public bool IsCpuFocused => SelectedChannel == PerfChartChannel.Cpu;
    public bool IsGpuFocused => SelectedChannel == PerfChartChannel.Gpu;
    public bool IsMemoryFocused => SelectedChannel == PerfChartChannel.Memory;

    public string CpuLabel => "CPU";
    public string MemoryLabel => IsChineseUi ? "内存" : "RAM";
    public string GpuLabel => "GPU";
    public string VramLabel => IsChineseUi ? "显存" : "VRAM";
    public string NetworkLabel => IsChineseUi ? "网络" : "NET";
    public string DiskLabel => IsChineseUi ? "磁盘" : "DISK";
    public string DiskReadPrefix => IsChineseUi ? "读" : "R";
    public string DiskWritePrefix => IsChineseUi ? "写" : "W";
    public string OverviewTabLabel => IsChineseUi ? "总览" : "All";
    public string HistoryCaption => IsChineseUi ? "实时趋势" : "Live Trend";
    public string FocusMetricTooltip => IsChineseUi ? "点击聚焦此项波形" : "Click to focus waveform";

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

        RebuildThemeBrushes();
        UpdateFocusedSeriesState();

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
        WidgetSizePreset.Expanded => (432, 328),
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

    protected override void OnLogicalSizeChanged(double logicalWidth, double logicalHeight, WidgetLayoutTier tier)
    {
        var compactFactor = Math.Clamp((Math.Min(logicalWidth / 264.0, logicalHeight / 124.0) - 0.85) / 0.45, 0.0, 1.0);
        CompactHeroFontSize = Math.Round(20.0 + compactFactor * 4.5, 1);
        CompactHeroLineHeight = CompactHeroFontSize + 2.0;

        var stdFactor = Math.Clamp(Math.Min((logicalWidth - 296.0) / 96.0, (logicalHeight - 184.0) / 100.0), 0.0, 1.0);
        StandardHeroFontSize = Math.Round(24.0 + stdFactor * 6.0, 1);
        StandardHeroLineHeight = StandardHeroFontSize + 2.0;
        StandardGaugeSize = Math.Round(38.0 + stdFactor * 10.0, 1);

        var expFactor = Math.Clamp(Math.Min((logicalWidth - 352.0) / 120.0, (logicalHeight - 288.0) / 100.0), 0.0, 1.0);
        ExpandedHeroFontSize = Math.Round(28.0 + expFactor * 7.0, 1);
        ExpandedHeroLineHeight = ExpandedHeroFontSize + 2.0;
        ExpandedGaugeSize = Math.Round(52.0 + expFactor * 10.0, 1);
    }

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

    partial void OnSelectedChannelChanged(PerfChartChannel value)
    {
        UpdateFocusedSeriesState();
        RebuildAmbientTintBrush();
    }

    [RelayCommand]
    public void SelectChannel(PerfChartChannel channel)
    {
        if (!Enum.IsDefined(channel))
            return;
        SelectedChannel = channel;
    }

    [RelayCommand]
    public void ToggleChannelFocus(PerfChartChannel channel)
    {
        if (!Enum.IsDefined(channel))
            return;
        SelectedChannel = SelectedChannel == channel ? PerfChartChannel.Overview : channel;
    }

    public override bool HandleEscapeKey()
    {
        if (base.HandleEscapeKey())
            return true;

        if (SelectedChannel != PerfChartChannel.Overview)
        {
            SelectedChannel = PerfChartChannel.Overview;
            return true;
        }

        return false;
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

        GaugeTickBrush = IsLightTheme
            ? CreateFrozenBrush(Color.FromArgb(44, 15, 23, 42))
            : CreateFrozenBrush(Color.FromArgb(48, 255, 255, 255));
        BarNotchBrush = IsLightTheme
            ? CreateFrozenBrush(Color.FromArgb(38, 245, 246, 249))
            : CreateFrozenBrush(Color.FromArgb(60, 16, 18, 24));
        InteractiveHoverBrush = IsLightTheme
            ? CreateFrozenBrush(Color.FromArgb(14, 15, 23, 42))
            : CreateFrozenBrush(Color.FromArgb(16, 255, 255, 255));
        InteractivePressedBrush = IsLightTheme
            ? CreateFrozenBrush(Color.FromArgb(24, 15, 23, 42))
            : CreateFrozenBrush(Color.FromArgb(28, 255, 255, 255));
        InteractiveSelectedBrush = IsLightTheme
            ? CreateFrozenBrush(Color.FromArgb(20, 15, 23, 42))
            : CreateFrozenBrush(Color.FromArgb(24, 255, 255, 255));

        UpdateSemanticMetricBrushes();
        UpdateFocusedSeriesState();
        RebuildAmbientTintBrush();
    }

    private void RebuildAmbientTintBrush()
    {
        var baseBrush = SelectedChannel switch
        {
            PerfChartChannel.Cpu => CpuSeriesBrush,
            PerfChartChannel.Gpu => GpuSeriesBrush,
            PerfChartChannel.Memory => MemorySeriesBrush,
            _ => CpuSeriesBrush
        };

        var c = baseBrush is SolidColorBrush scb ? scb.Color : Color.FromRgb(76, 194, 255);
        byte alpha = SelectedChannel == PerfChartChannel.Overview
            ? (IsLightTheme ? (byte)11 : (byte)16)
            : (IsLightTheme ? (byte)18 : (byte)28);

        var grad = new RadialGradientBrush
        {
            Center = new Point(0.16, 0.06),
            GradientOrigin = new Point(0.16, 0.06),
            RadiusX = 0.72,
            RadiusY = 0.56
        };
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(alpha, c.R, c.G, c.B), 0.0));
        grad.GradientStops.Add(new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1.0));
        grad.Freeze();
        AmbientTintBrush = grad;
    }

    private void UpdateSemanticMetricBrushes()
    {
        CpuGaugeBrush = ResolveLoadBrush(CpuPercent, IsLightTheme ? CpuLightBrush : CpuDarkBrush, warnAt: 75, highAt: 90);
        MemoryGaugeBrush = ResolveLoadBrush(MemoryPercent, IsLightTheme ? RamLightBrush : RamDarkBrush, warnAt: 80, highAt: 92);
        GpuGaugeBrush = ResolveLoadBrush(GpuPercent, IsLightTheme ? GpuLightBrush : GpuDarkBrush, warnAt: 80, highAt: 92);
    }

    private void UpdateFocusedSeriesState()
    {
        switch (SelectedChannel)
        {
            case PerfChartChannel.Cpu:
                FocusedSeriesHistory = CpuHistory;
                FocusedSeriesBrush = CpuSeriesBrush;
                FocusedChannelStatText = FormatWindowStats(_cpuHistoryBuffer);
                FocusedChannelMetaText = CpuDetailText;
                break;

            case PerfChartChannel.Gpu:
                FocusedSeriesHistory = GpuHistory;
                FocusedSeriesBrush = GpuSeriesBrush;
                FocusedChannelStatText = FormatWindowStats(_gpuHistoryBuffer);
                FocusedChannelMetaText = GpuDisplayName;
                break;

            case PerfChartChannel.Memory:
                FocusedSeriesHistory = MemoryHistory;
                FocusedSeriesBrush = MemorySeriesBrush;
                FocusedChannelStatText = FormatWindowStats(_memoryHistoryBuffer);
                FocusedChannelMetaText = MemoryDetailText;
                break;

            default:
                FocusedSeriesHistory = [];
                FocusedSeriesBrush = CpuSeriesBrush;
                FocusedChannelStatText = string.Empty;
                FocusedChannelMetaText = string.Empty;
                break;
        }
    }

    private string FormatWindowStats(List<double> buffer)
    {
        if (buffer.Count == 0)
            return string.Empty;

        var sum = 0.0;
        var peak = 0.0;
        for (var i = 0; i < buffer.Count; i++)
        {
            var v = buffer[i];
            sum += v;
            if (v > peak)
                peak = v;
        }

        var avg = sum / buffer.Count;
        return IsChineseUi
            ? string.Create(CultureInfo.InvariantCulture, $"均值 {Math.Round(avg):0}% · 峰值 {Math.Round(peak):0}%")
            : string.Create(CultureInfo.InvariantCulture, $"Avg {Math.Round(avg):0}% · Peak {Math.Round(peak):0}%");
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
            NetworkActivityPercent = ComputeThroughputActivity(
                snap.NetworkRxBytesPerSec + (double)snap.NetworkTxBytesPerSec,
                ref _networkPeakBps,
                MinNetworkScaleBytesPerSec);
        }
        else
        {
            NetworkActivityPercent = 0.0;
        }

        HasDiskData = snap.HasDiskData;
        if (snap.HasDiskData)
        {
            DiskReadText = FormatByteRate(snap.DiskReadBytesPerSec);
            DiskWriteText = FormatByteRate(snap.DiskWriteBytesPerSec);
            DiskActivityPercent = ComputeThroughputActivity(
                snap.DiskReadBytesPerSec + (double)snap.DiskWriteBytesPerSec,
                ref _diskPeakBps,
                MinDiskScaleBytesPerSec);
        }
        else
        {
            DiskActivityPercent = 0.0;
        }

        UpdateSemanticMetricBrushes();
        UpdateFocusedSeriesState();
    }

    private static double ComputeThroughputActivity(double totalBytesPerSec, ref double rollingPeakBps, double floorBps)
    {
        if (totalBytesPerSec <= 1.0)
        {
            rollingPeakBps = Math.Max(floorBps, rollingPeakBps * 0.94);
            return 0.0;
        }

        rollingPeakBps = Math.Max(floorBps, Math.Max(totalBytesPerSec, rollingPeakBps * 0.96));
        return Math.Clamp((totalBytesPerSec / rollingPeakBps) * 100.0, 2.0, 100.0);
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
