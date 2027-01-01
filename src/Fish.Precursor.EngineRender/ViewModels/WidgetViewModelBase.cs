using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.ViewModels;

public enum WidgetLayoutTier
{
    Compact = 0,
    Standard = 1,
    Expanded = 2
}

public abstract partial class WidgetViewModelBase : ObservableObject, IDisposable
{
    public const double MinElementScale = 0.75;
    public const double MaxElementScale = 1.50;

    public WidgetInstanceConfig Config { get; }
    protected IWidgetHostContext Host { get; }

    public string Id => Config.Id;
    public PrecursorWidgetKind Kind => Config.Kind;

    public virtual double MinWidth => 220;
    public virtual double MinHeight => 104;

    public double EffectiveMinWidth => Math.Round(MinWidth * EffectiveElementScale);
    public double EffectiveMinHeight => Math.Round(MinHeight * EffectiveElementScale);
    public double OverlayElementScale => Math.Clamp(EffectiveElementScale, 0.90, 1.25);
    public bool UseIdealTextFormatting => MonitorDpiScale > 1.05 || Math.Abs(EffectiveElementScale - 1.0) > 0.01;

    /// <summary>
    /// When true, the widget renders its own full-bleed atmospheric surface directly over the DWM Acrylic layer
    /// instead of painting the theme's neutral SurfaceBrush underneath.
    /// </summary>
    protected virtual bool UsesTransparentHostSurface => false;

    /// <summary>
    /// When true, floating window chrome (action pill, resize handle, outer hairline, settings scrim) uses dark-surface
    /// white styling regardless of the OS Light/Dark theme (e.g., atmospheric sky cards).
    /// </summary>
    protected virtual bool UsesDarkOverlayChrome => false;

    [ObservableProperty]
    public partial string Title { get; set; }

    [ObservableProperty]
    public partial double X { get; set; }

    [ObservableProperty]
    public partial double Y { get; set; }

    [ObservableProperty]
    public partial double Width { get; set; }

    [ObservableProperty]
    public partial double Height { get; set; }

    [ObservableProperty]
    public partial int PageIndex { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveBackdropOpacity))]
    public partial double SurfaceOpacity { get; set; }

    [ObservableProperty]
    public partial int OpacityPercent { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EffectiveBackdropOpacity))]
    public partial bool EnableBlur { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockTooltip))]
    public partial bool IsLocked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OuterCornerRadiusValue))]
    [NotifyPropertyChangedFor(nameof(OuterCornerRadius))]
    public partial WidgetCornerStyle CornerStyle { get; set; }

    [ObservableProperty]
    public partial WidgetSizePreset ActiveSizePreset { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(UseIdealTextFormatting))]
    public partial double MonitorDpiScale { get; set; } = 1.0;

    [ObservableProperty]
    public partial double AutoDisplayScale { get; set; } = 1.0;

    [ObservableProperty]
    public partial bool IsAutoElementScale { get; set; } = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(OverlayElementScale))]
    [NotifyPropertyChangedFor(nameof(EffectiveMinWidth))]
    [NotifyPropertyChangedFor(nameof(EffectiveMinHeight))]
    [NotifyPropertyChangedFor(nameof(UseIdealTextFormatting))]
    public partial double EffectiveElementScale { get; set; } = 1.0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ElementScaleText))]
    public partial int ElementScalePercent { get; set; } = 100;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompactLayout))]
    [NotifyPropertyChangedFor(nameof(IsStandardLayout))]
    [NotifyPropertyChangedFor(nameof(IsExpandedLayout))]
    public partial WidgetLayoutTier LayoutTier { get; set; } = WidgetLayoutTier.Standard;

    [ObservableProperty]
    public partial bool IsWideCompactLayout { get; set; }

    [ObservableProperty]
    public partial bool IsSettingsOpen { get; set; }

    [ObservableProperty]
    public partial bool IsLightTheme { get; set; }

    [ObservableProperty]
    public partial Brush SurfaceBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush BorderBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush PrimaryTextBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush SecondaryTextBrush { get; set; } = Brushes.LightGray;

    [ObservableProperty]
    public partial Brush MutedTextBrush { get; set; } = Brushes.Gray;

    [ObservableProperty]
    public partial Brush CardTileBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush CardBorderBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush TopHighlightBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush DividerBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush PillSurfaceBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush TrackBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush AccentBrush { get; set; } = Brushes.DeepSkyBlue;

    [ObservableProperty]
    public partial Brush AccentSubtleFillBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush AccentSubtleBorderBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush AccentOnColorBrush { get; set; } = Brushes.Black;

    [ObservableProperty]
    public partial Brush SettingsOverlayBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush OverlayPrimaryTextBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush OverlaySecondaryTextBrush { get; set; } = Brushes.LightGray;

    [ObservableProperty]
    public partial Brush OverlayMutedTextBrush { get; set; } = Brushes.Gray;

    [ObservableProperty]
    public partial Brush OverlayDividerBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush OverlayTrackBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush SwitchTrackOffBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush SwitchTrackHoverBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush SwitchTrackInnerShadowBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush SwitchThumbOffBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush SwitchThumbOnBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush SwitchThumbBorderBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush SwitchThumbGripOffBrush { get; set; } = Brushes.Gray;

    [ObservableProperty]
    public partial Brush SwitchThumbGripOnBrush { get; set; } = Brushes.DeepSkyBlue;

    [ObservableProperty]
    public partial Brush ControlFillBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ControlHoverBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ControlPressedBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ChromePillBackgroundBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ChromePillBorderBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ChromeIconBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush ChromeButtonHoverBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ChromeButtonPressedBrush { get; set; } = Brushes.Transparent;

    public bool IsCompactLayout => LayoutTier == WidgetLayoutTier.Compact;
    public bool IsStandardLayout => LayoutTier == WidgetLayoutTier.Standard;
    public bool IsExpandedLayout => LayoutTier == WidgetLayoutTier.Expanded;

    public double OuterCornerRadiusValue => CornerStyle switch
    {
        WidgetCornerStyle.RoundSmall => 4.0,
        WidgetCornerStyle.Sharp => 0.0,
        _ => 8.0
    };

    public CornerRadius OuterCornerRadius => new(OuterCornerRadiusValue);

    public double EffectiveBackdropOpacity => EnableBlur ? SurfaceOpacity : Math.Max(SurfaceOpacity, 0.94);

    public bool IsChineseUi => Host.IsChineseUi;
    public string LockTooltip => IsLocked
        ? (IsChineseUi ? "已锁定位置（点击解锁）" : "Position locked (click to unlock)")
        : (IsChineseUi ? "锁定此小组件位置" : "Lock widget position");
    public string SettingsActionTooltip => IsChineseUi ? "小组件设置" : "Widget settings";
    public string RefreshActionTooltip => IsChineseUi ? "立即刷新" : "Refresh";
    public string RemoveActionTooltip => IsChineseUi ? "移除小组件" : "Remove widget";

    // Shared Quick Settings labels
    public string SettingsDoneLabel => IsChineseUi ? "完成" : "Done";
    public string SettingsSizeLabel => IsChineseUi ? "尺寸布局" : "Size";
    public string SettingsSizeCompactLabel => IsChineseUi ? "紧凑" : "Compact";
    public string SettingsSizeStandardLabel => IsChineseUi ? "标准" : "Standard";
    public string SettingsSizeExpandedLabel => IsChineseUi ? "展开" : "Expanded";
    public string SettingsElementScaleLabel => IsChineseUi ? "元素大小" : "Scale";
    public string SettingsScaleAutoLabel => IsChineseUi ? "自动" : "Auto";
    public string SettingsScaleAutoTooltip => IsChineseUi
        ? "根据高分屏分辨率自动适配元素大小"
        : "Auto-adapt element size for high-resolution displays";
    public string ElementScaleText => $"{ElementScalePercent}%";
    public string SettingsCornersLabel => IsChineseUi ? "圆角" : "Corners";
    public string SettingsCornerRoundLabel => IsChineseUi ? "圆润" : "Round";
    public string SettingsCornerSmallLabel => IsChineseUi ? "微圆" : "Small";
    public string SettingsCornerSharpLabel => IsChineseUi ? "直角" : "Sharp";
    public string SettingsOpacityLabel => IsChineseUi ? "不透明度" : "Opacity";
    public string SettingsBlurLabel => IsChineseUi ? "亚克力模糊" : "Acrylic Blur";
    public string OpacityPercentText => $"{OpacityPercent}%";

    public event Action? BackdropChanged;
    public event Action? RefreshTriggered;

    private bool _initializing = true;
    private bool _syncingElementScale;

    protected WidgetViewModelBase(WidgetInstanceConfig config, IWidgetHostContext host)
    {
        Config = config;
        Host = host;

        Title = string.IsNullOrWhiteSpace(config.Title)
            ? (config.Kind == PrecursorWidgetKind.Weather
                ? (host.IsChineseUi ? "天气" : "Weather")
                : (host.IsChineseUi ? "系统性能" : "System Performance"))
            : config.Title;
        X = config.X;
        Y = config.Y;
        Width = Math.Max(MinWidth, config.Width);
        Height = Math.Max(MinHeight, config.Height);
        PageIndex = config.PageIndex;
        SurfaceOpacity = Math.Clamp(config.Opacity, 0.35, 1.0);
        OpacityPercent = (int)Math.Round(SurfaceOpacity * 100.0);
        EnableBlur = config.EnableBlur;
        IsLocked = config.IsLocked;
        CornerStyle = Enum.IsDefined(config.CornerStyle) ? config.CornerStyle : WidgetCornerStyle.Round;
        ActiveSizePreset = Enum.IsDefined(config.SizePreset) ? config.SizePreset : WidgetSizePreset.Standard;

        var initialMetrics = host.GetDisplayMetricsForRect(new WidgetRect(X, Y, Width, Height));
        MonitorDpiScale = initialMetrics.MaxDpiScale;
        AutoDisplayScale = ComputeAutoDisplayScale(initialMetrics);

        var hasManualScale = double.IsFinite(config.ElementScale) && config.ElementScale > 0.0;
        IsAutoElementScale = !hasManualScale;
        var initialScale = hasManualScale
            ? Math.Clamp(Math.Round(config.ElementScale, 2), MinElementScale, MaxElementScale)
            : ResolvePassiveAutoScale(AutoDisplayScale, Width, Height, ActiveSizePreset);
        EffectiveElementScale = initialScale;
        ElementScalePercent = (int)Math.Round(initialScale * 100.0);

        _initializing = false;
        UpdateLayoutTier(Width, Height);
        ApplyTheme(host.IsLightTheme);
    }

    public static double ComputeAutoDisplayScale(WidgetDisplayMetrics metrics)
    {
        var workW = metrics.WorkAreaWidthDips > 0 ? metrics.WorkAreaWidthDips : 1920.0;
        var workH = metrics.WorkAreaHeightDips > 0 ? metrics.WorkAreaHeightDips : 1040.0;
        var logicalRatio = Math.Min(workW / 1920.0, workH / 1040.0);
        if (logicalRatio <= 1.04)
            return 1.0;

        var raw = 1.0 + (logicalRatio - 1.0) * 0.45;
        var stepped = Math.Round(raw * 20.0) / 20.0;
        return Math.Clamp(stepped, 1.0, 1.45);
    }

    public void UpdateDisplayMetrics(WidgetDisplayMetrics metrics)
    {
        var dpi = metrics.MaxDpiScale;
        var autoScale = ComputeAutoDisplayScale(metrics);
        var dpiChanged = Math.Abs(MonitorDpiScale - dpi) > 0.01;
        var autoChanged = Math.Abs(AutoDisplayScale - autoScale) > 0.005;

        MonitorDpiScale = dpi;
        AutoDisplayScale = autoScale;

        if (IsAutoElementScale)
        {
            var resolved = ResolvePassiveAutoScale(autoScale, Width, Height, ActiveSizePreset);
            if (Math.Abs(EffectiveElementScale - resolved) > 0.005)
            {
                SetEffectiveElementScaleInternal(resolved);
                UpdateLayoutTier(Width, Height);
            }
        }
        else if (dpiChanged || autoChanged)
        {
            OnPropertyChanged(nameof(UseIdealTextFormatting));
        }
    }

    partial void OnElementScalePercentChanged(int value)
    {
        if (_initializing || _syncingElementScale)
            return;

        ApplyManualElementScale(value / 100.0);
    }

    [RelayCommand]
    public void EnableAutoElementScale()
    {
        var previousTier = LayoutTier;
        Config.ElementScale = 0.0;
        IsAutoElementScale = true;

        var targetScale = AutoDisplayScale;
        SetEffectiveElementScaleInternal(targetScale);
        EnsureWindowFitsTierForScale(previousTier, targetScale);
        UpdateLayoutTier(Width, Height);
        Host.NotifyConfigChanged();
    }

    [RelayCommand]
    public void SetElementScalePercent(int percent)
    {
        ApplyManualElementScale(percent / 100.0);
    }

    private void ApplyManualElementScale(double scale)
    {
        var clamped = Math.Clamp(Math.Round(scale, 2), MinElementScale, MaxElementScale);
        if (!IsAutoElementScale
            && Math.Abs(EffectiveElementScale - clamped) < 0.001
            && Math.Abs(Config.ElementScale - clamped) < 0.001)
        {
            return;
        }

        var previousTier = LayoutTier;

        Config.ElementScale = clamped;
        IsAutoElementScale = false;
        SetEffectiveElementScaleInternal(clamped);
        EnsureWindowFitsTierForScale(previousTier, clamped);
        UpdateLayoutTier(Width, Height);
        Host.NotifyConfigChanged();
    }

    private void SetEffectiveElementScaleInternal(double scale)
    {
        EffectiveElementScale = scale;
        var pct = (int)Math.Round(scale * 100.0);
        if (ElementScalePercent != pct)
        {
            _syncingElementScale = true;
            try
            {
                ElementScalePercent = pct;
            }
            finally
            {
                _syncingElementScale = false;
            }
        }
    }

    private double ResolvePassiveAutoScale(double autoScale, double width, double height, WidgetSizePreset preset)
    {
        if (autoScale <= 1.005)
            return 1.0;

        var tier = preset switch
        {
            WidgetSizePreset.Compact => WidgetLayoutTier.Compact,
            WidgetSizePreset.Expanded => WidgetLayoutTier.Expanded,
            _ => WidgetLayoutTier.Standard
        };
        var (minLogicalW, minLogicalH) = GetMinLogicalSizeForTier(tier);
        if (minLogicalW <= 0 || minLogicalH <= 0)
            return autoScale;

        var maxFit = Math.Min(width / minLogicalW, height / minLogicalH);
        if (maxFit >= autoScale)
            return autoScale;

        var safe = Math.Floor(maxFit * 20.0) / 20.0;
        return Math.Clamp(safe, 1.0, autoScale);
    }

    private void EnsureWindowFitsTierForScale(WidgetLayoutTier tier, double scale)
    {
        var (minLogicalW, minLogicalH) = GetMinLogicalSizeForTier(tier);
        var requiredW = Math.Max(EffectiveMinWidth, Math.Ceiling(minLogicalW * scale));
        var requiredH = Math.Max(EffectiveMinHeight, Math.Ceiling(minLogicalH * scale));

        if (Width < requiredW || Height < requiredH)
        {
            var nextW = Math.Max(Width, requiredW);
            var nextH = Math.Max(Height, requiredH);
            var clamped = Host.ClampToVisibleMonitors(new WidgetRect(X, Y, nextW, nextH));
            UpdateBounds(clamped, persist: false);
        }
    }

    partial void OnWidthChanged(double value)
    {
        if (!_initializing)
            UpdateLayoutTier(value, Height);
    }

    partial void OnHeightChanged(double value)
    {
        if (!_initializing)
            UpdateLayoutTier(Width, value);
    }

    partial void OnOpacityPercentChanged(int value)
    {
        OnPropertyChanged(nameof(OpacityPercentText));
        if (_initializing)
            return;

        var clamped = Math.Clamp(value, 35, 100);
        var normalized = clamped / 100.0;
        if (Math.Abs(SurfaceOpacity - normalized) > 0.001)
        {
            SurfaceOpacity = normalized;
            Config.Opacity = normalized;
            RebuildThemeBrushes();
            Host.NotifyConfigChanged();
        }
    }

    partial void OnEnableBlurChanged(bool value)
    {
        if (_initializing)
            return;

        if (Config.EnableBlur != value)
        {
            Config.EnableBlur = value;
            RebuildThemeBrushes();
            BackdropChanged?.Invoke();
            Host.NotifyConfigChanged();
        }
    }

    protected virtual (double Width, double Height) GetPresetSize(WidgetSizePreset preset) => preset switch
    {
        WidgetSizePreset.Compact => (264, 124),
        WidgetSizePreset.Expanded => (416, 320),
        _ => (352, 240)
    };

    protected virtual (double Width, double Height) GetMinLogicalSizeForTier(WidgetLayoutTier tier) => tier switch
    {
        WidgetLayoutTier.Compact => (MinWidth, MinHeight),
        WidgetLayoutTier.Expanded => (336, 292),
        _ => (292, 180)
    };

    protected virtual WidgetLayoutTier ComputeLayoutTier(double width, double height)
    {
        if (height < 176 || width < 292)
            return WidgetLayoutTier.Compact;
        if (height >= 288 && width >= 332)
            return WidgetLayoutTier.Expanded;
        return WidgetLayoutTier.Standard;
    }

    protected virtual bool ComputeIsWideCompact(double width, double height, WidgetLayoutTier tier)
        => tier == WidgetLayoutTier.Compact && width >= 312 && height < 176;

    protected virtual void OnLogicalSizeChanged(double logicalWidth, double logicalHeight, WidgetLayoutTier tier)
    {
    }

    protected void UpdateLayoutTier(double width, double height)
    {
        var scale = EffectiveElementScale > 0.1 ? EffectiveElementScale : 1.0;
        var logicalW = width / scale;
        var logicalH = height / scale;

        var tier = ComputeLayoutTier(logicalW, logicalH);
        LayoutTier = tier;
        IsWideCompactLayout = ComputeIsWideCompact(logicalW, logicalH, tier);
        ActiveSizePreset = tier switch
        {
            WidgetLayoutTier.Compact => WidgetSizePreset.Compact,
            WidgetLayoutTier.Expanded => WidgetSizePreset.Expanded,
            _ => WidgetSizePreset.Standard
        };
        Config.SizePreset = ActiveSizePreset;
        OnLogicalSizeChanged(logicalW, logicalH, tier);
    }

    public void UpdateBounds(WidgetRect rect, bool persist = true)
    {
        X = rect.X;
        Y = rect.Y;
        Width = Math.Max(EffectiveMinWidth, rect.Width);
        Height = Math.Max(EffectiveMinHeight, rect.Height);

        Config.X = X;
        Config.Y = Y;
        Config.Width = Width;
        Config.Height = Height;

        if (persist)
            Host.NotifyConfigChanged();
    }

    public void SyncFromConfigLayout()
    {
        X = Config.X;
        Y = Config.Y;
        Width = Math.Max(EffectiveMinWidth, Config.Width);
        Height = Math.Max(EffectiveMinHeight, Config.Height);
        PageIndex = Config.PageIndex;
    }

    [RelayCommand]
    public void ToggleSettings()
    {
        var opening = !IsSettingsOpen;
        if (opening)
            OnBeforeSettingsOpen();
        IsSettingsOpen = opening;
    }

    [RelayCommand]
    public void CloseSettings()
    {
        IsSettingsOpen = false;
    }

    [RelayCommand]
    public void ApplySizePreset(WidgetSizePreset preset)
    {
        var targetScale = IsAutoElementScale ? AutoDisplayScale : EffectiveElementScale;
        if (Math.Abs(EffectiveElementScale - targetScale) > 0.005)
            SetEffectiveElementScaleInternal(targetScale);

        var (baseW, baseH) = GetPresetSize(preset);
        var targetW = Math.Round(baseW * targetScale);
        var targetH = Math.Round(baseH * targetScale);
        var clamped = Host.ClampToVisibleMonitors(new WidgetRect(X, Y, targetW, targetH));
        UpdateBounds(clamped, persist: true);
        ActiveSizePreset = preset;
        Config.SizePreset = preset;
    }

    [RelayCommand]
    public void SetCornerStyle(WidgetCornerStyle style)
    {
        if (!Enum.IsDefined(style) || CornerStyle == style)
            return;

        CornerStyle = style;
        Config.CornerStyle = style;
        BackdropChanged?.Invoke();
        Host.NotifyConfigChanged();
    }

    [RelayCommand]
    public void ToggleBlur()
    {
        EnableBlur = !EnableBlur;
    }

    [RelayCommand]
    public void ToggleLocalLock()
    {
        IsLocked = !IsLocked;
        Config.IsLocked = IsLocked;
        Host.NotifyConfigChanged();
    }

    protected virtual void OnBeforeSettingsOpen()
    {
    }

    public virtual bool HandleEscapeKey()
    {
        if (IsSettingsOpen)
        {
            IsSettingsOpen = false;
            return true;
        }
        return false;
    }

    public void ApplyTheme(bool isLight)
    {
        IsLightTheme = isLight;
        RebuildThemeBrushes();
    }

    protected void RaiseBackdropChanged() => BackdropChanged?.Invoke();

    protected void NotifyRefreshTriggered() => RefreshTriggered?.Invoke();

    protected virtual void RebuildThemeBrushes()
    {
        var effectiveOpacity = EffectiveBackdropOpacity;
        var alpha = (byte)Math.Clamp(Math.Round(effectiveOpacity * 255.0), 48, 255);
        TopHighlightBrush = Brushes.Transparent;

        var useLightInk = !IsLightTheme || UsesDarkOverlayChrome;
        var accentColor = ResolveAccentColor(!useLightInk);

        if (IsLightTheme)
        {
            SurfaceBrush = UsesTransparentHostSurface
                ? Brushes.Transparent
                : CreateFrozenBrush(Color.FromArgb(alpha, 245, 246, 249));
            BorderBrush = UsesDarkOverlayChrome
                ? CreateFrozenBrush(Color.FromArgb(36, 255, 255, 255))
                : CreateFrozenBrush(Color.FromArgb(30, 0, 0, 0));
            DividerBrush = CreateFrozenBrush(Color.FromArgb(20, 0, 0, 0));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(240, 17, 20, 26));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(178, 28, 34, 44));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(132, 48, 56, 70));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(14, 15, 23, 42));
            CardBorderBrush = CreateFrozenBrush(Color.FromArgb(20, 15, 23, 42));
            PillSurfaceBrush = CreateFrozenBrush(Color.FromArgb(14, 15, 23, 42));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(26, 15, 23, 42));
        }
        else
        {
            SurfaceBrush = UsesTransparentHostSurface
                ? Brushes.Transparent
                : CreateFrozenBrush(Color.FromArgb(alpha, 22, 24, 29));
            BorderBrush = CreateFrozenBrush(Color.FromArgb(32, 255, 255, 255));
            DividerBrush = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(246, 255, 255, 255));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(198, 234, 239, 247));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(138, 198, 208, 222));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(15, 255, 255, 255));
            CardBorderBrush = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
            PillSurfaceBrush = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(28, 255, 255, 255));
        }

        AccentBrush = CreateFrozenBrush(accentColor);
        AccentSubtleFillBrush = CreateFrozenBrush(Color.FromArgb(useLightInk ? (byte)46 : (byte)32, accentColor.R, accentColor.G, accentColor.B));
        AccentSubtleBorderBrush = CreateFrozenBrush(Color.FromArgb(useLightInk ? (byte)150 : (byte)130, accentColor.R, accentColor.G, accentColor.B));
        AccentOnColorBrush = CreateFrozenBrush(GetRelativeLuminance(accentColor) > 0.45 ? Color.FromRgb(16, 18, 22) : Colors.White);
        var switchGripOn = GetRelativeLuminance(accentColor) > 0.55
            ? Blend(accentColor, Colors.Black, 0.25)
            : accentColor;
        SwitchThumbGripOnBrush = CreateFrozenBrush(switchGripOn);

        if (!useLightInk)
        {
            SettingsOverlayBrush = CreateFrozenBrush(Color.FromArgb(244, 246, 247, 250));
            OverlayPrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(240, 17, 20, 26));
            OverlaySecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(186, 28, 34, 44));
            OverlayMutedTextBrush = CreateFrozenBrush(Color.FromArgb(136, 48, 56, 70));
            OverlayDividerBrush = CreateFrozenBrush(Color.FromArgb(22, 0, 0, 0));
            OverlayTrackBrush = CreateFrozenBrush(Color.FromArgb(28, 15, 23, 42));
            SwitchTrackOffBrush = CreateFrozenBrush(Color.FromArgb(34, 0, 0, 0));
            SwitchTrackHoverBrush = CreateFrozenBrush(Color.FromArgb(46, 0, 0, 0));
            SwitchTrackInnerShadowBrush = CreateFrozenBrush(Color.FromArgb(22, 0, 0, 0));
            SwitchThumbOffBrush = CreateFrozenBrush(Colors.White);
            SwitchThumbOnBrush = CreateFrozenBrush(Colors.White);
            SwitchThumbBorderBrush = CreateFrozenBrush(Color.FromArgb(26, 0, 0, 0));
            SwitchThumbGripOffBrush = CreateFrozenBrush(Color.FromArgb(56, 0, 0, 0));
            ControlFillBrush = CreateFrozenBrush(Color.FromArgb(14, 15, 23, 42));
            ControlHoverBrush = CreateFrozenBrush(Color.FromArgb(24, 15, 23, 42));
            ControlPressedBrush = CreateFrozenBrush(Color.FromArgb(34, 15, 23, 42));

            ChromePillBackgroundBrush = CreateFrozenBrush(Color.FromArgb(236, 255, 255, 255));
            ChromePillBorderBrush = CreateFrozenBrush(Color.FromArgb(30, 0, 0, 0));
            ChromeIconBrush = CreateFrozenBrush(Color.FromArgb(216, 24, 28, 36));
            ChromeButtonHoverBrush = CreateFrozenBrush(Color.FromArgb(18, 0, 0, 0));
            ChromeButtonPressedBrush = CreateFrozenBrush(Color.FromArgb(32, 0, 0, 0));
        }
        else
        {
            SettingsOverlayBrush = CreateFrozenBrush(Color.FromArgb(240, 17, 20, 28));
            OverlayPrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(246, 255, 255, 255));
            OverlaySecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(204, 234, 239, 247));
            OverlayMutedTextBrush = CreateFrozenBrush(Color.FromArgb(144, 198, 208, 222));
            OverlayDividerBrush = CreateFrozenBrush(Color.FromArgb(24, 255, 255, 255));
            OverlayTrackBrush = CreateFrozenBrush(Color.FromArgb(32, 255, 255, 255));
            SwitchTrackOffBrush = CreateFrozenBrush(Color.FromArgb(36, 255, 255, 255));
            SwitchTrackHoverBrush = CreateFrozenBrush(Color.FromArgb(50, 255, 255, 255));
            SwitchTrackInnerShadowBrush = CreateFrozenBrush(Color.FromArgb(46, 0, 0, 0));
            SwitchThumbOffBrush = CreateFrozenBrush(Color.FromRgb(214, 220, 228));
            SwitchThumbOnBrush = CreateFrozenBrush(Colors.White);
            SwitchThumbBorderBrush = CreateFrozenBrush(Color.FromArgb(32, 0, 0, 0));
            SwitchThumbGripOffBrush = CreateFrozenBrush(Color.FromArgb(82, 0, 0, 0));
            ControlFillBrush = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
            ControlHoverBrush = CreateFrozenBrush(Color.FromArgb(32, 255, 255, 255));
            ControlPressedBrush = CreateFrozenBrush(Color.FromArgb(46, 255, 255, 255));

            ChromePillBackgroundBrush = CreateFrozenBrush(Color.FromArgb(212, 18, 21, 28));
            ChromePillBorderBrush = CreateFrozenBrush(Color.FromArgb(38, 255, 255, 255));
            ChromeIconBrush = CreateFrozenBrush(Color.FromArgb(236, 255, 255, 255));
            ChromeButtonHoverBrush = CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
            ChromeButtonPressedBrush = CreateFrozenBrush(Color.FromArgb(52, 255, 255, 255));
        }
    }

    private Color ResolveAccentColor(bool isLightSurface)
    {
        if (Host.SystemAccentColor is Color sys)
        {
            var lum = GetRelativeLuminance(sys);
            if (!isLightSurface && lum < 0.25)
                return Blend(sys, Colors.White, 0.38);
            if (isLightSurface && lum > 0.55)
                return Blend(sys, Colors.Black, 0.28);
            return sys;
        }

        return isLightSurface
            ? Color.FromRgb(0, 103, 192)
            : Color.FromRgb(76, 194, 255);
    }

    private static double GetRelativeLuminance(Color c)
        => (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

    private static Color Blend(Color a, Color b, double amount) => Color.FromRgb(
        (byte)Math.Clamp(Math.Round(a.R + (b.R - a.R) * amount), 0, 255),
        (byte)Math.Clamp(Math.Round(a.G + (b.G - a.G) * amount), 0, 255),
        (byte)Math.Clamp(Math.Round(a.B + (b.B - a.B) * amount), 0, 255));

    protected static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    public virtual void SetActive(bool active)
    {
    }

    public virtual void RefreshNow()
    {
        NotifyRefreshTriggered();
    }

    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
