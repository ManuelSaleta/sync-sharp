using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Plex.Core.Http;
using Plex.Core.Http.Models;
using Sync.Sharp.Models.Options;

namespace Sync.Sharp.Services;

public sealed record PlannedMovieMove(
    string Title,
    int? Year,
    string SourcePath,
    string DestinationPath,
    IReadOnlyList<string> SidecarMoves,
    bool Executed);

public sealed record LibraryOrganizeResult(
    bool DryRun,
    string TargetRootPath,
    int ScannedMovies,
    int AlreadyOrganizedCount,
    int MissingOnDiskCount,
    IReadOnlyList<PlannedMovieMove> Moves);

public interface IPlexLibraryOrganizer
{
    Task<LibraryOrganizeResult> OrganizeMoviesAsync(
        bool dryRun = true,
        string? overrideLocalMoviesRoot = null,
        CancellationToken ct = default);
}

/// <summary>
/// Organizes loose video files in the Movies library directory into canonical <c>Title (Year)/</c> folders
/// using Plex Media Server's already-matched metadata via <see cref="IPlexClient"/>.
/// Preserves original scene filenames so Radarr retains resolution, source, and codec tags on import.
/// </summary>
public sealed partial class PlexLibraryOrganizer(
    IPlexClient plexClient,
    IOptions<StorageConfigOpts> storageOptions,
    ILogger<PlexLibraryOrganizer> logger,
    IRadarrClient? radarrClient = null) : IPlexLibraryOrganizer
{
    private static readonly string[] SubtitleExtensions = [".srt", ".ass", ".ssa", ".sub", ".idx", ".vtt"];
    private readonly StorageConfigOpts _storageOpts = storageOptions?.Value ?? new StorageConfigOpts();

    [GeneratedRegex(@"[\\/*?""<>|]+", RegexOptions.CultureInvariant)]
    private static partial Regex UnsafeFolderCharsRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.CultureInvariant)]
    private static partial Regex MultiSpaceRegex();

    public async Task<LibraryOrganizeResult> OrganizeMoviesAsync(
        bool dryRun = true,
        string? overrideLocalMoviesRoot = null,
        CancellationToken ct = default)
    {
        var targetRoot = Path.GetFullPath(
            !string.IsNullOrWhiteSpace(overrideLocalMoviesRoot)
                ? overrideLocalMoviesRoot
                : _storageOpts.LocalMoviesRoot);

        var plexPrefix = _storageOpts.PlexMoviesPrefix.TrimEnd('/', '\\');

        var sections = await plexClient.GetSectionsAsync(ct) ?? [];
        var movieSection = sections.FirstOrDefault(s =>
            string.Equals(s.Type, "movie", StringComparison.OrdinalIgnoreCase) ||
            s.Title.Contains("movie", StringComparison.OrdinalIgnoreCase));

        if (movieSection is null)
        {
            logger.LogWarning("PlexLibraryOrganizer could not find a Movies section on Plex server.");
            return new LibraryOrganizeResult(dryRun, targetRoot, 0, 0, 0, []);
        }

        var items = await plexClient.GetSectionItemsAsync(movieSection.Id, null, ct) ?? [];
        var moves = new List<PlannedMovieMove>();
        var alreadyOrganized = 0;
        var missingOnDisk = 0;

        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Title))
            {
                continue;
            }

            var folderName = BuildCanonicalFolderName(item.Title, item.Year);
            if (string.IsNullOrWhiteSpace(folderName))
            {
                continue;
            }

            var partFiles = item.Media?
                .SelectMany(m => m.Part ?? [])
                .Select(p => p.File)
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => f!)
                .Distinct(StringComparer.Ordinal)
                .ToList() ?? [];

            foreach (var plexFilePath in partFiles)
            {
                var localSourcePath = TranslatePlexPathToLocal(plexFilePath, plexPrefix, targetRoot);
                if (localSourcePath is null)
                {
                    continue;
                }

                var fullSourcePath = Path.GetFullPath(localSourcePath);
                if (!IsSubPathOf(fullSourcePath, targetRoot))
                {
                    logger.LogWarning("Skipping path '{Path}' outside target root '{Root}'.", fullSourcePath, targetRoot);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(fullSourcePath);
                if (string.IsNullOrWhiteSpace(parentDir))
                {
                    continue;
                }

                // If the file is already inside a dedicated subfolder (not loose directly in targetRoot), keep it untouched
                var normalizedParent = Path.GetFullPath(parentDir).TrimEnd(Path.DirectorySeparatorChar);
                var normalizedRoot = targetRoot.TrimEnd(Path.DirectorySeparatorChar);
                if (!string.Equals(normalizedParent, normalizedRoot, StringComparison.Ordinal))
                {
                    alreadyOrganized++;
                    continue;
                }

                if (!File.Exists(fullSourcePath))
                {
                    missingOnDisk++;
                    continue;
                }

                var destDir = Path.Combine(targetRoot, folderName);
                var fileName = Path.GetFileName(fullSourcePath);
                var destFilePath = Path.GetFullPath(Path.Combine(destDir, fileName));

                if (!IsSubPathOf(destFilePath, targetRoot))
                {
                    continue;
                }

                var sidecarSources = FindMatchingSidecars(fullSourcePath);
                var sidecarDescriptions = sidecarSources
                    .Select(s => $"{Path.GetFileName(s)} -> {folderName}/{Path.GetFileName(s)}")
                    .ToList();

                var executed = false;
                if (!dryRun)
                {
                    Directory.CreateDirectory(destDir);
                    if (!File.Exists(destFilePath))
                    {
                        File.Move(fullSourcePath, destFilePath);
                    }

                    foreach (var sidecar in sidecarSources)
                    {
                        var destSidecar = Path.Combine(destDir, Path.GetFileName(sidecar));
                        if (!File.Exists(destSidecar))
                        {
                            File.Move(sidecar, destSidecar);
                        }
                    }

                    executed = true;
                    logger.LogInformation("Organized movie '{Title}' ({Year}): '{Source}' -> '{Dest}'.", item.Title, item.Year, fullSourcePath, destFilePath);
                }

                moves.Add(new PlannedMovieMove(
                    Title: item.Title,
                    Year: item.Year,
                    SourcePath: fullSourcePath,
                    DestinationPath: destFilePath,
                    SidecarMoves: sidecarDescriptions,
                    Executed: executed));
            }
        }

        if (!dryRun && moves.Count > 0)
        {
            try
            {
                await plexClient.RefreshSectionAsync(movieSection.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Failed to trigger Plex refresh after organizing {Count} movie(s).", moves.Count);
            }

            if (radarrClient is { IsConfigured: true })
            {
                try
                {
                    await radarrClient.TriggerDownloadedMoviesScanAsync(null, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Failed to trigger Radarr scan after organizing {Count} movie(s).", moves.Count);
                }
            }
        }

        return new LibraryOrganizeResult(
            DryRun: dryRun,
            TargetRootPath: targetRoot,
            ScannedMovies: items.Count,
            AlreadyOrganizedCount: alreadyOrganized,
            MissingOnDiskCount: missingOnDisk,
            Moves: moves);
    }

    public static string BuildCanonicalFolderName(string title, int? year)
    {
        var sanitized = title.Trim()
            .Replace(":", " -", StringComparison.Ordinal);
        sanitized = UnsafeFolderCharsRegex().Replace(sanitized, "-");
        sanitized = MultiSpaceRegex().Replace(sanitized, " ").Trim(' ', '.');

        if (string.IsNullOrWhiteSpace(sanitized))
        {
            return string.Empty;
        }

        return year is > 0
            ? $"{sanitized} ({year})"
            : sanitized;
    }

    private static string? TranslatePlexPathToLocal(string plexPath, string plexPrefix, string localRoot)
    {
        var normalizedPlex = plexPath.Replace('\\', '/');
        var normalizedPrefix = plexPrefix.Replace('\\', '/').TrimEnd('/');

        if (normalizedPlex.StartsWith(normalizedPrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            var relative = normalizedPlex[(normalizedPrefix.Length + 1)..];
            return Path.Combine(localRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        }

        if (normalizedPlex.StartsWith(localRoot.Replace('\\', '/').TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase))
        {
            return plexPath;
        }

        return null;
    }

    private static List<string> FindMatchingSidecars(string videoFilePath)
    {
        var dir = Path.GetDirectoryName(videoFilePath);
        var stem = Path.GetFileNameWithoutExtension(videoFilePath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(stem) || !Directory.Exists(dir))
        {
            return [];
        }

        var matches = new List<string>();
        foreach (var candidate in Directory.EnumerateFiles(dir, $"{stem}*"))
        {
            if (string.Equals(candidate, videoFilePath, StringComparison.Ordinal))
            {
                continue;
            }

            var ext = Path.GetExtension(candidate);
            if (SubtitleExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                matches.Add(candidate);
            }
        }

        return matches;
    }

    private static bool IsSubPathOf(string candidatePath, string baseRoot)
    {
        var normalizedRoot = baseRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidatePath.StartsWith(normalizedRoot, StringComparison.Ordinal);
    }
}
