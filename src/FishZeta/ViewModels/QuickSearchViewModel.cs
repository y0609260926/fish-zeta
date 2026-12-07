using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using FishZeta.Messages;
using FishZeta.Services;

namespace FishZeta.ViewModels;

public sealed record QuickSearchEntry(string FenceTitle, FenceItemViewModel Item, string? FenceId = null)
{
    public string DisplayName => Item.DisplayName;
    public string FullPath => Item.FullPath;
}

public sealed partial class QuickSearchViewModel : ObservableObject
{
    private readonly IReadOnlyList<QuickSearchEntry> _allEntries;
    private readonly IMessenger _messenger;

    public BatchObservableCollection<QuickSearchEntry> Results { get; } = [];

    [ObservableProperty]
    public partial string Query { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(OpenSelectedLocationCommand))]
    [NotifyCanExecuteChangedFor(nameof(LocateSelectedCommand))]
    [NotifyCanExecuteChangedFor(nameof(RunSelectedAsAdminCommand))]
    public partial QuickSearchEntry? SelectedResult { get; set; }

    public bool HasResults => Results.Count > 0;

    public event Action? RequestClose;

    public QuickSearchViewModel(IEnumerable<QuickSearchEntry> entries, IMessenger? messenger = null)
    {
        _allEntries = entries.ToList();
        _messenger = messenger ?? WeakReferenceMessenger.Default;
        ApplyFilter();
    }

    partial void OnQueryChanged(string value) => ApplyFilter();

    private void ApplyFilter()
    {
        var trimmed = Query.Trim();
        List<QuickSearchEntry> filtered;

        if (string.IsNullOrEmpty(trimmed))
        {
            filtered = _allEntries.Take(40).ToList();
        }
        else
        {
            filtered = _allEntries
                .Select(e => (Entry: e, Score: ScoreEntry(e, trimmed)))
                .Where(x => x.Score > 0)
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Entry.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Take(60)
                .Select(x => x.Entry)
                .ToList();
        }

        Results.ReplaceAll(filtered);
        SelectedResult = Results.FirstOrDefault();
        OnPropertyChanged(nameof(HasResults));
    }

    internal static int ScoreEntry(QuickSearchEntry entry, string query)
    {
        var nameScore = PinyinSearchHelper.ScoreMatch(entry.DisplayName, query);
        if (nameScore > 0)
            return nameScore;

        var fenceScore = PinyinSearchHelper.ScoreMatch(entry.FenceTitle, query);
        if (fenceScore > 0)
            return Math.Min(35, fenceScore / 2);

        if (entry.FullPath.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 20;

        return 0;
    }

    public void MoveSelection(int delta)
    {
        if (Results.Count == 0)
            return;

        var currentIdx = SelectedResult is not null ? Results.IndexOf(SelectedResult) : -1;
        var nextIdx = currentIdx < 0
            ? 0
            : Math.Clamp(currentIdx + delta, 0, Results.Count - 1);
        SelectedResult = Results[nextIdx];
    }

    private bool HasSelected() => SelectedResult is not null;

    private bool CanRunSelectedAsAdmin()
        => SelectedResult is not null
           && !SelectedResult.Item.IsShellVirtual
           && !SelectedResult.Item.IsDirectory;

    [RelayCommand(CanExecute = nameof(HasSelected))]
    public void OpenSelected()
    {
        if (SelectedResult is null)
            return;

        SelectedResult.Item.Open();
        RequestClose?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(HasSelected))]
    public void OpenSelectedLocation()
    {
        if (SelectedResult is null)
            return;

        SelectedResult.Item.OpenLocation();
        RequestClose?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(HasSelected))]
    public void LocateSelected()
    {
        if (SelectedResult is null)
            return;

        _messenger.Send(new LocateItemInFenceMessage(SelectedResult.FenceId, SelectedResult.FullPath));
        RequestClose?.Invoke();
    }

    [RelayCommand(CanExecute = nameof(CanRunSelectedAsAdmin))]
    public void RunSelectedAsAdmin()
    {
        if (!CanRunSelectedAsAdmin())
            return;

        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = SelectedResult!.FullPath,
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch
        {
            // Ignore UAC cancel or launch error
        }

        RequestClose?.Invoke();
    }
}
