using System.Buffers;
using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.HighPerformance.Buffers;
using FishZeta.Models;
using Microsoft.Extensions.Caching.Memory;

namespace FishZeta.Services;

public sealed record DesktopEntry(string Path, bool IsDirectory);

public sealed record OrganizeAssignment(FenceModel Fence, FenceItemModel Item);

public sealed record OrganizeResult(
    List<FenceModel> CreatedFences,
    List<OrganizeAssignment> AddedItems);

public interface IRuleMatcher
{
    int Order { get; }
    bool IsMatch(string path, bool isDirectory, AutoRuleModel rule);
}

public sealed class FolderRuleMatcher : IRuleMatcher
{
    public int Order => 10;

    public bool IsMatch(string path, bool isDirectory, AutoRuleModel rule)
        => isDirectory && rule.MatchFolders;
}

public sealed class PatternRuleMatcher : IRuleMatcher
{
    private static readonly MemoryCache RegexCache = new(new MemoryCacheOptions
    {
        SizeLimit = 256,
        CompactionPercentage = 0.25
    });

    public int Order => 15;

    public bool IsMatch(string path, bool isDirectory, AutoRuleModel rule)
    {
        if (string.IsNullOrWhiteSpace(rule.NamePattern))
            return false;

        var fileName = Path.GetFileName(FileOperationHelper.TrimTrailingSeparators(path));
        if (string.IsNullOrEmpty(fileName))
            return false;

        return PatternMatches(fileName, rule.NamePattern);
    }

    public static bool PatternMatches(string fileName, string rawPattern)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(rawPattern))
            return false;

        if (!RegexCache.TryGetValue(rawPattern, out Regex? regex))
        {
            regex = CompilePattern(rawPattern);
            using var entry = RegexCache.CreateEntry(rawPattern);
            entry.Size = 1;
            entry.Value = regex;
        }
        if (regex is null)
            return false;

        try
        {
            return regex.IsMatch(fileName);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    public static bool TryValidatePattern(string? rawPattern, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(rawPattern))
            return true;

        var trimmed = rawPattern.Trim();
        if (trimmed.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            var expr = trimmed[6..].Trim();
            if (string.IsNullOrEmpty(expr))
            {
                error = "Empty regex pattern";
                return false;
            }
            try
            {
                _ = new Regex(expr, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                return true;
            }
            catch (ArgumentException ex)
            {
                error = ex.Message;
                return false;
            }
        }

        return true;
    }

    private static Regex? CompilePattern(string raw)
    {
        var trimmed = raw.Trim();
        try
        {
            if (trimmed.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                var expr = trimmed[6..].Trim();
                if (string.IsNullOrEmpty(expr))
                    return null;
                return new Regex(expr, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }

            // Support semicolon-separated glob patterns (* and ?)
            var parts = trimmed.Split([';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0)
                return null;

            var regexParts = parts.Select(p => "^" + Regex.Escape(p).Replace("\\*", ".*").Replace("\\?", ".") + "$");
            return new Regex(string.Join("|", regexParts), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        }
        catch
        {
            return null;
        }
    }
}

public sealed class ExtensionRuleMatcher : IRuleMatcher
{
    private static readonly SearchValues<char> ExtensionDelimiters = SearchValues.Create(";, \t");
    private static readonly MemoryCache ParsedCache = new(new MemoryCacheOptions
    {
        SizeLimit = 512,
        CompactionPercentage = 0.25
    });

    public int Order => 20;

    public bool IsMatch(string path, bool isDirectory, AutoRuleModel rule)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(rule.Extensions))
            return false;

        var ext = Path.GetExtension(path);
        return ExtensionMatches(ext, rule.Extensions);
    }

    public static bool ExtensionMatches(string fileExtension, string ruleExtensions)
    {
        if (string.IsNullOrWhiteSpace(fileExtension) || string.IsNullOrWhiteSpace(ruleExtensions))
            return false;

        var fileExt = fileExtension.AsSpan().Trim();
        if (fileExt.StartsWith('.'))
            fileExt = fileExt[1..];
        if (fileExt.IsEmpty)
            return false;

        if (!ParsedCache.TryGetValue(ruleExtensions, out (bool MatchAny, HashSet<string> Extensions) parsed))
        {
            parsed = ParseExtensions(ruleExtensions);
            using var entry = ParsedCache.CreateEntry(ruleExtensions);
            entry.Size = 1;
            entry.Value = parsed;
        }
        if (parsed.MatchAny)
            return true;

        return parsed.Extensions.GetAlternateLookup<ReadOnlySpan<char>>().Contains(fileExt);
    }

    private static (bool MatchAny, HashSet<string> Extensions) ParseExtensions(string ruleExtensions)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var span = ruleExtensions.AsSpan();
        while (!span.IsEmpty)
        {
            var sepIdx = span.IndexOfAny(ExtensionDelimiters);
            ReadOnlySpan<char> rawToken;
            if (sepIdx >= 0)
            {
                rawToken = span[..sepIdx];
                span = span[(sepIdx + 1)..];
            }
            else
            {
                rawToken = span;
                span = ReadOnlySpan<char>.Empty;
            }

            var token = rawToken.Trim();
            if (token.IsEmpty)
                continue;

            if (token.SequenceEqual("*") || token.SequenceEqual(".*"))
                return (true, set);

            if (token.StartsWith('.'))
                token = token[1..];

            if (!token.IsEmpty)
                set.Add(StringPool.Shared.GetOrAdd(token));
        }

        return (false, set);
    }
}

public sealed class ShortcutTargetRuleMatcher : IRuleMatcher
{
    public int Order => 25;

    public bool IsMatch(string path, bool isDirectory, AutoRuleModel rule)
    {
        if (isDirectory || string.IsNullOrWhiteSpace(rule.ShortcutTargetPattern))
            return false;

        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            return false;

        var info = Interop.ShellLinkHelper.ResolveShortcutTarget(path);
        if (info is null || string.IsNullOrWhiteSpace(info.TargetPath))
            return false;

        return PatternRuleMatcher.PatternMatches(info.TargetPath, rule.ShortcutTargetPattern)
               || info.TargetPath.Contains(rule.ShortcutTargetPattern.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class FileMetadataRuleMatcher : IRuleMatcher
{
    public int Order => 30;

    public bool IsMatch(string path, bool isDirectory, AutoRuleModel rule)
    {
        var hasSize = rule.MinSizeBytes.HasValue || rule.MaxSizeBytes.HasValue;
        var hasAge = rule.MinAgeDays.HasValue || rule.MaxAgeDays.HasValue;
        if (!hasSize && !hasAge)
            return false;

        try
        {
            if (isDirectory)
            {
                if (hasSize)
                    return false;
                if (!Directory.Exists(path))
                    return false;
                var ageDays = (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(path)).TotalDays;
                if (rule.MinAgeDays.HasValue && ageDays < rule.MinAgeDays.Value)
                    return false;
                if (rule.MaxAgeDays.HasValue && ageDays > rule.MaxAgeDays.Value)
                    return false;
                return true;
            }

            var fi = new FileInfo(path);
            if (!fi.Exists)
                return false;

            if (rule.MinSizeBytes.HasValue && fi.Length < rule.MinSizeBytes.Value)
                return false;
            if (rule.MaxSizeBytes.HasValue && fi.Length > rule.MaxSizeBytes.Value)
                return false;

            if (hasAge)
            {
                var ageDays = (DateTime.UtcNow - fi.LastWriteTimeUtc).TotalDays;
                if (rule.MinAgeDays.HasValue && ageDays < rule.MinAgeDays.Value)
                    return false;
                if (rule.MaxAgeDays.HasValue && ageDays > rule.MaxAgeDays.Value)
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }
}

public sealed class FallbackRuleMatcher : IRuleMatcher
{
    public int Order => 1000;

    public bool IsMatch(string path, bool isDirectory, AutoRuleModel rule)
        => rule.MatchAllFallback;
}

public static class AutoRuleEngine
{
    private static readonly IRuleMatcher[] DefaultMatchers =
    [
        new FolderRuleMatcher(),
        new PatternRuleMatcher(),
        new ExtensionRuleMatcher(),
        new ShortcutTargetRuleMatcher(),
        new FileMetadataRuleMatcher(),
        new FallbackRuleMatcher()
    ];

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini",
        "thumbs.db"
    };

    public static bool ShouldIgnore(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return true;

        var name = Path.GetFileName(FileOperationHelper.TrimTrailingSeparators(path));
        return string.IsNullOrEmpty(name) || IgnoredFileNames.Contains(name);
    }

    public static AutoRuleModel? MatchRule(
        string path,
        bool isDirectory,
        IEnumerable<AutoRuleModel> rules,
        IEnumerable<IRuleMatcher>? matchers = null)
    {
        if (ShouldIgnore(path))
            return null;

        var orderedRules = rules.Where(r => r.Enabled).OrderBy(r => r.Priority).ToList();
        var orderedMatchers = (matchers ?? DefaultMatchers).OrderBy(m => m.Order).ToList();
        return MatchOrderedRules(path, isDirectory, orderedRules, orderedMatchers);
    }

    private static bool IsConditionActive(IRuleMatcher matcher, AutoRuleModel rule) => matcher switch
    {
        FolderRuleMatcher => rule.MatchFolders,
        PatternRuleMatcher => !string.IsNullOrWhiteSpace(rule.NamePattern),
        ExtensionRuleMatcher => !string.IsNullOrWhiteSpace(rule.Extensions),
        ShortcutTargetRuleMatcher => !string.IsNullOrWhiteSpace(rule.ShortcutTargetPattern),
        FileMetadataRuleMatcher => rule.MinSizeBytes.HasValue || rule.MaxSizeBytes.HasValue || rule.MinAgeDays.HasValue || rule.MaxAgeDays.HasValue,
        FallbackRuleMatcher => rule.MatchAllFallback,
        _ => true
    };

    private static AutoRuleModel? MatchOrderedRules(
        string path,
        bool isDirectory,
        IReadOnlyList<AutoRuleModel> orderedEnabledRules,
        IReadOnlyList<IRuleMatcher> orderedMatchers)
    {
        foreach (var rule in orderedEnabledRules)
        {
            if (rule.MatchAllConditions && !rule.MatchAllFallback)
            {
                var activeCount = 0;
                var allMatched = true;
                foreach (var matcher in orderedMatchers)
                {
                    if (matcher is FallbackRuleMatcher)
                        continue;
                    if (!IsConditionActive(matcher, rule))
                        continue;

                    activeCount++;
                    if (!matcher.IsMatch(path, isDirectory, rule))
                    {
                        allMatched = false;
                        break;
                    }
                }

                if (activeCount > 0 && allMatched)
                    return rule;
            }
            else
            {
                foreach (var matcher in orderedMatchers)
                {
                    if (matcher.IsMatch(path, isDirectory, rule))
                        return rule;
                }
            }
        }

        return null;
    }

    public static bool ExtensionMatches(string fileExtension, string ruleExtensions)
        => ExtensionRuleMatcher.ExtensionMatches(fileExtension, ruleExtensions);

    public static List<DesktopEntry> ScanDesktopEntries(
        bool includePublicDesktop,
        IReadOnlyDictionary<string, int>? trackedHiddenAttributes = null)
    {
        var entries = new List<DesktopEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                return;

            try
            {
                var dirInfo = new DirectoryInfo(folder);
                foreach (var fsi in dirInfo.EnumerateFileSystemInfos())
                {
                    var fullName = fsi.FullName;
                    if (ShouldIgnore(fullName))
                        continue;

                    var attrs = fsi.Attributes;
                    var isHiddenOrSystem = (attrs & (FileAttributes.Hidden | FileAttributes.System)) != 0;
                    if (isHiddenOrSystem)
                    {
                        var key = DesktopCanvasService.NormalizeKey(fullName);
                        if (trackedHiddenAttributes is null || !trackedHiddenAttributes.ContainsKey(key))
                            continue;
                    }

                    var isDir = (attrs & FileAttributes.Directory) != 0;
                    if (seen.Add(fullName))
                        entries.Add(new DesktopEntry(fullName, IsDirectory: isDir));
                }
            }
            catch
            {
                // Ignore permission errors on protected directories
            }
        }

        ScanFolder(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        if (includePublicDesktop)
            ScanFolder(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));

        return entries;
    }

    public sealed record OrganizePreviewItem(string Path, string TargetFenceTitle, string RuleName, bool IsExcluded);

    public static List<OrganizePreviewItem> PreviewOrganize(
        IEnumerable<DesktopEntry> entries,
        AppConfig config,
        IReadOnlyList<AutoRuleModel>? overrideRules = null,
        IEnumerable<IRuleMatcher>? matchers = null)
    {
        var preview = new List<OrganizePreviewItem>();
        var existingPaths = DesktopCanvasService.CollectFencedPaths(config);
        var orderedRules = (overrideRules ?? config.Rules).Where(r => r.Enabled).OrderBy(r => r.Priority).ToList();
        var orderedMatchers = (matchers ?? DefaultMatchers).OrderBy(m => m.Order).ToList();

        foreach (var entry in entries)
        {
            var key = DesktopCanvasService.NormalizeKey(entry.Path);
            if (ShouldIgnore(entry.Path) || existingPaths.Contains(key))
                continue;

            var rule = MatchOrderedRules(entry.Path, entry.IsDirectory, orderedRules, orderedMatchers);
            if (rule is null)
                continue;

            if (rule.IsExclude)
            {
                preview.Add(new OrganizePreviewItem(entry.Path, string.Empty, rule.Name, IsExcluded: true));
                continue;
            }

            if (string.IsNullOrWhiteSpace(rule.TargetFenceTitle))
                continue;

            preview.Add(new OrganizePreviewItem(entry.Path, rule.TargetFenceTitle.Trim(), rule.Name, IsExcluded: false));
            existingPaths.Add(key);
        }

        return preview;
    }

    /// <summary>
    /// Organizes desktop entries into virtual fences purely by reference (zero file movement on disk).
    /// </summary>
    public static OrganizeResult OrganizeEntries(
        IEnumerable<DesktopEntry> entries,
        AppConfig config,
        double workAreaWidth,
        double workAreaHeight,
        IReadOnlyList<AutoRuleModel>? overrideRules = null,
        IEnumerable<IRuleMatcher>? matchers = null,
        double workAreaLeft = 0,
        double workAreaTop = 0)
    {
        var createdFences = new List<FenceModel>();
        var addedItems = new List<OrganizeAssignment>();
        var existingPaths = DesktopCanvasService.CollectFencedPaths(config);
        var orderedRules = (overrideRules ?? config.Rules).Where(r => r.Enabled).OrderBy(r => r.Priority).ToList();
        var orderedMatchers = (matchers ?? DefaultMatchers).OrderBy(m => m.Order).ToList();
        var fencesByTitle = new Dictionary<string, FenceModel>(StringComparer.OrdinalIgnoreCase);
        var tabTargetsByTitle = new Dictionary<string, (FenceModel Fence, FenceTabModel Tab)>(StringComparer.OrdinalIgnoreCase);
        foreach (var fence in config.Fences)
        {
            if (fence.Kind == FenceKind.Virtual && !string.IsNullOrWhiteSpace(fence.Title))
                fencesByTitle.TryAdd(fence.Title.Trim(), fence);

            if (fence.Tabs is { Count: > 0 })
            {
                foreach (var tab in fence.Tabs)
                {
                    if (tab.Kind == FenceKind.Virtual && !string.IsNullOrWhiteSpace(tab.Title))
                        tabTargetsByTitle.TryAdd(tab.Title.Trim(), (fence, tab));
                }
            }
        }

        foreach (var entry in entries)
        {
            var key = DesktopCanvasService.NormalizeKey(entry.Path);
            if (ShouldIgnore(entry.Path) || existingPaths.Contains(key))
                continue;

            var rule = MatchOrderedRules(entry.Path, entry.IsDirectory, orderedRules, orderedMatchers);
            if (rule is null || rule.IsExclude || string.IsNullOrWhiteSpace(rule.TargetFenceTitle))
                continue;

            var targetTitle = rule.TargetFenceTitle.Trim();
            if (fencesByTitle.TryGetValue(targetTitle, out var targetFence))
            {
                var item = new FenceItemModel { Path = entry.Path };
                targetFence.Items.Add(item);
                if (targetFence.Tabs is { Count: > 0 }
                    && targetFence.ActiveTabIndex >= 0
                    && targetFence.ActiveTabIndex < targetFence.Tabs.Count
                    && targetFence.Tabs[targetFence.ActiveTabIndex].Kind == FenceKind.Virtual
                    && string.Equals(targetFence.Tabs[targetFence.ActiveTabIndex].Title?.Trim(), targetTitle, StringComparison.OrdinalIgnoreCase))
                {
                    targetFence.Tabs[targetFence.ActiveTabIndex].Items.Add(new FenceItemModel { Path = entry.Path });
                }
                existingPaths.Add(key);
                addedItems.Add(new OrganizeAssignment(targetFence, item));
                continue;
            }

            if (tabTargetsByTitle.TryGetValue(targetTitle, out var tabTarget))
            {
                var item = new FenceItemModel { Path = entry.Path };
                tabTarget.Tab.Items.Add(item);
                existingPaths.Add(key);
                addedItems.Add(new OrganizeAssignment(tabTarget.Fence, item));
                continue;
            }

            targetFence = CreatePositionedFence(targetTitle, config.Fences, workAreaWidth, workAreaHeight, config.ActivePageIndex, workAreaLeft, workAreaTop);
            config.Fences.Add(targetFence);
            fencesByTitle[targetTitle] = targetFence;
            createdFences.Add(targetFence);

            var newItem = new FenceItemModel { Path = entry.Path };
            targetFence.Items.Add(newItem);
            existingPaths.Add(key);
            addedItems.Add(new OrganizeAssignment(targetFence, newItem));
        }

        return new OrganizeResult(createdFences, addedItems);
    }

    private static FenceModel CreatePositionedFence(
        string title,
        IReadOnlyList<FenceModel> existing,
        double workAreaWidth,
        double workAreaHeight,
        int pageIndex,
        double workAreaLeft,
        double workAreaTop)
    {
        const double width = 336;
        const double height = 252;
        const double margin = 48;
        const double gap = 24;

        var cols = Math.Max(1, (int)((workAreaWidth - margin * 2 + gap) / (width + gap)));
        var index = existing.Count;
        var col = index % cols;
        var row = index / cols;

        var x = workAreaLeft + margin + col * (width + gap);
        var y = workAreaTop + margin + row * (height + gap);
        if (y + height > workAreaTop + workAreaHeight)
            y = workAreaTop + margin + (index % 4) * 48;

        var (bg, header, text, border) = ThemeService.GetDefaultFenceAppearance();
        return new FenceModel
        {
            Title = title,
            Kind = FenceKind.Virtual,
            PageIndex = Math.Max(0, pageIndex),
            X = x,
            Y = y,
            Width = width,
            Height = height,
            ExpandedHeight = height,
            BackgroundHex = bg,
            HeaderHex = header,
            TextHex = text,
            BorderHex = border,
            Opacity = 0.78,
            EnableBlur = true
        };
    }
}
