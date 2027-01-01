using System.Globalization;
using Fish.Precursor.Promoter.Models;

namespace Fish.Precursor.Promoter.Services;

public static class PromoterUriValidator
{
    public static bool IsAllowedUri(string? rawUrl, bool allowLoopbackHttp, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(rawUrl))
            return false;

        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var parsed))
            return false;

        if (parsed.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            uri = parsed;
            return true;
        }

        if (allowLoopbackHttp
            && parsed.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && parsed.IsLoopback)
        {
            uri = parsed;
            return true;
        }

        return false;
    }

    public static bool IsValidSha256Hex(string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash))
            return false;

        var trimmed = hash.Trim();
        if (trimmed.Length != 64)
            return false;

        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiHexDigit(ch))
                return false;
        }

        return true;
    }

    public static string SanitizeFileName(string? rawName, string fallback = "asset.bin")
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return fallback;

        var leaf = Path.GetFileName(rawName.Trim());
        if (string.IsNullOrWhiteSpace(leaf) || leaf is "." or "..")
            return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var chars = leaf.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray();
        var cleaned = new string(chars).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }
}

public static class PromoterLocalizer
{
    public static string Resolve(string? defaultText, IReadOnlyDictionary<string, string>? i18n, string? locale = null)
    {
        var fallback = defaultText?.Trim() ?? string.Empty;
        if (i18n is null || i18n.Count == 0)
            return fallback;

        var effectiveLocale = string.IsNullOrWhiteSpace(locale)
            ? CultureInfo.CurrentUICulture.Name
            : locale.Trim();

        if (!string.IsNullOrWhiteSpace(effectiveLocale))
        {
            if (TryGetIgnoreCase(i18n, effectiveLocale, out var exact) && !string.IsNullOrWhiteSpace(exact))
                return exact.Trim();

            var dashIndex = effectiveLocale.IndexOf('-');
            if (dashIndex > 0)
            {
                var neutral = effectiveLocale[..dashIndex];
                if (TryGetIgnoreCase(i18n, neutral, out var langMatch) && !string.IsNullOrWhiteSpace(langMatch))
                    return langMatch.Trim();
            }

            // Handle zh-CN / zh-SG -> zh-Hans and zh-TW / zh-HK -> zh-Hant convenience aliases
            if (effectiveLocale.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
                || effectiveLocale.Equals("zh-SG", StringComparison.OrdinalIgnoreCase))
            {
                if (TryGetIgnoreCase(i18n, "zh-Hans", out var hans) && !string.IsNullOrWhiteSpace(hans))
                    return hans.Trim();
            }
            else if (effectiveLocale.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
                     || effectiveLocale.Equals("zh-HK", StringComparison.OrdinalIgnoreCase))
            {
                if (TryGetIgnoreCase(i18n, "zh-Hant", out var hant) && !string.IsNullOrWhiteSpace(hant))
                    return hant.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(fallback))
            return fallback;

        if (TryGetIgnoreCase(i18n, "en", out var enFallback) && !string.IsNullOrWhiteSpace(enFallback))
            return enFallback.Trim();

        foreach (var value in i18n.Values)
        {
            if (!string.IsNullOrWhiteSpace(value))
                return value.Trim();
        }

        return string.Empty;
    }

    private static bool TryGetIgnoreCase(IReadOnlyDictionary<string, string> dict, string key, out string? value)
    {
        if (dict.TryGetValue(key, out value))
            return true;

        foreach (var kv in dict)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                value = kv.Value;
                return true;
            }
        }

        value = null;
        return false;
    }
}

internal readonly record struct PromoterBuildTrain(int Major, string Minor, int Build, string Suffix)
    : IComparable<PromoterBuildTrain>
{
    public static bool TryParse(string? raw, out PromoterBuildTrain parsed)
    {
        parsed = default;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var s = raw.Trim();
        var i = 0;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
            i++;
        if (i == 0 || !int.TryParse(s[..i], NumberStyles.None, CultureInfo.InvariantCulture, out var major))
            return false;

        var minorStart = i;
        while (i < s.Length && char.IsAsciiLetter(s[i]))
            i++;
        if (i == minorStart)
            return false;
        var minor = s[minorStart..i].ToUpperInvariant();

        var buildStart = i;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
            i++;
        if (i == buildStart || !int.TryParse(s[buildStart..i], NumberStyles.None, CultureInfo.InvariantCulture, out var build))
            return false;

        var suffix = string.Empty;
        if (i < s.Length)
        {
            if (i != s.Length - 1 || !char.IsAsciiLetter(s[i]))
                return false;
            suffix = char.ToLowerInvariant(s[i]).ToString();
        }

        parsed = new PromoterBuildTrain(major, minor, build, suffix);
        return true;
    }

    public int CompareTo(PromoterBuildTrain other)
    {
        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0) return cmp;
        cmp = Minor.Length.CompareTo(other.Minor.Length);
        if (cmp != 0) return cmp;
        cmp = StringComparer.Ordinal.Compare(Minor, other.Minor);
        if (cmp != 0) return cmp;
        cmp = Build.CompareTo(other.Build);
        if (cmp != 0) return cmp;
        return StringComparer.Ordinal.Compare(Suffix, other.Suffix);
    }
}

public static class PromoterRuleEvaluator
{
    public static Version NormalizeVersion(Version version)
        => new(
            Math.Max(0, version.Major),
            Math.Max(0, version.Minor),
            Math.Max(0, version.Build),
            Math.Max(0, version.Revision));

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
            trimmed = trimmed[1..];

        var suffixIndex = trimmed.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
            trimmed = trimmed[..suffixIndex];

        if (!Version.TryParse(trimmed, out var parsed))
            return false;

        version = NormalizeVersion(parsed);
        return true;
    }

    public static bool Matches(PromoterContentItem item, PromoterClientContext context)
    {
        if (item is null || !item.Enabled || string.IsNullOrWhiteSpace(item.Id))
            return false;

        var now = context.EffectiveNowUtc;
        if (item.StartsAtUtc is { } startsAt && now < startsAt)
            return false;
        if (item.EndsAtUtc is { } endsAt && now > endsAt)
            return false;

        var currentVer = NormalizeVersion(context.AppVersion);
        if (!string.IsNullOrWhiteSpace(item.MinAppVersion))
        {
            if (!TryParseVersion(item.MinAppVersion, out var minVer) || currentVer < minVer)
                return false;
        }
        if (!string.IsNullOrWhiteSpace(item.MaxAppVersion))
        {
            if (!TryParseVersion(item.MaxAppVersion, out var maxVer) || currentVer > maxVer)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(item.MinBuildVersion) || !string.IsNullOrWhiteSpace(item.MaxBuildVersion))
        {
            if (!PromoterBuildTrain.TryParse(context.BuildVersion, out var currentBuild))
                return false;

            if (!string.IsNullOrWhiteSpace(item.MinBuildVersion))
            {
                if (!PromoterBuildTrain.TryParse(item.MinBuildVersion, out var minBuild) || currentBuild.CompareTo(minBuild) < 0)
                    return false;
            }
            if (!string.IsNullOrWhiteSpace(item.MaxBuildVersion))
            {
                if (!PromoterBuildTrain.TryParse(item.MaxBuildVersion, out var maxBuild) || currentBuild.CompareTo(maxBuild) > 0)
                    return false;
            }
        }

        if (item.Locales is { Count: > 0 } locales && !MatchesLocale(locales, context.Locale))
            return false;

        if (item.Channels is { Count: > 0 } channels && !MatchesChannel(channels, context.Channel))
            return false;

        return true;
    }

    public static bool MatchesLocale(IReadOnlyCollection<string> allowedLocales, string? clientLocale)
    {
        if (allowedLocales.Count == 0)
            return true;

        var effective = string.IsNullOrWhiteSpace(clientLocale)
            ? CultureInfo.CurrentUICulture.Name
            : clientLocale.Trim();

        foreach (var raw in allowedLocales)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var candidate = raw.Trim();
            if (candidate == "*" || candidate.Equals("all", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(candidate, effective, StringComparison.OrdinalIgnoreCase))
                return true;

            if (effective.StartsWith(candidate + "-", StringComparison.OrdinalIgnoreCase))
                return true;

            if (candidate.Equals("zh-Hans", StringComparison.OrdinalIgnoreCase)
                && (effective.Equals("zh-CN", StringComparison.OrdinalIgnoreCase)
                    || effective.Equals("zh-SG", StringComparison.OrdinalIgnoreCase)))
                return true;

            if (candidate.Equals("zh-Hant", StringComparison.OrdinalIgnoreCase)
                && (effective.Equals("zh-TW", StringComparison.OrdinalIgnoreCase)
                    || effective.Equals("zh-HK", StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return false;
    }

    public static bool MatchesChannel(IReadOnlyCollection<string> allowedChannels, string? clientChannel)
    {
        if (allowedChannels.Count == 0)
            return true;

        var effective = string.IsNullOrWhiteSpace(clientChannel) ? "stable" : clientChannel.Trim();
        foreach (var raw in allowedChannels)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var candidate = raw.Trim();
            if (candidate == "*" || candidate.Equals("all", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(candidate, effective, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static bool ValidateManifest(PromoterManifest? manifest, out string? errorMessage)
    {
        if (manifest is null)
        {
            errorMessage = "Promoter manifest payload is empty.";
            return false;
        }

        if (manifest.SchemaVersion <= 0 || manifest.SchemaVersion > 10)
        {
            errorMessage = $"Unsupported promoter manifest schemaVersion: {manifest.SchemaVersion}.";
            return false;
        }

        errorMessage = null;
        return true;
    }
}
