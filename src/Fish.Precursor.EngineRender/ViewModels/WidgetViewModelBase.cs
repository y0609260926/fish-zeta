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
    public WidgetInstanceConfig Config { get; }
    protected IWidgetHostContext Host { get; }

    public string Id => Config.Id;
    public PrecursorWidgetKind Kind => Config.Kind;

    public virtual double MinWidth => 220;
    public virtual double MinHeight => 104;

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

        _initializing = false;
        UpdateLayoutTier(Width, Height);
        ApplyTheme(host.IsLightTheme);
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

    protected void UpdateLayoutTier(double width, double height)
    {
        var tier = ComputeLayoutTier(width, height);
        LayoutTier = tier;
        IsWideCompactLayout = ComputeIsWideCompact(width, height, tier);
        ActiveSizePreset = tier switch
        {
            WidgetLayoutTier.Compact => WidgetSizePreset.Compact,
            WidgetLayoutTier.Expanded => WidgetSizePreset.Expanded,
            _ => WidgetSizePreset.Standard
        };
        Config.SizePreset = ActiveSizePreset;
    }

    public void UpdateBounds(WidgetRect rect, bool persist = true)
    {
        X = rect.X;
        Y = rect.Y;
        Width = Math.Max(MinWidth, rect.Width);
        Height = Math.Max(MinHeight, rect.Height);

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
        Width = Math.Max(MinWidth, Config.Width);
        Height = Math.Max(MinHeight, Config.Height);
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
        var (targetW, targetH) = GetPresetSize(preset);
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

        if (!useLightInk)
        {
            SettingsOverlayBrush = CreateFrozenBrush(Color.FromArgb(244, 246, 247, 250));
            OverlayPrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(240, 17, 20, 26));
            OverlaySecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(186, 28, 34, 44));
            OverlayMutedTextBrush = CreateFrozenBrush(Color.FromArgb(136, 48, 56, 70));
            OverlayDividerBrush = CreateFrozenBrush(Color.FromArgb(22, 0, 0, 0));
            OverlayTrackBrush = CreateFrozenBrush(Color.FromArgb(28, 15, 23, 42));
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
