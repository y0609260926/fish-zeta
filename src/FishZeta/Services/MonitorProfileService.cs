using FishZeta.Models;

namespace FishZeta.Services;

/// <summary>
/// Saves and restores per-display-topology fence layout profiles so docking/undocking
/// monitors preserves each multi-monitor arrangement instead of permanently clamping coordinates.
/// </summary>
public static class MonitorProfileService
{
    public static int SaveCurrentTopologyLayout(AppConfig config, string topologySignature)
    {
        if (string.IsNullOrWhiteSpace(topologySignature))
            return 0;

        var map = new Dictionary<string, MonitorFenceBounds>(config.Fences.Count + config.Widgets.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var fence in config.Fences)
        {
            map[fence.Id] = new MonitorFenceBounds
            {
                X = fence.X,
                Y = fence.Y,
                Width = fence.Width,
                Height = fence.Height,
                ExpandedHeight = fence.ExpandedHeight,
                IsRolledUp = fence.IsRolledUp,
                PageIndex = fence.PageIndex
            };
        }

        foreach (var widget in config.Widgets)
        {
            map[widget.Id] = new MonitorFenceBounds
            {
                X = widget.X,
                Y = widget.Y,
                Width = widget.Width,
                Height = widget.Height,
                ExpandedHeight = widget.Height,
                IsRolledUp = false,
                PageIndex = widget.PageIndex
            };
        }

        config.MonitorProfiles[topologySignature] = map;

        // Prune stale fence/widget IDs across existing topologies and cap stored topology count
        var validIds = new HashSet<string>(
            config.Fences.Select(f => f.Id).Concat(config.Widgets.Select(w => w.Id)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var (sig, saved) in config.MonitorProfiles)
        {
            if (string.Equals(sig, topologySignature, StringComparison.OrdinalIgnoreCase))
                continue;
            var staleIds = saved.Keys.Where(id => !validIds.Contains(id)).ToList();
            foreach (var staleId in staleIds)
                saved.Remove(staleId);
        }

        const int maxTopologies = 16;
        if (config.MonitorProfiles.Count > maxTopologies)
        {
            var toDrop = config.MonitorProfiles.Keys
                .Where(k => !string.Equals(k, topologySignature, StringComparison.OrdinalIgnoreCase))
                .Take(config.MonitorProfiles.Count - maxTopologies)
                .ToList();
            foreach (var key in toDrop)
                config.MonitorProfiles.Remove(key);
        }

        return map.Count;
    }

    public static bool TryApplyTopologyLayout(AppConfig config, string topologySignature, out int appliedCount)
    {
        appliedCount = 0;
        if (string.IsNullOrWhiteSpace(topologySignature)
            || !config.MonitorProfiles.TryGetValue(topologySignature, out var savedMap)
            || savedMap.Count == 0)
        {
            return false;
        }

        foreach (var fence in config.Fences)
        {
            if (!savedMap.TryGetValue(fence.Id, out var bounds))
                continue;

            fence.X = bounds.X;
            fence.Y = bounds.Y;
            fence.Width = bounds.Width;
            fence.Height = bounds.Height;
            fence.ExpandedHeight = bounds.ExpandedHeight;
            fence.IsRolledUp = bounds.IsRolledUp;
            fence.PageIndex = Math.Clamp(bounds.PageIndex, 0, Math.Max(0, config.PageCount - 1));
            appliedCount++;
        }

        foreach (var widget in config.Widgets)
        {
            if (!savedMap.TryGetValue(widget.Id, out var bounds))
                continue;

            widget.X = bounds.X;
            widget.Y = bounds.Y;
            widget.Width = Math.Max(260, bounds.Width);
            widget.Height = Math.Max(176, bounds.Height);
            widget.PageIndex = Math.Clamp(bounds.PageIndex, 0, Math.Max(0, config.PageCount - 1));
            appliedCount++;
        }

        return appliedCount > 0;
    }
}
