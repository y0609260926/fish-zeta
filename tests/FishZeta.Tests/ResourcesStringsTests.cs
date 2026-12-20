using System.Reflection;
using FishZeta.Models;
using FishZeta.Resources;
using FishZeta.ViewModels;
using Xunit;

namespace FishZeta.Tests;

public sealed class ResourcesStringsTests
{
    [Fact]
    public void AllPublicStringProperties_AreNonEmpty()
    {
        var props = typeof(Strings)
            .GetProperties(BindingFlags.Public | BindingFlags.Static)
            .Where(p => p.PropertyType == typeof(string))
            .ToList();

        Assert.NotEmpty(props);

        foreach (var prop in props)
        {
            var value = prop.GetValue(null) as string;
            Assert.False(string.IsNullOrWhiteSpace(value), $"Resource '{prop.Name}' returned null or whitespace.");
        }
    }

    [Fact]
    public void MultiLineResources_ContainRealNewlines_NotEscapedBackslashN()
    {
        var multiLineValues = new[]
        {
            Strings.FenceItem_TooltipTargetFormat,
            Strings.FenceItem_TooltipBrokenTargetFormat,
            Strings.Backup_ConfirmRestoreFormat,
            Strings.Update_ConfirmInstallFormat,
            Strings.Dialog_ConfirmRestartAdminMessage
        };

        foreach (var value in multiLineValues)
        {
            Assert.Contains("\n", value);
            Assert.DoesNotContain("\\n", value);
        }
    }

    [Fact]
    public void FenceSettingsDialogViewModel_EmptyTitle_UsesLocalizedRequiredValidationMessage()
    {
        var fenceVm = new FenceViewModel(new FenceModel { Title = "Initial" }, isLocked: false);
        var settingsVm = new FenceSettingsDialogViewModel(fenceVm)
        {
            Title = string.Empty
        };

        Assert.False(settingsVm.CanSave);
        Assert.Contains(Strings.FenceSettings_ValidationTitleRequired, settingsVm.ValidationSummary);
    }

    [Fact]
    public void AllFormatResources_FormatCleanlyWithSampleArguments()
    {
        var now = new DateTime(2026, 11, 29, 21, 30, 45);

        Assert.NotEmpty(string.Format(Strings.About_VersionFormat, "1.0.0"));
        Assert.NotEmpty(string.Format(Strings.About_VersionPillFormat, "1.0.0"));
        Assert.NotEmpty(string.Format(Strings.About_CacheWeightFormat, 42));
        Assert.NotEmpty(string.Format(Strings.About_CacheSummaryFormat, 10, "42", 0.85, 17, 20));
        Assert.NotEmpty(string.Format(Strings.About_DiskCacheSummaryFormat, 12, 1.25));
        Assert.NotEmpty(string.Format(Strings.About_CacheMetricEntriesFormat, 10));
        Assert.NotEmpty(string.Format(Strings.About_CacheMetricRatioFormat, 17, 20));
        Assert.NotEmpty(string.Format(Strings.About_CacheMetricDiskSizeFormat, 1.25));
        Assert.NotEmpty(string.Format(Strings.About_CacheMetricDiskFilesFormat, 12));
        Assert.NotEmpty(string.Format(Strings.Tray_StatusSummaryFormat, 3, Strings.Tray_StatusVisible, Strings.Tray_StatusLockedSuffix));
        Assert.NotEmpty(string.Format(Strings.Fence_DefaultNewTitleFormat, 1));
        Assert.NotEmpty(string.Format(Strings.FenceItem_TooltipMissingFormat, @"C:\missing.txt"));
        Assert.NotEmpty(string.Format(Strings.FenceItem_TooltipTargetFormat, @"C:\app.lnk", @"C:\app.exe"));
        Assert.NotEmpty(string.Format(Strings.FenceItem_TooltipBrokenTargetFormat, @"C:\app.lnk", @"C:\gone.exe"));
        Assert.NotEmpty(string.Format(Strings.FenceMenu_PruneResultFormat, "Tools", 2));
        Assert.NotEmpty(string.Format(Strings.FenceMenu_PruneNoneFormat, "Tools"));
        Assert.NotEmpty(string.Format(Strings.ItemMenu_OpenMultiFormat, 3));
        Assert.NotEmpty(string.Format(Strings.ItemMenu_PortalDeleteMultiFormat, 3));
        Assert.NotEmpty(string.Format(Strings.ItemMenu_RemoveFromFenceMultiFormat, 3));
        Assert.NotEmpty(string.Format(Strings.ItemMenu_RecycleOriginalMultiFormat, 3));
        Assert.NotEmpty(string.Format(Strings.ItemMenu_ConfirmRecycleSingleFormat, "doc.txt"));
        Assert.NotEmpty(string.Format(Strings.ItemMenu_ConfirmRecycleMultiFormat, 3));
        Assert.NotEmpty(string.Format(Strings.Canvas_MenuDeleteMultiFormat, 3));
        Assert.NotEmpty(string.Format(Strings.Canvas_ConfirmRecycleMultiFormat, 3));
        Assert.NotEmpty(string.Format(Strings.Canvas_RenameFailedFormat, "error"));
        Assert.NotEmpty(string.Format(Strings.FenceSettings_IconSizeFormat, 48));
        Assert.NotEmpty(string.Format(Strings.FenceSettings_IconSizeListFormat, 48, 20));
        Assert.NotEmpty(string.Format(Strings.FenceSettings_ValidationHexInvalidFormat, "#XYZ"));
        Assert.NotEmpty(string.Format(Strings.Rules_ValidationHotkeyInvalidFormat, "BadKey"));
        Assert.NotEmpty(string.Format(Strings.Backup_DefaultNameFormat, now));
        Assert.NotEmpty(string.Format(Strings.Backup_StatusCountFormat, 5));
        Assert.NotEmpty(string.Format(Strings.Backup_AutoBackupBeforeRestoreFormat, now));
        Assert.NotEmpty(string.Format(Strings.Backup_AutoBackupBeforeImportFormat, now));
        Assert.NotEmpty(string.Format(Strings.Backup_AutoBackupBeforeOrganizeFormat, now));
        Assert.NotEmpty(string.Format(Strings.Backup_ExportDefaultNameFormat, now));
        Assert.NotEmpty(string.Format(Strings.Backup_CliSnapshotNameFormat, now));
        Assert.NotEmpty(string.Format(Strings.Backup_ConfirmRestoreFormat, "Snap1"));
        Assert.NotEmpty(string.Format(Strings.Backup_ConfirmDeleteFormat, "Snap1"));
        Assert.NotEmpty(string.Format(Strings.Backup_NotifyRestoredFormat, "Snap1"));
        Assert.NotEmpty(string.Format(Strings.Dialog_ConfirmDeletePortalFormat, "Portal"));
        Assert.NotEmpty(string.Format(Strings.Dialog_ConfirmDeleteFenceFormat, "Fence"));
        Assert.NotEmpty(string.Format(Strings.Notify_OrganizeCompleteBodyFormat, 5, 2));
        Assert.NotEmpty(string.Format(Strings.Notify_PruneAllResultFormat, 3));
        Assert.NotEmpty(string.Format(Strings.Notify_DiagnosticsExportedFormat, "diag.zip"));
        Assert.NotEmpty(string.Format(Strings.Notify_DesktopLayoutSavedFormat, 12));
        Assert.NotEmpty(string.Format(Strings.Notify_DesktopLayoutRestoredFormat, 10, 12));
        Assert.NotEmpty(string.Format(Strings.Fence_PageLabelFormat, 1));
        Assert.NotEmpty(string.Format(Strings.Fence_SmartByExtensionTitleFormat, ".pdf"));
        Assert.NotEmpty(string.Format(Strings.Fence_SmartRecentModifiedTitleFormat, 7));
        Assert.NotEmpty(string.Format(Strings.Tray_VersionFormat, "1.0.0"));
        Assert.NotEmpty(string.Format(Strings.Notify_HotkeyConflictBodyFormat, "ToggleFences=Alt+Shift+F"));
        Assert.NotEmpty(string.Format(Strings.Notify_PageSwitchedFormat, 1, 2));
        Assert.NotEmpty(string.Format(Strings.Notify_MonitorProfileAppliedFormat, 3));
        Assert.NotEmpty(string.Format(Strings.Update_StatusAvailableFormat, "1.1.0"));
        Assert.NotEmpty(string.Format(Strings.Update_StatusDownloadingFormat, "1.1.0", 42.5));
        Assert.NotEmpty(string.Format(Strings.Update_StatusReadyFormat, "1.1.0"));
        Assert.NotEmpty(string.Format(Strings.Update_ConfirmInstallFormat, "1.1.0"));
        Assert.NotEmpty(string.Format(Strings.Update_ProgressBytesFormat, 12.5, 65.0));
        Assert.NotEmpty(string.Format(Strings.Update_ProgressUnknownFormat, 12.5));
        Assert.NotEmpty(string.Format(Strings.Update_ToastBodyFormat, "1.1.0"));
        Assert.NotEmpty(string.Format(Strings.Update_ErrorCheckFailedFormat, "timeout"));
        Assert.NotEmpty(string.Format(Strings.Update_ErrorDownloadFailedFormat, "disk full"));
        Assert.NotEmpty(string.Format(Strings.Update_ErrorHttpServerFormat, 503));
        Assert.NotEmpty(string.Format(Strings.Update_ErrorHttpStatusFormat, 400));
        Assert.NotEmpty(string.Format(Strings.Tray_UpdateAvailableTooltipFormat, "1.1.0"));
        Assert.NotEmpty(string.Format(Strings.Crash_DetailTimeFormat, now));
        Assert.NotEmpty(string.Format(Strings.Crash_DetailExceptionFormat, "InvalidOperationException: test"));
    }
}
