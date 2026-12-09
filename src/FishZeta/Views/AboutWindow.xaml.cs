using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using FishZeta.Interop;
using FishZeta.Resources;
using FishZeta.ViewModels;

namespace FishZeta.Views;

public partial class AboutWindow : Window
{
    private Storyboard? _brandEmblemStoryboard;
    private Storyboard? _geminiLogoStoryboard;

    public AboutWindow(AboutWindowViewModel? viewModel = null)
    {
        InitializeComponent();
        DataContext = viewModel ?? new AboutWindowViewModel();
        Loaded += AboutWindow_Loaded;
    }

    private void AboutWindow_Loaded(object sender, RoutedEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation)
            return;

        if (BrandEmblemHost.TryFindResource("BrandEmblemStoryboard") is Storyboard sb)
        {
            _brandEmblemStoryboard = sb;
            sb.Begin(BrandEmblemHost, isControllable: true);
        }

        if (GeminiLogoHost.TryFindResource("GeminiLogoStoryboard") is Storyboard geminiSb)
        {
            _geminiLogoStoryboard = geminiSb;
            geminiSb.Begin(GeminiLogoHost, isControllable: true);
        }

        FluentMotion.RunEntranceDeferred(HeroSection, fromOpacity: 0.0, offsetX: 0.0, offsetY: 6.0, durationMs: 160);
        FluentMotion.RunEntranceDeferred(UpdateCard, fromOpacity: 0.0, offsetX: 0.0, offsetY: 8.0, durationMs: 200);
        FluentMotion.RunEntranceDeferred(CacheCard, fromOpacity: 0.0, offsetX: 0.0, offsetY: 10.0, durationMs: 240);
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
        => DesktopHostHelper.ApplyFluentDialogBackdrop(this);

    private void InstallUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not AboutWindowViewModel vm || !vm.IsReadyToInstall)
            return;

        var version = vm.PendingInstallVersionLabel ?? vm.AppVersion;
        var confirm = FluentMessageBox.Show(
            this,
            string.Format(Strings.Update_ConfirmInstallFormat, version),
            Strings.Update_ConfirmInstallTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
            vm.InstallUpdateNow();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
        => Close();

    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= AboutWindow_Loaded;
        _brandEmblemStoryboard?.Stop(BrandEmblemHost);
        _brandEmblemStoryboard = null;
        _geminiLogoStoryboard?.Stop(GeminiLogoHost);
        _geminiLogoStoryboard = null;
        if (DataContext is IDisposable disposable)
            disposable.Dispose();
        base.OnClosed(e);
    }
}
