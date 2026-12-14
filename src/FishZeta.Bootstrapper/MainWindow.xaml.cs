using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using FishZeta.Bootstrapper.Interop;
using FishZeta.Bootstrapper.Models;
using FishZeta.Bootstrapper.Services;

namespace FishZeta.Bootstrapper
{
    public partial class MainWindow : Window
    {
        private enum ViewPage
        {
            StartupLoading,
            InstallSetup,
            UninstallConfirm,
            Progress,
            Result
        }

        private enum RunMode
        {
            Real,
            Simulate,
            Sandbox
        }

        private readonly CommandLineOptions _cliOptions;
        private readonly EnvironmentCheckService _envService = new EnvironmentCheckService();
        private readonly SimulationService _simulationService = new SimulationService();
        private readonly HttpClient _httpClient;
        private readonly ReleaseDownloadService _downloadService;
        private readonly BootstrapperSelfUpdateService _selfUpdateService;
        private readonly DotNetRuntimeInstallerService _runtimeInstaller;
        private readonly InstallationService _installationService;

        private readonly ObservableCollection<EnvironmentCheckRowVm> _checkRows = new ObservableCollection<EnvironmentCheckRowVm>();
        private readonly ObservableCollection<StepRowVm> _stepRows = new ObservableCollection<StepRowVm>();

        private ViewPage _currentPage;
        private RunMode _runMode;
        private SimulationScenario _simulationScenario = SimulationScenario.MissingDotNet;
        private bool _suppressDevEvents;
        private EnvironmentCheckReport? _lastReport;
        private ReleaseManifest? _loadedManifest;
        private CancellationTokenSource? _activeOperationCts;
        private bool _isBusy;
        private string? _completedInstallDir;
        private bool _lastOperationWasUninstall;
        private bool _lastOperationSucceeded;
        private Storyboard? _brandEmblemStoryboard;
        private Storyboard? _startupEmblemStoryboard;
        private Storyboard? _startupPulseStoryboard;
        private CancellationTokenSource? _manifestFetchCts;
        private CancellationTokenSource? _selfUpdateCts;
        private static readonly object UiRngLock = new object();
        private static readonly Random UiRng = new Random();

        public MainWindow(CommandLineOptions cliOptions)
        {
            _cliOptions = cliOptions;
            _httpClient = ReleaseDownloadService.CreateDefaultHttpClient();
            _downloadService = new ReleaseDownloadService(_httpClient);
            _selfUpdateService = new BootstrapperSelfUpdateService(_downloadService);
            _runtimeInstaller = new DotNetRuntimeInstallerService(_httpClient, _downloadService);
            _installationService = new InstallationService(_downloadService, _runtimeInstaller);

            InitializeComponent();
            EnvironmentChecksList.ItemsSource = _checkRows;
            StepListControl.ItemsSource = _stepRows;

            ApplyLocalizedLabels();
            InitializeStepRows();
        }

        private void ApplyLocalizedLabels()
        {
            Title = _cliOptions.IsUninstall ? BootstrapStrings.UninstallWindowTitle : BootstrapStrings.WindowTitle;
            CaptionTitleText.Text = Title;
            SubtitleText.Text = _cliOptions.IsUninstall ? BootstrapStrings.SubtitleUninstall : BootstrapStrings.SubtitleInstall;

            EnvSectionHeader.Text = BootstrapStrings.SectionEnvironment;
            PathSectionHeader.Text = BootstrapStrings.SectionInstallPath;
            OptionsSectionHeader.Text = BootstrapStrings.SectionOptions;
            BrowseButton.Content = BootstrapStrings.BrowseButton;
            ManifestRetryButton.Content = BootstrapStrings.RetryButton;

            DesktopShortcutCheckBox.Content = BootstrapStrings.OptionDesktopShortcut;
            StartMenuShortcutCheckBox.Content = BootstrapStrings.OptionStartMenuShortcut;
            AutoStartCheckBox.Content = BootstrapStrings.OptionAutoStart;
            LaunchAfterInstallCheckBox.Content = BootstrapStrings.OptionLaunchAfterInstall;

            UninstallHintText.Text = BootstrapStrings.UninstallConfirmHint;
            KeepUserDataCheckBox.Content = BootstrapStrings.UninstallKeepDataOption;
            DangerActionButton.Content = BootstrapStrings.ButtonUninstall;

            OpenFolderButton.Content = BootstrapStrings.ButtonOpenFolder;
            BackButton.Content = BootstrapStrings.ButtonBack;
            RebootNoticeText.Text = BootstrapStrings.InstallCompleteRebootNote;

            DevBarTitleText.Text = BootstrapStrings.DevBarTitle;
            DevModeRealRadio.Content = BootstrapStrings.DevModeReal;
            DevModeSimulateRadio.Content = BootstrapStrings.DevModeSimulate;
            DevModeSandboxRadio.Content = BootstrapStrings.DevModeSandbox;
            DevFastSpeedCheckBox.Content = BootstrapStrings.DevSpeedFast;
            DevReplayStartupButton.Content = BootstrapStrings.DevReplayStartup;
            DevToggleUninstallButton.Content = _cliOptions.IsUninstall
                ? BootstrapStrings.DevToggleInstall
                : BootstrapStrings.DevToggleUninstall;

            StartupFetchingTitleText.Text = BootstrapStrings.StartupFetchingTitle;
            StartupFetchingSubtitleText.Text = BootstrapStrings.StartupFetchingSubtitle;
        }

        private void InitializeDevControls()
        {
            var showDevBar = _cliOptions.Simulate || _cliOptions.Sandbox;
#if DEBUG
            showDevBar = true;
#endif
            _runMode = _cliOptions.Simulate
                ? RunMode.Simulate
                : (_cliOptions.Sandbox ? RunMode.Sandbox : RunMode.Real);

            if (SimulationScenarios.TryParse(_cliOptions.SimulationScenarioKey, out var parsedScenario))
                _simulationScenario = parsedScenario;

            if (!showDevBar)
            {
                DevTestBar.Visibility = Visibility.Collapsed;
                return;
            }

            _suppressDevEvents = true;
            try
            {
                DevTestBar.Visibility = Visibility.Visible;
                var allScenarios = SimulationScenarios.GetAll();
                DevScenarioComboBox.ItemsSource = allScenarios;
                for (var i = 0; i < allScenarios.Count; i++)
                {
                    if (allScenarios[i].Scenario == _simulationScenario)
                    {
                        DevScenarioComboBox.SelectedIndex = i;
                        break;
                    }
                }

                DevModeRealRadio.IsChecked = _runMode == RunMode.Real;
                DevModeSimulateRadio.IsChecked = _runMode == RunMode.Simulate;
                DevModeSandboxRadio.IsChecked = _runMode == RunMode.Sandbox;
                UpdateDevBarVisualState();
            }
            finally
            {
                _suppressDevEvents = false;
            }
        }

        private void UpdateDevBarVisualState()
        {
            DevScenarioRow.Visibility = _runMode == RunMode.Simulate ? Visibility.Visible : Visibility.Collapsed;
            DevFastSpeedCheckBox.Visibility = _runMode == RunMode.Simulate ? Visibility.Visible : Visibility.Collapsed;

            if (_runMode == RunMode.Simulate)
            {
                DevModeNoteText.Text = BootstrapStrings.DevSimulateBannerNote;
                DevModeNoteText.Visibility = Visibility.Visible;
                CaptionTitleText.Text = Title + " [SIMULATE]";
            }
            else if (_runMode == RunMode.Sandbox)
            {
                DevModeNoteText.Text = BootstrapStrings.DevSandboxBannerNote;
                DevModeNoteText.Visibility = Visibility.Visible;
                CaptionTitleText.Text = Title + " [SANDBOX]";
            }
            else
            {
                DevModeNoteText.Visibility = Visibility.Collapsed;
                CaptionTitleText.Text = Title;
            }

            DevToggleUninstallButton.Content = _currentPage == ViewPage.UninstallConfirm
                ? BootstrapStrings.DevToggleInstall
                : BootstrapStrings.DevToggleUninstall;
        }

        private double GetSimulationSpeedMultiplier()
            => DevFastSpeedCheckBox.IsChecked == true ? 3.0 : 1.0;

        private void InitializeStepRows()
        {
            _stepRows.Clear();
            _stepRows.Add(new StepRowVm(BootstrapStepId.StopRunningInstances, BootstrapStrings.StepStopRunning));
            _stepRows.Add(new StepRowVm(BootstrapStepId.InstallDotNetRuntime, BootstrapStrings.StepInstallDotNet));
            _stepRows.Add(new StepRowVm(BootstrapStepId.DownloadPackage, BootstrapStrings.StepDownloadPackage));
            _stepRows.Add(new StepRowVm(BootstrapStepId.ExtractAndDeploy, BootstrapStrings.StepExtractDeploy));
            _stepRows.Add(new StepRowVm(BootstrapStepId.RegisterSystemIntegration, BootstrapStrings.StepSystemIntegration));
        }

        private void Window_SourceInitialized(object sender, EventArgs e)
        {
            ShellInterop.ApplyModernWindowChrome(this, isDark: !BootstrapThemeService.IsLightTheme);
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            StartBrandEmblemAnimation();
            InitializeDevControls();

            if (_cliOptions.IsUninstall)
            {
                var targetDir = !string.IsNullOrWhiteSpace(_cliOptions.InstallDirectory)
                    ? _cliOptions.InstallDirectory!
                    : (_runMode != RunMode.Real
                        ? SimulationService.GetDefaultSandboxDirectory()
                        : (EnvironmentCheckService.DetectExistingInstall()?.InstallDirectory ?? EnvironmentCheckService.GetDefaultInstallDirectory()));

                UninstallTargetPathText.Text = targetDir;
                KeepUserDataCheckBox.IsChecked = _cliOptions.KeepUserData;
                SwitchPage(ViewPage.UninstallConfirm);
                UpdateDevBarVisualState();
                return;
            }

            // Prefill install options from CLI or defaults
            var initialDir = !string.IsNullOrWhiteSpace(_cliOptions.InstallDirectory)
                ? _cliOptions.InstallDirectory!
                : (_runMode != RunMode.Real
                    ? SimulationService.GetDefaultSandboxDirectory()
                    : EnvironmentCheckService.GetDefaultInstallDirectory());

            InstallPathTextBox.Text = initialDir;
            DesktopShortcutCheckBox.IsChecked = _cliOptions.CreateDesktopShortcut;
            StartMenuShortcutCheckBox.IsChecked = _cliOptions.CreateStartMenuShortcut;
            AutoStartCheckBox.IsChecked = _cliOptions.EnableAutoStart;

            var handedOff = await RunStartupOnlineVersionCheckAsync();
            if (handedOff || !IsLoaded)
                return;

            if (_cliOptions.AutoInstall && _loadedManifest != null && _lastReport?.CanProceed == true)
            {
                await StartInstallAsync();
            }
        }

        private void StartBrandEmblemAnimation()
        {
            if (!SystemParameters.ClientAreaAnimation)
                return;

            if (BrandEmblemHost.TryFindResource("BrandEmblemStoryboard") is Storyboard sb)
            {
                _brandEmblemStoryboard = sb;
                sb.Begin(BrandEmblemHost, isControllable: true);
            }
        }

        private void SetBrandEmblemSpeed(double ratio)
        {
            try
            {
                if (_brandEmblemStoryboard != null)
                    _brandEmblemStoryboard.SetSpeedRatio(BrandEmblemHost, ratio);
            }
            catch
            {
                // Ignore if storyboard not active
            }
        }

        private void SetStartupAnimationsActive(bool active)
        {
            if (active)
            {
                if (!SystemParameters.ClientAreaAnimation)
                    return;

                if (StartupEmblemHost.TryFindResource("StartupEmblemStoryboard") is Storyboard embSb)
                {
                    _startupEmblemStoryboard = embSb;
                    embSb.Begin(StartupEmblemHost, isControllable: true);
                }

                if (TryFindResource("StartupPulseStoryboard") is Storyboard pulseSb)
                {
                    _startupPulseStoryboard = pulseSb;
                    pulseSb.Begin(this, isControllable: true);
                }
            }
            else
            {
                try { _startupEmblemStoryboard?.Stop(StartupEmblemHost); } catch { }
                try { _startupPulseStoryboard?.Stop(this); } catch { }
                _startupEmblemStoryboard = null;
                _startupPulseStoryboard = null;
            }
        }

        private void PlayPanelRevealAnimation(UIElement panel)
        {
            if (!SystemParameters.ClientAreaAnimation)
                return;

            if (TryFindResource("PanelRevealStoryboard") is Storyboard sb)
            {
                var clone = sb.Clone();
                Storyboard.SetTarget(clone, panel);
                clone.Begin();
            }
        }

        private static int NextRandomDelayMs(int minInclusive, int maxExclusive)
        {
            lock (UiRngLock)
                return UiRng.Next(minInclusive, maxExclusive);
        }

        private async Task<bool> RunStartupOnlineVersionCheckAsync()
        {
            StartupFetchingTitleText.Text = BootstrapStrings.StartupFetchingTitle;
            StartupFetchingSubtitleText.Text = BootstrapStrings.StartupFetchingSubtitle;
            StartupLoadingProgressBar.IsIndeterminate = true;
            StartupLoadingProgressBar.Value = 0;

            SwitchPage(ViewPage.StartupLoading);
            UpdateDevBarVisualState();
            SetBrandEmblemSpeed(2.4);

            var minDisplayMs = _runMode == RunMode.Simulate && DevFastSpeedCheckBox.IsChecked == true
                ? NextRandomDelayMs(280, 520)
                : NextRandomDelayMs(900, 1750);
            var minDelayTask = Task.Delay(minDisplayMs);

            RefreshEnvironmentChecks();
            var fetchTask = LoadReleaseManifestAsync(showInlineProgress: false);

            try
            {
                await fetchTask;
            }
            catch
            {
                // Manifest errors are already reflected in ReleaseBadgeText & Retry button
            }

            if (IsLoaded && _currentPage == ViewPage.StartupLoading && _loadedManifest != null)
            {
                if (await TryRunBootstrapperSelfUpdateAsync(_loadedManifest))
                    return true;
            }

            try
            {
                await minDelayTask;
            }
            catch
            {
                // Ignore delay cancellation
            }

            SetBrandEmblemSpeed(1.0);
            if (!IsLoaded)
                return false;

            if (_currentPage == ViewPage.StartupLoading)
            {
                SwitchPage(ViewPage.InstallSetup);
                UpdateDevBarVisualState();
                RefreshEnvironmentChecks();
            }

            return false;
        }

        private bool ShouldCheckRealSelfUpdate(ReleaseManifest manifest)
            => _runMode == RunMode.Real
               && !_cliOptions.SkipSelfUpdate
               && !_cliOptions.IsUninstall
               && !_cliOptions.Sandbox
               && _selfUpdateService.IsUpdateAvailable(manifest.Bootstrapper);

        private async Task<bool> TryRunBootstrapperSelfUpdateAsync(ReleaseManifest manifest)
        {
            if (!IsLoaded)
                return false;

            if (_runMode == RunMode.Simulate &&
                _simulationScenario == SimulationScenario.BootstrapperSelfUpdate &&
                manifest.Bootstrapper != null)
            {
                _selfUpdateCts?.Cancel();
                _selfUpdateCts?.Dispose();
                var simCts = new CancellationTokenSource();
                _selfUpdateCts = simCts;

                try
                {
                    if (_currentPage != ViewPage.StartupLoading)
                        SwitchPage(ViewPage.StartupLoading);
                    SetBrandEmblemSpeed(2.4);

                    await _simulationService.SimulateSelfUpdateAsync(
                        manifest.Bootstrapper,
                        GetSimulationSpeedMultiplier(),
                        (title, subtitle, pct, indet) => Dispatcher.Invoke(() =>
                        {
                            StartupFetchingTitleText.Text = title;
                            StartupFetchingSubtitleText.Text = subtitle;
                            StartupLoadingProgressBar.IsIndeterminate = indet;
                            if (pct.HasValue)
                                StartupLoadingProgressBar.Value = pct.Value;
                        }),
                        simCts.Token);
                }
                catch (OperationCanceledException)
                {
                    return !IsLoaded;
                }
                finally
                {
                    if (_selfUpdateCts == simCts)
                    {
                        _selfUpdateCts = null;
                        simCts.Dispose();
                    }
                }

                return false;
            }

            if (!ShouldCheckRealSelfUpdate(manifest) || manifest.Bootstrapper == null)
                return false;

            var bootstrapper = manifest.Bootstrapper;
            _selfUpdateCts?.Cancel();
            _selfUpdateCts?.Dispose();
            var cts = new CancellationTokenSource();
            _selfUpdateCts = cts;

            string? downloadedExe = null;
            try
            {
                if (_currentPage != ViewPage.StartupLoading)
                    SwitchPage(ViewPage.StartupLoading);
                SetBrandEmblemSpeed(2.4);

                StartupFetchingTitleText.Text = string.Format(
                    BootstrapStrings.StartupSelfUpdatingTitleFmt,
                    bootstrapper.DisplayVersion);
                StartupFetchingSubtitleText.Text = BootstrapStrings.StartupSelfUpdatingSubtitle;
                StartupLoadingProgressBar.IsIndeterminate = bootstrapper.SizeBytes <= 0;
                StartupLoadingProgressBar.Value = 0;

                var dlProgress = new Progress<TransferProgress>(p =>
                {
                    if (!IsLoaded)
                        return;

                    StartupLoadingProgressBar.IsIndeterminate = p.TotalBytes <= 0;
                    StartupLoadingProgressBar.Value = p.Percentage;

                    var speed = BootstrapStrings.FormatSpeed(p.BytesPerSecond);
                    StartupFetchingSubtitleText.Text = p.TotalBytes > 0
                        ? $"{BootstrapStrings.FormatBytes(p.BytesReceived)} / {BootstrapStrings.FormatBytes(p.TotalBytes)}" +
                          (string.IsNullOrEmpty(speed) ? string.Empty : $" · {speed}")
                        : BootstrapStrings.FormatBytes(p.BytesReceived);
                });

                downloadedExe = await _selfUpdateService.DownloadAndVerifyAsync(
                    bootstrapper,
                    dlProgress,
                    cts.Token);

                if (cts.IsCancellationRequested || !IsLoaded)
                {
                    BootstrapperSelfUpdateService.TryCleanupTempDirForExe(downloadedExe);
                    return true;
                }

                StartupLoadingProgressBar.IsIndeterminate = true;
                StartupFetchingSubtitleText.Text = BootstrapStrings.StartupSelfUpdateRestarting;

                if (BootstrapperSelfUpdateService.TryLaunchHandoff(downloadedExe, _cliOptions, out _))
                {
                    Close();
                    return true;
                }

                BootstrapperSelfUpdateService.TryCleanupTempDirForExe(downloadedExe);
                return false;
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                BootstrapperSelfUpdateService.TryCleanupTempDirForExe(downloadedExe);
                return !IsLoaded;
            }
            catch
            {
                BootstrapperSelfUpdateService.TryCleanupTempDirForExe(downloadedExe);
                // Degrade gracefully on any self-update error and continue with current bootstrapper.
                return false;
            }
            finally
            {
                if (_selfUpdateCts == cts)
                {
                    _selfUpdateCts = null;
                    cts.Dispose();
                }
            }
        }

        private void SwitchPage(ViewPage page)
        {
            _currentPage = page;

            StartupLoadingPanel.Visibility = page == ViewPage.StartupLoading ? Visibility.Visible : Visibility.Collapsed;
            InstallSetupPanel.Visibility = page == ViewPage.InstallSetup ? Visibility.Visible : Visibility.Collapsed;
            UninstallConfirmPanel.Visibility = page == ViewPage.UninstallConfirm ? Visibility.Visible : Visibility.Collapsed;
            ProgressPanel.Visibility = page == ViewPage.Progress ? Visibility.Visible : Visibility.Collapsed;
            ResultPanel.Visibility = page == ViewPage.Result ? Visibility.Visible : Visibility.Collapsed;

            SetStartupAnimationsActive(page == ViewPage.StartupLoading);

            ReleaseBadgeBorder.Visibility = page == ViewPage.InstallSetup ? Visibility.Visible : Visibility.Collapsed;
            StepChecklistCard.Visibility = _lastOperationWasUninstall ? Visibility.Collapsed : Visibility.Visible;

            OpenFolderButton.Visibility = Visibility.Collapsed;
            BackButton.Visibility = Visibility.Collapsed;
            DangerActionButton.Visibility = Visibility.Collapsed;
            PrimaryActionButton.Visibility = Visibility.Visible;
            SecondaryActionButton.Visibility = Visibility.Visible;

            switch (page)
            {
                case ViewPage.StartupLoading:
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    SecondaryActionButton.Content = BootstrapStrings.ButtonCancel;
                    SecondaryActionButton.IsEnabled = true;
                    PlayPanelRevealAnimation(StartupLoadingPanel);
                    break;

                case ViewPage.InstallSetup:
                    SecondaryActionButton.Content = BootstrapStrings.ButtonCancel;
                    SecondaryActionButton.IsEnabled = true;
                    PrimaryActionButton.Content = _lastReport?.ExistingInstall != null
                        ? BootstrapStrings.ButtonUpgrade
                        : BootstrapStrings.ButtonInstall;
                    UpdateInstallButtonState();
                    PlayPanelRevealAnimation(InstallSetupPanel);
                    break;

                case ViewPage.UninstallConfirm:
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    DangerActionButton.Visibility = Visibility.Visible;
                    DangerActionButton.IsEnabled = true;
                    SecondaryActionButton.Content = BootstrapStrings.ButtonCancel;
                    SecondaryActionButton.IsEnabled = true;
                    PlayPanelRevealAnimation(UninstallConfirmPanel);
                    break;

                case ViewPage.Progress:
                    PrimaryActionButton.Visibility = Visibility.Collapsed;
                    SecondaryActionButton.Content = BootstrapStrings.ButtonCancel;
                    SecondaryActionButton.IsEnabled = !_lastOperationWasUninstall;
                    PlayPanelRevealAnimation(ProgressPanel);
                    break;

                case ViewPage.Result:
                    SecondaryActionButton.Visibility = Visibility.Collapsed;
                    if (_lastOperationSucceeded)
                    {
                        PrimaryActionButton.Content = BootstrapStrings.ButtonFinish;
                        PrimaryActionButton.IsEnabled = true;
                        OpenFolderButton.Visibility = !_lastOperationWasUninstall
                            && !string.IsNullOrWhiteSpace(_completedInstallDir)
                            && Directory.Exists(_completedInstallDir)
                            ? Visibility.Visible
                            : Visibility.Collapsed;
                    }
                    else
                    {
                        BackButton.Visibility = Visibility.Visible;
                        PrimaryActionButton.Content = BootstrapStrings.RetryButton;
                        PrimaryActionButton.IsEnabled = true;
                    }
                    PlayPanelRevealAnimation(ResultPanel);
                    break;
            }
        }

        private void RefreshEnvironmentChecks()
        {
            var path = InstallPathTextBox.Text?.Trim();
            _lastReport = _runMode == RunMode.Simulate
                ? _simulationService.BuildSimulatedReport(_simulationScenario)
                : _envService.RunChecks(string.IsNullOrWhiteSpace(path) ? null : path);

            _checkRows.Clear();
            foreach (var item in _lastReport.Items)
            {
                _checkRows.Add(EnvironmentCheckRowVm.From(item, Resources));
            }

            if (_currentPage == ViewPage.InstallSetup)
            {
                PrimaryActionButton.Content = _lastReport.ExistingInstall != null
                    ? BootstrapStrings.ButtonUpgrade
                    : BootstrapStrings.ButtonInstall;
                UpdateInstallButtonState();
            }
        }

        private void UpdateInstallButtonState()
        {
            if (_currentPage != ViewPage.InstallSetup)
                return;

            var hasPath = !string.IsNullOrWhiteSpace(InstallPathTextBox.Text);
            var envOk = _lastReport?.CanProceed == true;
            var manifestOk = _loadedManifest != null;
            PrimaryActionButton.IsEnabled = !_isBusy && hasPath && envOk && manifestOk;
        }

        private async Task LoadReleaseManifestAsync(bool showInlineProgress = true)
        {
            _manifestFetchCts?.Cancel();
            _manifestFetchCts?.Dispose();
            var cts = new CancellationTokenSource();
            _manifestFetchCts = cts;

            _loadedManifest = null;
            ManifestRetryButton.Visibility = Visibility.Collapsed;
            ManifestInlineProgressBar.Visibility = showInlineProgress ? Visibility.Visible : Visibility.Collapsed;
            VersionAccentBar.Background = (Brush)FindResource("AccentBrush");
            ReleaseBadgeText.Text = BootstrapStrings.ManifestLoading;
            ReleaseBadgeText.Foreground = (Brush)FindResource("TextSecondaryBrush");
            if (showInlineProgress)
                SetBrandEmblemSpeed(2.2);
            UpdateInstallButtonState();

            try
            {
                var inlineMinDelayTask = showInlineProgress
                    ? Task.Delay(
                        _runMode == RunMode.Simulate && DevFastSpeedCheckBox.IsChecked == true
                            ? NextRandomDelayMs(180, 340)
                            : NextRandomDelayMs(480, 1050),
                        cts.Token)
                    : Task.CompletedTask;

                var manifestTask = _runMode == RunMode.Simulate
                    ? _simulationService.FetchSimulatedManifestAsync(_simulationScenario, GetSimulationSpeedMultiplier(), cts.Token)
                    : _downloadService.FetchManifestAsync(_cliOptions.ManifestUrl, cts.Token);

                await inlineMinDelayTask;
                var manifest = await manifestTask;

                if (cts.IsCancellationRequested)
                    return;

                _loadedManifest = manifest;
                VersionAccentBar.Background = (Brush)FindResource("AccentBrush");
                ReleaseBadgeText.Text = string.Format(
                    BootstrapStrings.ManifestReadyFmt,
                    manifest.DisplayVersion,
                    BootstrapStrings.FormatBytes(manifest.SizeBytes));
                ReleaseBadgeText.Foreground = (Brush)FindResource("TextPrimaryBrush");
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                VersionAccentBar.Background = (Brush)FindResource("StatusDangerFgBrush");
                ReleaseBadgeText.Text = string.Format(BootstrapStrings.ManifestFailedFmt, ex.Message);
                ReleaseBadgeText.Foreground = (Brush)FindResource("StatusDangerFgBrush");
                ManifestRetryButton.Visibility = Visibility.Visible;
            }
            finally
            {
                if (_manifestFetchCts == cts)
                {
                    ManifestInlineProgressBar.Visibility = Visibility.Collapsed;
                    if (showInlineProgress)
                        SetBrandEmblemSpeed(1.0);
                    UpdateInstallButtonState();
                }
            }
        }

        private async Task StartInstallAsync()
        {
            if (_isBusy || _loadedManifest == null)
                return;

            _isBusy = true;
            DevTestBar.IsEnabled = false;
            SetBrandEmblemSpeed(2.4);
            _lastOperationWasUninstall = false;
            _lastOperationSucceeded = false;
            _completedInstallDir = null;
            InitializeStepRows();
            SwitchPage(ViewPage.Progress);

            MainProgressBar.IsIndeterminate = true;
            MainProgressBar.Value = 0;
            ProgressPercentText.Text = string.Empty;
            ProgressStatusText.Text = BootstrapStrings.StatusStoppingInstances;
            ProgressDetailText.Text = string.Empty;

            _activeOperationCts?.Dispose();
            _activeOperationCts = new CancellationTokenSource();

            var installOpts = new InstallOptions
            {
                InstallDirectory = InstallPathTextBox.Text.Trim(),
                ManifestUrl = _cliOptions.ManifestUrl ?? ReleaseDownloadService.DefaultManifestUrl,
                CreateDesktopShortcut = DesktopShortcutCheckBox.IsChecked == true,
                CreateStartMenuShortcut = StartMenuShortcutCheckBox.IsChecked == true,
                EnableAutoStart = AutoStartCheckBox.IsChecked == true,
                LaunchAfterInstall = _cliOptions.LaunchAfterInstall,
                SandboxMode = _runMode == RunMode.Sandbox
            };

            var progress = new Progress<InstallProgressUpdate>(u =>
            {
                MainProgressBar.IsIndeterminate = u.IsIndeterminate;
                MainProgressBar.Value = u.OverallPercent;
                ProgressPercentText.Text = u.IsIndeterminate ? string.Empty : $"{u.OverallPercent:0}%";
                ProgressStatusText.Text = u.StatusText;
                ProgressDetailText.Text = u.DetailText;

                foreach (var row in _stepRows)
                {
                    if (row.StepId == u.Step)
                        row.UpdateState(u.StepState, Resources);
                }
            });

            OperationOutcome outcome;
            try
            {
                outcome = _runMode == RunMode.Simulate
                    ? await _simulationService.SimulateInstallAsync(
                        _simulationScenario,
                        installOpts,
                        _loadedManifest,
                        GetSimulationSpeedMultiplier(),
                        progress,
                        _activeOperationCts.Token)
                    : await _installationService.InstallAsync(
                        installOpts,
                        _loadedManifest,
                        progress,
                        _activeOperationCts.Token);
            }
            finally
            {
                _isBusy = false;
                DevTestBar.IsEnabled = true;
                SetBrandEmblemSpeed(1.0);
            }

            if (outcome.RequiresElevationRestart)
            {
                var elevatedCli = new CommandLineOptions
                {
                    AutoInstall = true,
                    InstallDirectory = installOpts.InstallDirectory,
                    ManifestUrl = _cliOptions.ManifestUrl,
                    CreateDesktopShortcut = installOpts.CreateDesktopShortcut,
                    CreateStartMenuShortcut = installOpts.CreateStartMenuShortcut,
                    EnableAutoStart = installOpts.EnableAutoStart,
                    LaunchAfterInstall = installOpts.LaunchAfterInstall,
                    Sandbox = installOpts.SandboxMode,
                    IsSelfUpdateWorker = _cliOptions.IsSelfUpdateWorker,
                    SkipSelfUpdate = true
                };

                if (InstallationService.TryRelaunchElevated(elevatedCli))
                {
                    (Application.Current as App)?.SuppressTempCleanupOnExit();
                    Close();
                    return;
                }

                outcome = new OperationOutcome(false, canceled: true, errorMessage: BootstrapStrings.ErrorElevationCanceled);
            }

            ShowResult(outcome, isUninstall: false);
        }

        private async Task StartUninstallAsync()
        {
            if (_isBusy)
                return;

            _isBusy = true;
            DevTestBar.IsEnabled = false;
            _lastOperationWasUninstall = true;
            _lastOperationSucceeded = false;
            SwitchPage(ViewPage.Progress);

            MainProgressBar.IsIndeterminate = true;
            ProgressPercentText.Text = string.Empty;
            ProgressStatusText.Text = BootstrapStrings.UninstallProgressStatus;
            ProgressDetailText.Text = UninstallTargetPathText.Text;

            var opts = new UninstallOptions
            {
                InstallDirectory = UninstallTargetPathText.Text.Trim(),
                KeepUserData = KeepUserDataCheckBox.IsChecked == true,
                SandboxMode = _runMode == RunMode.Sandbox
            };

            OperationOutcome outcome;
            try
            {
                outcome = _runMode == RunMode.Simulate
                    ? await _simulationService.SimulateUninstallAsync(
                        opts,
                        GetSimulationSpeedMultiplier(),
                        status => Dispatcher.Invoke(() => ProgressStatusText.Text = status))
                    : await _installationService.UninstallAsync(
                        opts,
                        status => Dispatcher.Invoke(() => ProgressStatusText.Text = status));
            }
            finally
            {
                _isBusy = false;
                DevTestBar.IsEnabled = true;
                SetBrandEmblemSpeed(1.0);
            }

            if (outcome.RequiresElevationRestart)
            {
                var elevatedCli = new CommandLineOptions
                {
                    IsUninstall = true,
                    IsUninstallWorker = _cliOptions.IsUninstallWorker,
                    InstallDirectory = opts.InstallDirectory,
                    KeepUserData = opts.KeepUserData,
                    Sandbox = opts.SandboxMode
                };

                if (InstallationService.TryRelaunchElevated(elevatedCli))
                {
                    (Application.Current as App)?.SuppressTempCleanupOnExit();
                    Close();
                    return;
                }

                outcome = new OperationOutcome(false, canceled: true, errorMessage: BootstrapStrings.ErrorElevationCanceled);
            }

            ShowResult(outcome, isUninstall: true);
        }

        private void ShowResult(OperationOutcome outcome, bool isUninstall)
        {
            _lastOperationWasUninstall = isUninstall;
            _lastOperationSucceeded = outcome.Succeeded;
            _completedInstallDir = outcome.InstalledDirectory;

            if (outcome.Succeeded)
            {
                ResultIconBadge.Background = (Brush)FindResource("StatusSuccessBgBrush");
                ResultIconGlyph.Foreground = (Brush)FindResource("StatusSuccessFgBrush");
                ResultIconGlyph.Text = "\uE73E";

                if (isUninstall)
                {
                    ResultTitleText.Text = BootstrapStrings.UninstallCompleteTitle;
                    ResultSummaryText.Text = KeepUserDataCheckBox.IsChecked == true
                        ? BootstrapStrings.UninstallCompleteKeptData
                        : BootstrapStrings.UninstallCompleteRemovedData;
                    LaunchAfterInstallCheckBox.Visibility = Visibility.Collapsed;
                    RebootNoticeBanner.Visibility = Visibility.Collapsed;
                }
                else
                {
                    ResultTitleText.Text = BootstrapStrings.InstallCompleteTitle;
                    ResultSummaryText.Text = string.Format(
                        BootstrapStrings.InstallCompleteSummaryFmt,
                        outcome.InstalledVersion ?? _loadedManifest?.DisplayVersion ?? string.Empty,
                        outcome.InstalledDirectory ?? InstallPathTextBox.Text.Trim());
                    LaunchAfterInstallCheckBox.IsChecked = _cliOptions.LaunchAfterInstall;
                    LaunchAfterInstallCheckBox.Visibility = Visibility.Visible;
                    RebootNoticeBanner.Visibility = outcome.RebootRecommended ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            else if (outcome.Canceled)
            {
                ResultIconBadge.Background = (Brush)FindResource("StatusWarningBgBrush");
                ResultIconGlyph.Foreground = (Brush)FindResource("StatusWarningFgBrush");
                ResultIconGlyph.Text = "\uE7BA";
                ResultTitleText.Text = BootstrapStrings.InstallCanceledTitle;
                ResultSummaryText.Text = outcome.ErrorMessage ?? BootstrapStrings.InstallCanceledTitle;
                LaunchAfterInstallCheckBox.Visibility = Visibility.Collapsed;
                RebootNoticeBanner.Visibility = Visibility.Collapsed;
            }
            else
            {
                ResultIconBadge.Background = (Brush)FindResource("StatusDangerBgBrush");
                ResultIconGlyph.Foreground = (Brush)FindResource("StatusDangerFgBrush");
                ResultIconGlyph.Text = "\uE711";
                ResultTitleText.Text = isUninstall ? BootstrapStrings.UninstallFailedTitle : BootstrapStrings.InstallFailedTitle;
                ResultSummaryText.Text = outcome.ErrorMessage ?? "Unknown error.";
                LaunchAfterInstallCheckBox.Visibility = Visibility.Collapsed;
                RebootNoticeBanner.Visibility = Visibility.Collapsed;
            }

            SwitchPage(ViewPage.Result);
        }

        private void InstallPathTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
        {
            if (_currentPage == ViewPage.InstallSetup && IsLoaded)
                RefreshEnvironmentChecks();
        }

        private void BrowseButton_Click(object sender, RoutedEventArgs e)
        {
            var chosen = ShellInterop.PickFolder(this, InstallPathTextBox.Text.Trim(), BootstrapStrings.FolderPickerTitle);
            if (!string.IsNullOrWhiteSpace(chosen))
            {
                // Append "FishZeta" if user selected a generic parent directory without FishZeta at the end
                var trimmed = chosen!.TrimEnd('\\');
                if (!Path.GetFileName(trimmed).Equals("FishZeta", StringComparison.OrdinalIgnoreCase) &&
                    !File.Exists(Path.Combine(trimmed, "FishZeta.exe")))
                {
                    trimmed = Path.Combine(trimmed, "FishZeta");
                }
                InstallPathTextBox.Text = trimmed;
            }
        }

        private async void RetryManifestButton_Click(object sender, RoutedEventArgs e)
        {
            await LoadReleaseManifestAsync();

            if (IsLoaded && _loadedManifest != null && ShouldCheckRealSelfUpdate(_loadedManifest))
            {
                if (await TryRunBootstrapperSelfUpdateAsync(_loadedManifest))
                    return;

                SetBrandEmblemSpeed(1.0);
                if (IsLoaded && _currentPage == ViewPage.StartupLoading)
                {
                    SwitchPage(ViewPage.InstallSetup);
                    UpdateDevBarVisualState();
                    RefreshEnvironmentChecks();
                }
            }
        }

        private async void PrimaryActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage == ViewPage.InstallSetup)
            {
                await StartInstallAsync();
                return;
            }

            if (_currentPage == ViewPage.Result)
            {
                if (_lastOperationSucceeded)
                {
                    if (!_lastOperationWasUninstall &&
                        _runMode != RunMode.Simulate &&
                        LaunchAfterInstallCheckBox.IsChecked == true &&
                        !string.IsNullOrWhiteSpace(_completedInstallDir))
                    {
                        InstallationService.LaunchInstalledApp(_completedInstallDir!);
                    }
                    Close();
                }
                else
                {
                    if (_lastOperationWasUninstall)
                        await StartUninstallAsync();
                    else
                        await StartInstallAsync();
                }
            }
        }

        private async void DangerActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage == ViewPage.UninstallConfirm)
                await StartUninstallAsync();
        }

        private void SecondaryActionButton_Click(object sender, RoutedEventArgs e)
        {
            if (_currentPage == ViewPage.Progress && _isBusy)
            {
                SecondaryActionButton.IsEnabled = false;
                _activeOperationCts?.Cancel();
                return;
            }

            Close();
        }

        private void BackButton_Click(object sender, RoutedEventArgs e)
        {
            if (_lastOperationWasUninstall)
            {
                SwitchPage(ViewPage.UninstallConfirm);
            }
            else
            {
                SwitchPage(ViewPage.InstallSetup);
                RefreshEnvironmentChecks();
            }
            UpdateDevBarVisualState();
        }

        private async void DevModeRadio_Checked(object sender, RoutedEventArgs e)
        {
            if (_suppressDevEvents || !IsLoaded || _isBusy)
                return;

            var previousMode = _runMode;
            if (DevModeSimulateRadio.IsChecked == true)
                _runMode = RunMode.Simulate;
            else if (DevModeSandboxRadio.IsChecked == true)
                _runMode = RunMode.Sandbox;
            else
                _runMode = RunMode.Real;

            if (_runMode == previousMode)
                return;

            // Safely adjust default path when switching between Real and Sandbox/Simulate
            var realDefault = EnvironmentCheckService.GetDefaultInstallDirectory();
            var sandboxDefault = SimulationService.GetDefaultSandboxDirectory();
            var currentInstallPath = InstallPathTextBox.Text.Trim();
            if (_runMode != RunMode.Real &&
                (string.IsNullOrWhiteSpace(currentInstallPath) ||
                 string.Equals(currentInstallPath, realDefault, StringComparison.OrdinalIgnoreCase)))
            {
                InstallPathTextBox.Text = sandboxDefault;
                UninstallTargetPathText.Text = sandboxDefault;
            }
            else if (_runMode == RunMode.Real &&
                     string.Equals(currentInstallPath, sandboxDefault, StringComparison.OrdinalIgnoreCase))
            {
                InstallPathTextBox.Text = realDefault;
                UninstallTargetPathText.Text = EnvironmentCheckService.DetectExistingInstall()?.InstallDirectory ?? realDefault;
            }

            UpdateDevBarVisualState();

            if (_currentPage == ViewPage.Result)
                SwitchPage(_lastOperationWasUninstall ? ViewPage.UninstallConfirm : ViewPage.InstallSetup);

            if (_currentPage == ViewPage.InstallSetup)
            {
                RefreshEnvironmentChecks();
                await LoadReleaseManifestAsync();
            }
        }

        private async void DevScenarioComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
        {
            if (_suppressDevEvents || !IsLoaded || _isBusy)
                return;

            if (DevScenarioComboBox.SelectedItem is SimulationScenarioOption opt)
            {
                _simulationScenario = opt.Scenario;
                if (_runMode == RunMode.Simulate)
                {
                    if (_currentPage == ViewPage.Result)
                        SwitchPage(ViewPage.InstallSetup);
                    RefreshEnvironmentChecks();
                    await LoadReleaseManifestAsync();
                }
            }
        }

        private async void DevReplayStartupButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
                return;

            _lastOperationWasUninstall = false;
            Title = BootstrapStrings.WindowTitle;
            SubtitleText.Text = BootstrapStrings.SubtitleInstall;
            await RunStartupOnlineVersionCheckAsync();
        }

        private async void DevToggleUninstallButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
                return;

            if (_currentPage == ViewPage.UninstallConfirm)
            {
                _lastOperationWasUninstall = false;
                Title = BootstrapStrings.WindowTitle;
                SubtitleText.Text = BootstrapStrings.SubtitleInstall;
                SwitchPage(ViewPage.InstallSetup);
                UpdateDevBarVisualState();
                RefreshEnvironmentChecks();
                if (_loadedManifest == null)
                    await LoadReleaseManifestAsync();
            }
            else
            {
                _lastOperationWasUninstall = true;
                Title = BootstrapStrings.UninstallWindowTitle;
                SubtitleText.Text = BootstrapStrings.SubtitleUninstall;
                if (string.IsNullOrWhiteSpace(UninstallTargetPathText.Text))
                {
                    UninstallTargetPathText.Text = _runMode != RunMode.Real
                        ? SimulationService.GetDefaultSandboxDirectory()
                        : (EnvironmentCheckService.DetectExistingInstall()?.InstallDirectory ?? EnvironmentCheckService.GetDefaultInstallDirectory());
                }
                SwitchPage(ViewPage.UninstallConfirm);
                UpdateDevBarVisualState();
            }
        }

        private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_completedInstallDir) && Directory.Exists(_completedInstallDir))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = _completedInstallDir,
                        UseShellExecute = true
                    });
                }
                catch { }
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            if (_isBusy)
            {
                _activeOperationCts?.Cancel();
                return;
            }
            Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_isBusy)
            {
                e.Cancel = true;
                _activeOperationCts?.Cancel();
                return;
            }

            _manifestFetchCts?.Cancel();
            _manifestFetchCts?.Dispose();
            _manifestFetchCts = null;
            _selfUpdateCts?.Cancel();
            _selfUpdateCts?.Dispose();
            _selfUpdateCts = null;
            SetStartupAnimationsActive(false);
            try { _brandEmblemStoryboard?.Stop(BrandEmblemHost); } catch { }
            _brandEmblemStoryboard = null;
            _activeOperationCts?.Dispose();
            _downloadService.Dispose();
            _httpClient.Dispose();
            base.OnClosing(e);
        }

        private sealed class EnvironmentCheckRowVm
        {
            public string Title { get; set; } = string.Empty;
            public string Summary { get; set; } = string.Empty;
            public string Glyph { get; set; } = "\uE73E";
            public Brush BadgeBackground { get; set; } = Brushes.Transparent;
            public Brush BadgeForeground { get; set; } = Brushes.White;

            public static EnvironmentCheckRowVm From(EnvironmentCheckItem item, ResourceDictionary resources)
            {
                string glyph;
                string bgKey;
                string fgKey;

                switch (item.Severity)
                {
                    case CheckSeverity.Passed:
                        glyph = "\uE73E";
                        bgKey = "StatusSuccessBgBrush";
                        fgKey = "StatusSuccessFgBrush";
                        break;
                    case CheckSeverity.ActionRequired:
                        glyph = "\uE896"; // Download icon
                        bgKey = "AccentSubtleFillBrush";
                        fgKey = "AccentBrush";
                        break;
                    case CheckSeverity.Warning:
                        glyph = "\uE7BA";
                        bgKey = "StatusWarningBgBrush";
                        fgKey = "StatusWarningFgBrush";
                        break;
                    default:
                        glyph = "\uE711";
                        bgKey = "StatusDangerBgBrush";
                        fgKey = "StatusDangerFgBrush";
                        break;
                }

                return new EnvironmentCheckRowVm
                {
                    Title = item.Title,
                    Summary = item.Summary,
                    Glyph = glyph,
                    BadgeBackground = (Brush)Application.Current.FindResource(bgKey),
                    BadgeForeground = (Brush)Application.Current.FindResource(fgKey)
                };
            }
        }

        private sealed class StepRowVm : INotifyPropertyChanged
        {
            private string _glyph = "\uE91F";
            private Brush _glyphBrush;
            private Brush _textBrush;
            private FontWeight _fontWeight = FontWeights.Normal;

            public BootstrapStepId StepId { get; }
            public string Label { get; }

            public string Glyph
            {
                get => _glyph;
                private set { _glyph = value; OnPropertyChanged(nameof(Glyph)); }
            }

            public Brush GlyphBrush
            {
                get => _glyphBrush;
                private set { _glyphBrush = value; OnPropertyChanged(nameof(GlyphBrush)); }
            }

            public Brush TextBrush
            {
                get => _textBrush;
                private set { _textBrush = value; OnPropertyChanged(nameof(TextBrush)); }
            }

            public FontWeight FontWeight
            {
                get => _fontWeight;
                private set { _fontWeight = value; OnPropertyChanged(nameof(FontWeight)); }
            }

            public event PropertyChangedEventHandler? PropertyChanged;

            public StepRowVm(BootstrapStepId stepId, string label)
            {
                StepId = stepId;
                Label = label;
                _glyphBrush = (Brush)Application.Current.FindResource("TextMutedBrush");
                _textBrush = (Brush)Application.Current.FindResource("TextMutedBrush");
            }

            public void UpdateState(StepVisualState state, ResourceDictionary resources)
            {
                switch (state)
                {
                    case StepVisualState.Active:
                        Glyph = "\uE72A";
                        GlyphBrush = (Brush)Application.Current.FindResource("AccentBrush");
                        TextBrush = (Brush)Application.Current.FindResource("TextPrimaryBrush");
                        FontWeight = FontWeights.SemiBold;
                        break;
                    case StepVisualState.Completed:
                        Glyph = "\uE73E";
                        GlyphBrush = (Brush)Application.Current.FindResource("StatusSuccessFgBrush");
                        TextBrush = (Brush)Application.Current.FindResource("TextSecondaryBrush");
                        FontWeight = FontWeights.Normal;
                        break;
                    case StepVisualState.Skipped:
                        Glyph = "\uE738";
                        GlyphBrush = (Brush)Application.Current.FindResource("TextMutedBrush");
                        TextBrush = (Brush)Application.Current.FindResource("TextMutedBrush");
                        FontWeight = FontWeights.Normal;
                        break;
                    case StepVisualState.Failed:
                        Glyph = "\uE711";
                        GlyphBrush = (Brush)Application.Current.FindResource("StatusDangerFgBrush");
                        TextBrush = (Brush)Application.Current.FindResource("StatusDangerFgBrush");
                        FontWeight = FontWeights.SemiBold;
                        break;
                    default:
                        Glyph = "\uE91F";
                        GlyphBrush = (Brush)Application.Current.FindResource("TextMutedBrush");
                        TextBrush = (Brush)Application.Current.FindResource("TextMutedBrush");
                        FontWeight = FontWeights.Normal;
                        break;
                }
            }

            private void OnPropertyChanged(string name)
                => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
