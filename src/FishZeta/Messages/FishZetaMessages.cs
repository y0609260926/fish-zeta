using CommunityToolkit.Mvvm.Messaging.Messages;
using FishZeta.Models;
using FishZeta.Services;

namespace FishZeta.Messages;

public sealed record ConfigSaveRequestedMessage;
public sealed record ToggleFencesVisibilityMessage;
public sealed record CreateVirtualFenceMessage(double? AtX = null, double? AtY = null, string? Title = null);
public sealed record CreateFolderPortalMessage;
public sealed record OrganizeDesktopRequestedMessage;
public sealed record OpenRulesWindowMessage;
public sealed record OpenBackupManagerMessage;
public sealed record OpenAboutWindowMessage(bool TriggerUpdateCheck = false);
public sealed record MoveItemsToFenceMessage(string TargetFenceId, IReadOnlyList<string> Paths);
public sealed record RemoveItemsFromFenceMessage(string SourceFenceId, IReadOnlyList<string> Paths);
public sealed record FenceMembershipChangedMessage;
public sealed record FenceDeleteRequestedMessage(string FenceId);
public sealed record FenceSettingsRequestedMessage(string FenceId);
public sealed record ExplorerRestartedMessage;
public sealed record ShellIconsChangedMessage(
    bool OnlyRecycleBin = false,
    IReadOnlyList<string>? ChangedPaths = null);
public sealed record ClearIconCacheRequestedMessage(bool ClearDisk = false);
public sealed record TrayNotificationMessage(
    string Title,
    string Message,
    bool IsWarning = false,
    string? ActionId = null,
    string? ActionLabel = null,
    string? ActionArg = null);
public sealed record ToastActionActivatedMessage(string ActionId, string? ActionArg);

public sealed class GetConfigRequestMessage : RequestMessage<AppConfig>;
public sealed class GetVirtualFencesRequestMessage : RequestMessage<IReadOnlyList<(string Id, string Title)>>;
public sealed class GetSiblingBoundsRequestMessage(string excludeId) : RequestMessage<IReadOnlyList<RectBox>>
{
    public string ExcludeId { get; } = excludeId;
}
public sealed class GetSnapSettingsRequestMessage : RequestMessage<(int GridSnap, int EdgeSnap)>;
public sealed record ExternalDragRestoreEntry(string Path, int TargetHiddenAttributes);
public sealed class PrepareExternalDragRequestMessage(IReadOnlyList<string> paths) : RequestMessage<IReadOnlyList<ExternalDragRestoreEntry>>
{
    public IReadOnlyList<string> Paths { get; } = paths;
}
public sealed record FinishExternalDragMessage(IReadOnlyList<ExternalDragRestoreEntry> Entries);
public sealed record PortalPathNavigatedMessage(string FenceId, string ActivePath);
public sealed record LocateItemInFenceMessage(string? FenceId, string ItemPath, int? TabIndex = null);
public sealed record MergeFenceAsTabMessage(string SourceFenceId, string TargetFenceId);
public sealed record DetachFenceTabMessage(string FenceId, int TabIndex);
public sealed record FencePageChangedMessage(string FenceId, int PageIndex);
public sealed record CreateSmartQueryFenceMessage(
    SmartQueryKind Kind = SmartQueryKind.RecentModified,
    string? Title = null,
    string? Filter = null,
    int Days = 7,
    string? Roots = null,
    bool Recursive = false);
public sealed record TogglePeekFencesMessage;
public sealed record QuickPreviewRequestedMessage(string Path);
public sealed record UndoRequestedMessage;
public sealed record RedoRequestedMessage;
