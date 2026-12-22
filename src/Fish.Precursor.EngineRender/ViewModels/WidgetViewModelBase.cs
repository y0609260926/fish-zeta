using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using Fish.Precursor.EngineRender.Contracts;
using Fish.Precursor.Kernel.Models;

namespace Fish.Precursor.EngineRender.ViewModels;

public abstract partial class WidgetViewModelBase : ObservableObject, IDisposable
{
    public WidgetInstanceConfig Config { get; }
    protected IWidgetHostContext Host { get; }

    public string Id => Config.Id;
    public PrecursorWidgetKind Kind => Config.Kind;

    public virtual double MinWidth => 260;
    public virtual double MinHeight => 176;

    /// <summary>
    /// When true, the widget renders its own full-bleed atmospheric surface directly over the DWM Acrylic layer
    /// instead of painting the theme's neutral SurfaceBrush underneath.
    /// </summary>
    protected virtual bool UsesTransparentHostSurface => false;

    /// <summary>
    /// When true, floating window chrome (action pill, resize handle, outer hairline) uses dark-surface white styling
    /// regardless of the OS Light/Dark theme (e.g., atmospheric sky cards).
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
    public partial double SurfaceOpacity { get; set; }

    [ObservableProperty]
    public partial bool EnableBlur { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LockTooltip))]
    public partial bool IsLocked { get; set; }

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
    public partial Brush ChromePillBackgroundBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ChromePillBorderBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ChromeIconBrush { get; set; } = Brushes.White;

    [ObservableProperty]
    public partial Brush ChromeButtonHoverBrush { get; set; } = Brushes.Transparent;

    [ObservableProperty]
    public partial Brush ChromeButtonPressedBrush { get; set; } = Brushes.Transparent;

    public bool IsChineseUi => Host.IsChineseUi;
    public string LockTooltip => IsLocked
        ? (IsChineseUi ? "已锁定位置（点击解锁）" : "Position locked (click to unlock)")
        : (IsChineseUi ? "锁定此小组件位置" : "Lock widget position");
    public string RefreshActionTooltip => IsChineseUi ? "立即刷新" : "Refresh";
    public string RemoveActionTooltip => IsChineseUi ? "移除小组件" : "Remove widget";

    public event Action? BackdropChanged;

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
        SurfaceOpacity = Math.Clamp(config.Opacity, 0.25, 1.0);
        EnableBlur = config.EnableBlur;
        IsLocked = config.IsLocked;

        ApplyTheme(host.IsLightTheme);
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

    public void ToggleBlur()
    {
        EnableBlur = !EnableBlur;
        Config.EnableBlur = EnableBlur;
        RebuildThemeBrushes();
        BackdropChanged?.Invoke();
        Host.NotifyConfigChanged();
    }

    public void ToggleLocalLock()
    {
        IsLocked = !IsLocked;
        Config.IsLocked = IsLocked;
        Host.NotifyConfigChanged();
    }

    public void ApplyTheme(bool isLight)
    {
        IsLightTheme = isLight;
        RebuildThemeBrushes();
    }

    protected virtual void RebuildThemeBrushes()
    {
        var effectiveOpacity = EnableBlur ? SurfaceOpacity : Math.Max(SurfaceOpacity, 0.94);
        var alpha = (byte)Math.Clamp(Math.Round(effectiveOpacity * 255.0), 48, 255);
        TopHighlightBrush = Brushes.Transparent;

        if (IsLightTheme)
        {
            SurfaceBrush = UsesTransparentHostSurface
                ? Brushes.Transparent
                : CreateFrozenBrush(Color.FromArgb(alpha, 245, 246, 249));
            BorderBrush = CreateFrozenBrush(Color.FromArgb(30, 0, 0, 0));
            DividerBrush = CreateFrozenBrush(Color.FromArgb(20, 0, 0, 0));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(240, 17, 20, 26));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(178, 28, 34, 44));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(128, 48, 56, 70));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(13, 15, 23, 42));
            CardBorderBrush = CreateFrozenBrush(Color.FromArgb(18, 15, 23, 42));
            PillSurfaceBrush = CreateFrozenBrush(Color.FromArgb(14, 15, 23, 42));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(24, 15, 23, 42));
            AccentBrush = CreateFrozenBrush(Color.FromRgb(0, 103, 192));
        }
        else
        {
            SurfaceBrush = UsesTransparentHostSurface
                ? Brushes.Transparent
                : CreateFrozenBrush(Color.FromArgb(alpha, 22, 24, 29));
            BorderBrush = CreateFrozenBrush(Color.FromArgb(30, 255, 255, 255));
            DividerBrush = CreateFrozenBrush(Color.FromArgb(18, 255, 255, 255));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(246, 255, 255, 255));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(196, 234, 239, 247));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(134, 198, 208, 222));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(14, 255, 255, 255));
            CardBorderBrush = CreateFrozenBrush(Color.FromArgb(18, 255, 255, 255));
            PillSurfaceBrush = CreateFrozenBrush(Color.FromArgb(20, 255, 255, 255));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(26, 255, 255, 255));
            AccentBrush = CreateFrozenBrush(Color.FromRgb(76, 194, 255));
        }

        if (IsLightTheme && !UsesDarkOverlayChrome)
        {
            ChromePillBackgroundBrush = CreateFrozenBrush(Color.FromArgb(232, 255, 255, 255));
            ChromePillBorderBrush = CreateFrozenBrush(Color.FromArgb(30, 0, 0, 0));
            ChromeIconBrush = CreateFrozenBrush(Color.FromArgb(216, 24, 28, 36));
            ChromeButtonHoverBrush = CreateFrozenBrush(Color.FromArgb(18, 0, 0, 0));
            ChromeButtonPressedBrush = CreateFrozenBrush(Color.FromArgb(32, 0, 0, 0));
        }
        else
        {
            ChromePillBackgroundBrush = CreateFrozenBrush(Color.FromArgb(206, 20, 23, 30));
            ChromePillBorderBrush = CreateFrozenBrush(Color.FromArgb(36, 255, 255, 255));
            ChromeIconBrush = CreateFrozenBrush(Color.FromArgb(232, 255, 255, 255));
            ChromeButtonHoverBrush = CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
            ChromeButtonPressedBrush = CreateFrozenBrush(Color.FromArgb(52, 255, 255, 255));
        }
    }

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
    }

    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
    }
}
