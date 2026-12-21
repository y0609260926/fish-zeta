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
    [NotifyPropertyChangedFor(nameof(IsEffectiveLocked))]
    public partial bool IsLocked { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEffectiveLocked))]
    public partial bool IsGloballyLocked { get; set; }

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
    public partial Brush TrackBrush { get; set; } = Brushes.Transparent;

    public bool IsEffectiveLocked => IsLocked || IsGloballyLocked;
    public bool IsChineseUi => Host.IsChineseUi;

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
        IsGloballyLocked = host.IsGloballyLocked;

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
        var alpha = (byte)Math.Clamp(Math.Round(SurfaceOpacity * 255.0), 40, 255);
        if (IsLightTheme)
        {
            SurfaceBrush = CreateFrozenBrush(Color.FromArgb(alpha, 245, 245, 247));
            BorderBrush = CreateFrozenBrush(Color.FromArgb(42, 0, 0, 0));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(235, 0, 0, 0));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(175, 0, 0, 0));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(128, 0, 0, 0));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(20, 0, 0, 0));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(30, 0, 0, 0));
        }
        else
        {
            SurfaceBrush = CreateFrozenBrush(Color.FromArgb(alpha, 28, 28, 32));
            BorderBrush = CreateFrozenBrush(Color.FromArgb(46, 255, 255, 255));
            PrimaryTextBrush = CreateFrozenBrush(Color.FromArgb(245, 255, 255, 255));
            SecondaryTextBrush = CreateFrozenBrush(Color.FromArgb(204, 255, 255, 255));
            MutedTextBrush = CreateFrozenBrush(Color.FromArgb(148, 255, 255, 255));
            CardTileBrush = CreateFrozenBrush(Color.FromArgb(22, 255, 255, 255));
            TrackBrush = CreateFrozenBrush(Color.FromArgb(38, 255, 255, 255));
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
