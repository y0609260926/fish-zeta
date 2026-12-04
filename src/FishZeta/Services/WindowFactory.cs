using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Interop;
using FishZeta.Models;
using FishZeta.ViewModels;
using FishZeta.Views;
using Microsoft.Extensions.Logging;

namespace FishZeta.Services;

public interface IWindowFactory
{
    FenceWindow CreateFenceWindow(FenceViewModel viewModel);
    DesktopCanvasWindow CreateDesktopCanvasWindow();
    FenceSettingsDialog CreateFenceSettingsDialog(FenceViewModel viewModel);
    RulesWindow CreateRulesWindow(AppConfig config, Action<IReadOnlyList<AutoRuleModel>> onOrganizeNow);
    BackupManagerWindow CreateBackupManagerWindow(Func<AppConfig> getCurrentConfig, Action<AppConfig> applyRestoredConfig);
    AboutWindow CreateAboutWindow(
        Func<bool>? getAutoCheckUpdates = null,
        Action<bool>? setAutoCheckUpdates = null,
        Func<string?>? getCustomFeedUrl = null,
        Action? requestShutdown = null);
    QuickSearchWindow CreateQuickSearchWindow(IEnumerable<QuickSearchEntry> entries);
}

public sealed class WindowFactory : IWindowFactory
{
    private readonly LayoutBackupService _backupService;
    private readonly IShellIconService _iconService;
    private readonly IMessenger _messenger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IUpdateService? _updateService;

    public WindowFactory(
        LayoutBackupService backupService,
        IShellIconService iconService,
        IMessenger messenger,
        ILoggerFactory loggerFactory,
        IUpdateService? updateService = null)
    {
        _backupService = backupService;
        _iconService = iconService;
        _messenger = messenger;
        _loggerFactory = loggerFactory;
        _updateService = updateService;
    }

    public FenceWindow CreateFenceWindow(FenceViewModel viewModel)
        => new(viewModel, null, null, _messenger, _loggerFactory.CreateLogger<FenceWindow>());

    public DesktopCanvasWindow CreateDesktopCanvasWindow()
        => new(null, null, _messenger, _loggerFactory.CreateLogger<DesktopCanvasWindow>());

    public FenceSettingsDialog CreateFenceSettingsDialog(FenceViewModel viewModel)
        => new(viewModel);

    public RulesWindow CreateRulesWindow(AppConfig config, Action<IReadOnlyList<AutoRuleModel>> onOrganizeNow)
        => new(config, onOrganizeNow);

    public BackupManagerWindow CreateBackupManagerWindow(Func<AppConfig> getCurrentConfig, Action<AppConfig> applyRestoredConfig)
        => new(_backupService, getCurrentConfig, applyRestoredConfig, _messenger);

    public AboutWindow CreateAboutWindow(
        Func<bool>? getAutoCheckUpdates = null,
        Action<bool>? setAutoCheckUpdates = null,
        Func<string?>? getCustomFeedUrl = null,
        Action? requestShutdown = null)
        => new(new AboutWindowViewModel(
            _iconService,
            _messenger,
            _updateService,
            getAutoCheckUpdates,
            setAutoCheckUpdates,
            getCustomFeedUrl,
            requestShutdown));

    public QuickSearchWindow CreateQuickSearchWindow(IEnumerable<QuickSearchEntry> entries)
        => new(new QuickSearchViewModel(entries, _messenger));
}
