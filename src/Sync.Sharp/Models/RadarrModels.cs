using System.Text.Json.Serialization;

namespace Sync.Sharp.Models;

/// <summary>
/// Represents a movie entry returned by Radarr v3 API (<c>/api/v3/movie</c> or <c>/api/v3/wanted/cutoff</c>).
/// Explicit <see cref="JsonPropertyNameAttribute"/> annotations ensure camelCase API keys
/// deserialize cleanly under Sync.Sharp's global snake_case naming policy.
/// </summary>
public sealed record RadarrMovie(
    int Id,
    string Title,
    [property: JsonPropertyName("originalTitle")] string? OriginalTitle = null,
    int Year = 0,
    [property: JsonPropertyName("tmdbId")] int TmdbId = 0,
    [property: JsonPropertyName("imdbId")] string? ImdbId = null,
    [property: JsonPropertyName("hasFile")] bool HasFile = false,
    bool Monitored = false,
    [property: JsonPropertyName("isAvailable")] bool IsAvailable = false,
    string? Path = null,
    [property: JsonPropertyName("folderName")] string? FolderName = null,
    string? Status = null,
    [property: JsonPropertyName("movieFile")] RadarrMovieFile? MovieFile = null
);

public sealed record RadarrQualityItem(
    int Id = 0,
    string? Name = null,
    string? Source = null,
    int Resolution = 0
);

public sealed record RadarrQualityEnvelope(
    [property: JsonPropertyName("quality")] RadarrQualityItem? Quality = null
);

public sealed record RadarrMediaInfo(
    [property: JsonPropertyName("videoCodec")] string? VideoCodec = null
);

public sealed record RadarrMovieFile(
    int Id,
    [property: JsonPropertyName("relativePath")] string? RelativePath = null,
    long Size = 0,
    [property: JsonPropertyName("quality")] RadarrQualityEnvelope? Quality = null,
    [property: JsonPropertyName("mediaInfo")] RadarrMediaInfo? MediaInfo = null
);

public sealed record RadarrWantedResponse(
    int Page = 1,
    [property: JsonPropertyName("pageSize")] int PageSize = 50,
    [property: JsonPropertyName("totalRecords")] int TotalRecords = 0,
    IReadOnlyList<RadarrMovie>? Records = null
);

public sealed record RadarrCommandRequest(
    string Name,
    string? Path = null
);
