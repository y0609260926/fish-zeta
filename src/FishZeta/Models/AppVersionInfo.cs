using System.Reflection;
using System.Text.RegularExpressions;

namespace FishZeta.Models;

/// <summary>
/// Apple-style firmware build identifier, e.g. "26A102" or "26A102a":
/// &lt;MajorTrain:int&gt;&lt;MinorTrain:A-Z+&gt;&lt;BuildNumber:int&gt;[HotfixSuffix:a-z].
/// </summary>
public readonly partial record struct AppleBuildVersion : IComparable<AppleBuildVersion>
{
    public int MajorTrain { get; }
    public string MinorTrain { get; }
    public int BuildNumber { get; }
    public string Suffix { get; }

    public AppleBuildVersion(
        int majorTrain,
        string minorTrain,
        int buildNumber,
        string suffix = "")
    {
        MajorTrain = majorTrain;
        MinorTrain = (minorTrain ?? string.Empty).ToUpperInvariant();
        BuildNumber = buildNumber;
        Suffix = (suffix ?? string.Empty).ToLowerInvariant();
    }
    [GeneratedRegex(@"^(\d+)([A-Za-z]+)(\d+)([A-Za-z]?)$", RegexOptions.CultureInvariant)]
    private static partial Regex BuildPattern();

    public static bool TryParse(string? raw, out AppleBuildVersion result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var match = BuildPattern().Match(raw.Trim());
        if (!match.Success)
            return false;

        if (!int.TryParse(match.Groups[1].Value, out var major) || major < 0)
            return false;

        if (!int.TryParse(match.Groups[3].Value, out var build) || build < 0)
            return false;

        var minor = match.Groups[2].Value.ToUpperInvariant();
        var suffix = match.Groups[4].Value.ToLowerInvariant();
        result = new AppleBuildVersion(major, minor, build, suffix);
        return true;
    }

    public int CompareTo(AppleBuildVersion other)
    {
        var cmp = MajorTrain.CompareTo(other.MajorTrain);
        if (cmp != 0)
            return cmp;

        cmp = CompareTrainLetters(MinorTrain ?? string.Empty, other.MinorTrain ?? string.Empty);
        if (cmp != 0)
            return cmp;

        cmp = BuildNumber.CompareTo(other.BuildNumber);
        if (cmp != 0)
            return cmp;

        return string.Compare(Suffix ?? string.Empty, other.Suffix ?? string.Empty, StringComparison.Ordinal);
    }

    private static int CompareTrainLetters(string left, string right)
    {
        var lenCmp = left.Length.CompareTo(right.Length);
        return lenCmp != 0 ? lenCmp : string.Compare(left, right, StringComparison.Ordinal);
    }

    public static bool operator <(AppleBuildVersion left, AppleBuildVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(AppleBuildVersion left, AppleBuildVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(AppleBuildVersion left, AppleBuildVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(AppleBuildVersion left, AppleBuildVersion right) => left.CompareTo(right) >= 0;

    public override string ToString() => $"{MajorTrain}{MinorTrain}{BuildNumber}{Suffix}";
}

public sealed record AppVersionInfo(
    Version DisplayVersion,
    string? BuildVersion)
{
    public string DisplayText => DisplayVersion.ToString(3);

    public string FullDisplayText => !string.IsNullOrWhiteSpace(BuildVersion)
        ? $"{DisplayText} ({BuildVersion})"
        : DisplayText;

    public bool TryGetParsedBuild(out AppleBuildVersion build)
        => AppleBuildVersion.TryParse(BuildVersion, out build);

    public static AppVersionInfo FromAssembly(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetExecutingAssembly();
        var rawVer = asm.GetName().Version ?? new Version(1, 0, 0, 0);
        var normalized = new Version(
            Math.Max(0, rawVer.Major),
            Math.Max(0, rawVer.Minor),
            Math.Max(0, rawVer.Build),
            Math.Max(0, rawVer.Revision));

        string? build = null;
        foreach (var meta in asm.GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(meta.Key, "AppBuildVersion", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(meta.Value))
            {
                build = AppleBuildVersion.TryParse(meta.Value, out var parsed)
                    ? parsed.ToString()
                    : meta.Value.Trim();
                break;
            }
        }

        return new AppVersionInfo(normalized, build);
    }
}
