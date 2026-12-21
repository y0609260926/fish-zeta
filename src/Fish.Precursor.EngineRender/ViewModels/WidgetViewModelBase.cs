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

    protected void RebuildThemeBrushes()
    {
        var alpha = (byte)Math.Clamp(Math.Round(SurfaceOpacity * 255.0), 48, 255);
        if (IsLightTheme)
        {
            SurfaceBrush = CreateFrozenBrush(Color.FromArgb(alpha, 246, 247, 250));
            BorderBrush = CreateFrozenBrush(Color.FromArgb(44, 0, 0, 0));
            TopHighlightBrush = CreateFrozenBrush(Color.FromArgb(165, 255, 255, 255));
            DividerBrush = CreateFrozenBrush(Color.FromArgb(24, 0, 0, 0));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(238, 16, 18, 22));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(182, 24, 28, 36));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(132, 36, 42, 54));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(176, 255, 255, 255));
            CardBorderBrush = CreateFrozenBrush(Color.FromArgb(26, 0, 0, 0));
            PillSurfaceBrush = CreateFrozenBrush(Color.FromArgb(18, 0, 0, 0));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(28, 15, 23, 42));
            AccentBrush = CreateFrozenBrush(Color.FromRgb(0, 103, 192));
        }
        else
        {
            SurfaceBrush = CreateFrozenBrush(Color.FromArgb(alpha, 24, 25, 30));
            BorderBrush = CreateFrozenBrush(Color.FromArgb(52, 255, 255, 255));
            TopHighlightBrush = CreateFrozenBrush(Color.FromArgb(34, 255, 255, 255));
            DividerBrush = CreateFrozenBrush(Color.FromArgb(24, 255, 255, 255));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(248, 255, 255, 255));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(208, 240, 244, 250));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(146, 210, 218, 230));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(22, 255, 255, 255));
            CardBorderBrush = CreateFrozenBrush(Color.FromArgb(28, 255, 255, 255));
            PillSurfaceBrush = CreateFrozenBrush(Color.FromArgb(26, 255, 255, 255));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(36, 255, 255, 255));
            AccentBrush = CreateFrozenBrush(Color.FromRgb(96, 205, 255));
        }
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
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
