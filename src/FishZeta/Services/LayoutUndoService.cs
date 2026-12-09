using System.IO.Hashing;
using System.Text.Json;
using FishZeta.Models;

namespace FishZeta.Services;

/// <summary>
/// In-memory bounded Undo/Redo stack for destructive layout actions
/// (auto-organize, delete fence, bulk remove, restore snapshot, merge/detach tab).
/// </summary>
public sealed class LayoutUndoService
{
    private const int DefaultMaxDepth = 25;

    private sealed record SnapshotEntry(string Label, byte[] Bytes, ulong Hash);

    private readonly int _maxDepth;
    private readonly List<SnapshotEntry> _undoStack = [];
    private readonly List<SnapshotEntry> _redoStack = [];

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;
    public int UndoCount => _undoStack.Count;
    public int RedoCount => _redoStack.Count;
    public string? PeekUndoLabel => _undoStack.Count > 0 ? _undoStack[^1].Label : null;
    public string? PeekRedoLabel => _redoStack.Count > 0 ? _redoStack[^1].Label : null;

    public LayoutUndoService(int maxDepth = DefaultMaxDepth)
    {
        _maxDepth = Math.Max(1, maxDepth);
    }

    public void PushUndoPoint(AppConfig currentConfig, string label)
    {
        var entry = Capture(currentConfig, label);
        if (_undoStack.Count > 0 && _undoStack[^1].Hash == entry.Hash)
            return;

        _undoStack.Add(entry);
        if (_undoStack.Count > _maxDepth)
            _undoStack.RemoveAt(0);

        _redoStack.Clear();
    }

    public bool TryUndo(AppConfig currentConfig, out AppConfig? restored, out string? label)
    {
        restored = null;
        label = null;
        if (_undoStack.Count == 0)
            return false;

        var target = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);

        var parsed = Deserialize(target.Bytes);
        if (parsed is null)
            return false;

        _redoStack.Add(Capture(currentConfig, target.Label));
        if (_redoStack.Count > _maxDepth)
            _redoStack.RemoveAt(0);

        restored = parsed;
        label = target.Label;
        return true;
    }

    public bool TryRedo(AppConfig currentConfig, out AppConfig? restored, out string? label)
    {
        restored = null;
        label = null;
        if (_redoStack.Count == 0)
            return false;

        var target = _redoStack[^1];
        _redoStack.RemoveAt(_redoStack.Count - 1);

        var parsed = Deserialize(target.Bytes);
        if (parsed is null)
            return false;

        _undoStack.Add(Capture(currentConfig, target.Label));
        if (_undoStack.Count > _maxDepth)
            _undoStack.RemoveAt(0);

        restored = parsed;
        label = target.Label;
        return true;
    }

    private static SnapshotEntry Capture(AppConfig config, string label)
    {
        var stable = config.ShallowCloneWithoutTransients();
        var bytes = ConfigService.SerializeToBytes(stable);
        var hash = XxHash64.HashToUInt64(bytes);
        return new SnapshotEntry(label, bytes, hash);
    }

    private static AppConfig? Deserialize(byte[] bytes)
    {
        try
        {
            var cfg = JsonSerializer.Deserialize(bytes, FishZetaJsonContext.Default.AppConfig);
            return cfg is not null ? ConfigService.Normalize(cfg, clearRuntimeHiddenState: true) : null;
        }
        catch
        {
            return null;
        }
    }
}
