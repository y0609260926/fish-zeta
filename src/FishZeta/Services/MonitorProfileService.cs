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

        var map = new Dictionary<string, MonitorFenceBounds>(config.Fences.Count, StringComparer.OrdinalIgnoreCase);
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

        config.MonitorProfiles[topologySignature] = map;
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

        return appliedCount > 0;
    }
}
