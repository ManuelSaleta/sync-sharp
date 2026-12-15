using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Sync.Sharp.Models;
using Sync.Sharp.Models.Options;

namespace Sync.Sharp.Services;

/// <summary>
/// Filters and scores candidate Prowlarr releases against category rules and quality/codec tiers.
/// </summary>
public interface IReleaseScorer
{
    ProwlarrRelease? SelectBestRelease(IReadOnlyList<ProwlarrRelease> releases, CategoryFilterConfigOpts filter, int minSeeders);
    int GetSeasonPackScore(string title, bool preferSeasonPacks);
    int GetQualityScore(string title, bool preferHevc = true) => 0;
}

public sealed partial class ReleaseScorer : IReleaseScorer
{
    private static readonly ConcurrentDictionary<string, Regex> RegexCache = new(StringComparer.Ordinal);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    [GeneratedRegex(
        @"\b(S\d{1,2}\s*E\d{1,3}|\d{1,2}x\d{1,3}|E(pisode)?\s*\d{1,3})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex SoloEpisodeRegex();

    [GeneratedRegex(
        @"\b(Season\s*\d+|Seasons|Complete|S\d{1,2}(?!\s*E\d+)|S\d{1,2}\s*-\s*S?\d{1,2})\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000)]
    private static partial Regex SeasonPackRegex();

    [GeneratedRegex(@"\b(2160p|4K|UHD)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Res2160Regex();

    [GeneratedRegex(@"\b1080p\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Res1080Regex();

    [GeneratedRegex(@"\b720p\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex Res720Regex();

    [GeneratedRegex(@"\b(Blu[-.]?Ray|BDRip|BDMux)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SourceBluRayRegex();

    [GeneratedRegex(@"\b(WEB[-.]?DL|WEBDL)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SourceWebDlRegex();

    [GeneratedRegex(@"\bWEBRip\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SourceWebRipRegex();

    [GeneratedRegex(@"\b(BRRip|HDRip|DVDRip|HDTV)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SourceLowRipRegex();

    [GeneratedRegex(@"\b(x265|HEVC|H\.?265)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex HevcCodecRegex();

    [GeneratedRegex(@"\b(YIFY|YTS|CAM|HDCAM|TELESYNC|LQ)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex LowQualityGroupRegex();

    public ProwlarrRelease? SelectBestRelease(
        IReadOnlyList<ProwlarrRelease> releases,
        CategoryFilterConfigOpts filter,
        int minSeeders)
    {
        var minBytes = filter.MinSizeMb * 1024L * 1024L;
        var maxBytes = filter.MaxSizeMb * 1024L * 1024L;

        var allowedRegexes = filter.AllowedPatterns.Select(GetOrCompileRegex).ToArray();
        var blockedRegexes = filter.BlockedPatterns.Select(GetOrCompileRegex).ToArray();

        return releases
            .Where(r => !string.IsNullOrWhiteSpace(r.GetBestDownloadUri()))
            .Where(r => (r.Seeders ?? 0) >= minSeeders)
            .Where(r => r.Size >= minBytes && r.Size <= maxBytes)
            .Where(r => allowedRegexes.Length == 0 || allowedRegexes.Any(rx => rx.IsMatch(r.Title)))
            .Where(r => !blockedRegexes.Any(rx => rx.IsMatch(r.Title)))
            .OrderByDescending(r => GetSeasonPackScore(r.Title, filter.PreferSeasonPacks))
            .ThenByDescending(r => GetQualityScore(r.Title, filter.PreferHevc))
            .ThenByDescending(r => r.Seeders ?? 0)
            .FirstOrDefault();
    }

    public int GetSeasonPackScore(string title, bool preferSeasonPacks)
    {
        if (!preferSeasonPacks) return 0;
        var isSolo = SoloEpisodeRegex().IsMatch(title);
        var isSeason = SeasonPackRegex().IsMatch(title) && !isSolo;
        if (isSeason) return 2;
        if (!isSolo) return 1;
        return 0;
    }

    public int GetQualityScore(string title, bool preferHevc = true) =>
        ComputeTitleQualityScore(title, preferHevc);

    public static int ComputeTitleQualityScore(string? title, bool preferHevc = true)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return 0;
        }

        var score = 0;

        if (Res2160Regex().IsMatch(title))
        {
            score += 300;
        }
        else if (Res1080Regex().IsMatch(title))
        {
            score += 200;
        }
        else if (Res720Regex().IsMatch(title))
        {
            score += 100;
        }

        if (SourceBluRayRegex().IsMatch(title))
        {
            score += 40;
        }
        else if (SourceWebDlRegex().IsMatch(title))
        {
            score += 30;
        }
        else if (SourceWebRipRegex().IsMatch(title))
        {
            score += 20;
        }
        else if (SourceLowRipRegex().IsMatch(title))
        {
            score += 10;
        }

        if (preferHevc && HevcCodecRegex().IsMatch(title))
        {
            score += 25;
        }

        if (LowQualityGroupRegex().IsMatch(title))
        {
            score -= 150;
        }

        return score;
    }

    public static int ScoreExistingRadarrFile(RadarrMovieFile? movieFile, bool preferHevc = true)
    {
        if (movieFile is null)
        {
            return 0;
        }

        var q = movieFile.Quality?.Quality;
        var score = 0;

        var resolution = q?.Resolution ?? 0;
        if (resolution >= 2160)
        {
            score += 300;
        }
        else if (resolution >= 1080)
        {
            score += 200;
        }
        else if (resolution >= 720)
        {
            score += 100;
        }
        else if (!string.IsNullOrWhiteSpace(movieFile.RelativePath))
        {
            return ComputeTitleQualityScore(movieFile.RelativePath, preferHevc);
        }

        var source = $"{q?.Source} {q?.Name}";
        if (source.Contains("bluray", StringComparison.OrdinalIgnoreCase))
        {
            score += 40;
        }
        else if (source.Contains("webdl", StringComparison.OrdinalIgnoreCase) ||
                 source.Contains("web-dl", StringComparison.OrdinalIgnoreCase))
        {
            score += 30;
        }
        else if (source.Contains("webrip", StringComparison.OrdinalIgnoreCase))
        {
            score += 20;
        }
        else if (source.Contains("brrip", StringComparison.OrdinalIgnoreCase) ||
                 source.Contains("hdtv", StringComparison.OrdinalIgnoreCase) ||
                 source.Contains("dvd", StringComparison.OrdinalIgnoreCase))
        {
            score += 10;
        }

        var codec = $"{movieFile.MediaInfo?.VideoCodec} {movieFile.RelativePath}";
        if (preferHevc && HevcCodecRegex().IsMatch(codec))
        {
            score += 25;
        }

        if (!string.IsNullOrWhiteSpace(movieFile.RelativePath) &&
            LowQualityGroupRegex().IsMatch(movieFile.RelativePath))
        {
            score -= 150;
        }

        return score;
    }

    public static string FormatExistingRadarrQuality(RadarrMovieFile? movieFile)
    {
        if (movieFile is null)
        {
            return "Unknown";
        }

        var qName = movieFile.Quality?.Quality?.Name;
        var codec = movieFile.MediaInfo?.VideoCodec;
        var isYify = !string.IsNullOrWhiteSpace(movieFile.RelativePath) &&
                     LowQualityGroupRegex().IsMatch(movieFile.RelativePath);

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(qName))
        {
            parts.Add(qName.Trim());
        }
        else if (movieFile.Quality?.Quality?.Resolution is > 0 and var res)
        {
            parts.Add($"{res}p");
        }

        if (!string.IsNullOrWhiteSpace(codec))
        {
            parts.Add(codec.Trim());
        }

        if (isYify)
        {
            parts.Add("YIFY/LQ");
        }

        return parts.Count > 0
            ? string.Join(' ', parts)
            : (!string.IsNullOrWhiteSpace(movieFile.RelativePath) ? Path.GetFileName(movieFile.RelativePath) : "Existing File");
    }

    private static Regex GetOrCompileRegex(string pattern) =>
        RegexCache.GetOrAdd(
            pattern,
            static p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout));
}
