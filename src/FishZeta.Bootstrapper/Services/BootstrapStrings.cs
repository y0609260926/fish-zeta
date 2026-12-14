using System;
using System.Globalization;

namespace FishZeta.Bootstrapper.Services
{
    public static class BootstrapStrings
    {
        public static bool IsChinese =>
            CultureInfo.CurrentUICulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        private static string T(string zh, string en) => IsChinese ? zh : en;

        public static string WindowTitle => T("FishZeta Bootstrapper", "FishZeta Online Installer");
        public static string UninstallWindowTitle => T("卸载 FishZeta", "Uninstall FishZeta");
        public static string SubtitleInstall => T("在线初始化与安装向导", "Desktop Fence Organizer · Online Setup & Bootstrapper");
        public static string SubtitleUninstall => T("从您的计算机移除 FishZeta", "Remove FishZeta from your computer");

        public static string SectionEnvironment => T("运行环境", "Environment Check");
        public static string SectionInstallPath => T("安装位置", "Install Location");
        public static string SectionOptions => T("安装选项", "Setup Options");

        public static string CheckOsTitle => T("操作系统", "Operating System");
        public static string CheckOsUnsupported => T("需要 Windows 10 (2004 / Build 19041) 或 Windows 11", "Requires Windows 10 (2004 / Build 19041) or Windows 11");
        public static string CheckArchTitle => T("系统架构", "Architecture");
        public static string CheckArchX64 => T("64 位 (x64)", "64-bit (x64) · Supported");
        public static string CheckArchUnsupported => T("仅支持 64 位 Windows (x64)", "Requires 64-bit Windows (x64)");
        public static string CheckDotNetTitle => T(".NET 10", ".NET 10 Desktop Runtime");
        public static string CheckDotNetInstalledFmt => T("已安装 {0} (x64)", "Installed {0} (x64)");
        public static string CheckDotNetMissing => T("缺失", "Not detected · Will be downloaded and installed automatically");
        public static string CheckDiskTitle => T("磁盘空间", "Disk Space");
        public static string CheckDiskOkFmt => T("可用 {0}（需要至少 {1}）", "{0} free (requires at least {1})");
        public static string CheckDiskLowFmt => T("可用空间不足：{0}（需要至少 {1}）", "Insufficient space: {0} free (requires {1})");
        public static string CheckInstallStateTitle => T("安装状态", "Installation State");
        public static string CheckInstallFresh => T("安装", "Fresh installation");
        public static string CheckInstallUpgradeFmt => T("更新", "Installed {0} · Will upgrade in place");
        public static string CheckInstallRunningSuffix => T("（实例运行）", " (running instance will be closed)");

        public static string ManifestLoading => T("正在连接...", "Fetching latest release info...");
        public static string StartupFetchingTitle => T("正在连接...", "Fetching latest online version...");
        public static string StartupFetchingSubtitle => T("正在连接服务器", "Connecting to release server and checking runtime environment");
        public static string StartupSelfUpdatingTitleFmt => T("正在更新启动器至 v{0}...", "Updating launcher to v{0}...");
        public static string StartupSelfUpdatingSubtitle => T("正在下载新版启动器...", "Downloading latest launcher executable...");
        public static string StartupSelfUpdateVerifying => T("正在校验启动器完整性 (SHA-256)...", "Verifying launcher checksum (SHA-256)...");
        public static string StartupSelfUpdateRestarting => T("正在重启新版启动器...", "Restarting updated launcher...");
        public static string ManifestReadyFmt => T("v{0} · 包 {1}", "Latest v{0} · Package {1}");
        public static string ManifestFailedFmt => T("连接失败：{0}", "Failed to load release manifest: {0}");
        public static string RetryButton => T("重试", "Retry");
        public static string BrowseButton => T("浏览...", "Browse...");
        public static string FolderPickerTitle => T("选择 FishZeta 安装目录", "Choose FishZeta installation folder");

        public static string OptionDesktopShortcut => T("创建桌面快捷方式", "Create Desktop shortcut");
        public static string OptionStartMenuShortcut => T("创建开始菜单快捷方式", "Create Start Menu shortcut");
        public static string OptionAutoStart => T("随 Windows 登录自动启动", "Start automatically with Windows");
        public static string OptionLaunchAfterInstall => T("启动 FishZeta", "Launch FishZeta now");

        public static string ButtonInstall => T("安装", "Install Now");
        public static string ButtonUpgrade => T("升级 / 修复", "Upgrade / Repair");
        public static string ButtonCancel => T("取消", "Cancel");
        public static string ButtonBack => T("返回", "Back");
        public static string ButtonFinish => T("完成", "Finish");
        public static string ButtonOpenFolder => T("打开安装目录", "Open Folder");
        public static string ButtonUninstall => T("卸载 FishZeta", "Uninstall FishZeta");

        public static string StepStopRunning => T("检测并关闭运行中的实例", "Check & close running instances");
        public static string StepInstallDotNet => T("准备 .NET 10 Desktop Runtime (x64)", "Prepare .NET 10 Desktop Runtime (x64)");
        public static string StepDownloadPackage => T("下载并校验 FishZeta ", "Download & verify FishZeta package");
        public static string StepExtractDeploy => T("解压并部署程序文件", "Extract & deploy application files");
        public static string StepSystemIntegration => T("创建快捷方式与系统注册", "Create shortcuts & register app");

        public static string StatusStoppingInstances => T("正在关闭 FishZeta...", "Closing running FishZeta instances...");
        public static string StatusDotNetAlreadyReady => T(".NET 10 Desktop Runtime 就绪", ".NET 10 Desktop Runtime ready, skipped");
        public static string StatusDotNetFetchingMeta => T("正在连接...", "Resolving official .NET 10 Desktop Runtime download...");
        public static string StatusDotNetDownloadingFmt => T("正在下载 .NET 10 Desktop Runtime ({0})...", "Downloading .NET 10 Desktop Runtime ({0})...");
        public static string StatusDotNetVerifying => T("正在校验 .NET 10 Desktop Runtime 完整性 (SHA-512)...", "Verifying .NET 10 Runtime integrity (SHA-512)...");
        public static string StatusDotNetInstalling => T("正在安装 .NET 10 Desktop Runtime...", "Installing .NET 10 Desktop Runtime silently (UAC may prompt)...");
        public static string StatusPackageDownloadingFmt => T("正在下载 FishZeta v{0}...", "Downloading FishZeta v{0}...");
        public static string StatusPackageVerifying => T("正在校验安装包 SHA-256 哈希...", "Verifying package SHA-256 checksum...");
        public static string StatusExtracting => T("正在解压...", "Extracting application files...");
        public static string StatusDeploying => T("正在安装...", "Deploying files to target directory...");
        public static string StatusIntegrating => T("正在配置...", "Configuring shortcuts, startup, and uninstall entry...");

        public static string InstallCompleteTitle => T("FishZeta 安装完成", "FishZeta Installed");
        public static string InstallCompleteSummaryFmt => T("已成功安装版本 v{0} 至：\n{1}", "Successfully installed v{0} to:\n{1}");
        public static string InstallCompleteRebootNote => T("尽快重新启动。", "Note: The .NET 10 Runtime installer recommended a reboot to finalize registration.");
        public static string InstallFailedTitle => T("安装未完成", "Installation Failed");
        public static string InstallCanceledTitle => T("已取消安装", "Installation Canceled");

        public static string UninstallConfirmHint => T("将移除程序文件、桌面与开始菜单快捷方式、开机自启项以及系统卸载记录。", "This will remove program files, Desktop/Start Menu shortcuts, auto-start entry, and uninstall registration.");
        public static string UninstallKeepDataOption => T("保留我的桌面分区配置、规则与备份数据 (%LocalAppData%\\FishZeta)", "Keep my fence layout settings, rules, and backups (%LocalAppData%\\FishZeta)");
        public static string UninstallProgressStatus => T("正在卸载 FishZeta...", "Uninstalling FishZeta...");
        public static string UninstallCompleteTitle => T("FishZeta 已卸载", "FishZeta Uninstalled");
        public static string UninstallCompleteKeptData => T("程序已从您的计算机移除，用户配置与备份数据已保留。", "FishZeta has been removed. Your configuration and backups were preserved.");
        public static string UninstallCompleteRemovedData => T("程序及所有用户配置与缓存数据均已清理完成。", "FishZeta and all user configuration data have been removed.");
        public static string UninstallFailedTitle => T("卸载失败", "Uninstall Failed");

        public static string ErrorInvalidInstallPath => T("安装目录无效。", "Invalid install directory. Please select an accessible local folder.");
        public static string ErrorElevationCanceled => T("提升失败。", "Administrator elevation was canceled.");
        public static string ErrorDotNetInstallFailedFmt => T(".NET 10 Desktop Runtime 安装失败（退出码 {0}）。", ".NET 10 Desktop Runtime installation failed (exit code {0}).");
        public static string ErrorDotNetVerifyFailed => T("未能检测到有效 .NET 10 Desktop Runtime运行时。", ".NET 10 Desktop Runtime setup finished, but runtime verification failed. Try rebooting.");
        public static string ErrorHashMismatch => T("安装包校验失败（SHA-256 不匹配）。", "Package checksum verification failed (SHA-256 mismatch).");
        public static string ErrorMissingExecutable => T("校验失败。", "Extracted package does not contain FishZeta.exe.");
        public static string ErrorUnsafeArchivePath => T("安装包包含不安全的路径条目。", "Archive contains an unsafe entry path; extraction aborted.");
        public static string ErrorDisallowedUrl => T("下载地址不受信任。", "Download URL is not allowed (HTTPS or localhost required).");

        // Development Simulation & Sandbox strings
        public static string DevBarTitle => T("开发测试模式", "Dev Test Mode");
        public static string DevModeReal => T("真实模式", "Real");
        public static string DevModeSimulate => T("模拟模式", "Simulate");
        public static string DevModeSandbox => T("沙盒模式", "Sandbox");
        public static string DevSpeedFast => T("3x 极速", "3x Fast");
        public static string DevToggleUninstall => T("预览卸载", "Preview Uninstall");
        public static string DevToggleInstall => T("返回安装", "Back to Install");
        public static string DevReplayStartup => T("重播启动", "Replay");
        public static string DevSimulateBannerNote => T("模拟模式：全程不改动真实文件、注册表、快捷方式或运行中进程。", "Simulation mode: no real files, registry, shortcuts, or processes are modified.");
        public static string DevSandboxBannerNote => T("沙盒模式：执行真实下载校验与解压，但跳过注册表、快捷方式、自启项与进程关闭。", "Sandbox mode: performs real download/verify/extract, skipping registry, shortcuts, startup, and process termination.");
        public static string SandboxSkippedStatus => T("沙盒模式：已跳过系统集成写入", "Sandbox mode: skipped system integration");
        public static string SandboxSkippedProcessStatus => T("沙盒模式：已跳过关闭运行中进程", "Sandbox mode: skipped closing running processes");
        public static string SandboxSkippedRuntimeStatus => T("沙盒模式：已跳过全局 .NET 运行时安装", "Sandbox mode: skipped global .NET runtime setup");

        public static string SimScenarioMissingDotNet => T("缺失 .NET 10 运行时（完整 5 步）", "Missing .NET 10 Runtime (full 5 steps)");
        public static string SimScenarioFreshReady => T("环境齐全 · 全新安装（跳过运行时）", "All Ready · Fresh Install (skip runtime)");
        public static string SimScenarioUpgradeRunning => T("旧版覆盖升级 + 运行中实例警告", "Upgrade + Running Instance Warning");
        public static string SimScenarioReboot => T("安装 .NET 10 后提示建议重启", ".NET 10 Installed · Reboot Recommended");
        public static string SimScenarioUnsupportedOs => T("拦截：操作系统版本过低 (18363)", "Blocked: Unsupported OS (Build 18363)");
        public static string SimScenarioLowDisk => T("拦截：磁盘剩余空间不足 (42 MB)", "Blocked: Insufficient Disk Space (42 MB)");
        public static string SimScenarioManifestError => T("异常：获取版本清单超时/失败", "Error: Manifest Fetch Failed");
        public static string SimScenarioHashError => T("异常：安装包 SHA-256 校验不匹配", "Error: SHA-256 Hash Mismatch");
        public static string SimScenarioDotNetError => T("异常：.NET 10 静默安装失败 (1603)", "Error: .NET 10 Setup Failed (1603)");
        public static string SimScenarioSelfUpdate => T("启动器自我更新（下载校验并重启）", "Bootstrapper Self-Update (download, verify & restart)");
        public static string SimManifestNetworkError => T("[模拟] 无法连接到 GitHub Releases (网络超时)", "[SIM] Unable to reach GitHub Releases (timeout)");

        public static string FormatBytes(long bytes)
        {
            if (bytes < 0) bytes = 0;
            if (bytes >= 1024L * 1024L * 1024L)
                return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
            if (bytes >= 1024L * 1024L)
                return $"{bytes / (1024.0 * 1024.0):0.0} MB";
            if (bytes >= 1024L)
                return $"{bytes / 1024.0:0.0} KB";
            return $"{bytes} B";
        }

        public static string FormatSpeed(double bytesPerSec)
        {
            if (bytesPerSec <= 1) return string.Empty;
            if (bytesPerSec >= 1024.0 * 1024.0)
                return $"{bytesPerSec / (1024.0 * 1024.0):0.0} MB/s";
            if (bytesPerSec >= 1024.0)
                return $"{bytesPerSec / 1024.0:0.0} KB/s";
            return $"{bytesPerSec:0} B/s";
        }
    }
}
