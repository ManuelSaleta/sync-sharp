using System.ComponentModel.DataAnnotations;

namespace Sync.Sharp.Models.Options;

/// <summary>
/// Local persistence and lock-file storage configuration.
/// </summary>
public sealed class StorageConfigOpts
{
    public const string SectionName = "Storage";

    /// <summary>
    /// File path for the exclusive process execution lock preventing concurrent sync runs.
    /// </summary>
    public string LockFile { get; set; } = string.Empty;

    /// <summary>
    /// Local file system path to the persistent JSON state database storing acquired release history.
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    public string StateFilePath { get; set; } = string.Empty;

    /// <summary>
    /// Container path prefix reported by Plex Media Server for the Movies library (e.g. <c>/media/Movies</c>).
    /// </summary>
    public string PlexMoviesPrefix { get; set; } = "/media/Movies";

    /// <summary>
    /// Local or mounted filesystem root corresponding to <see cref="PlexMoviesPrefix"/> for <c>PlexLibraryOrganizer</c>.
    /// </summary>
    public string LocalMoviesRoot { get; set; } = "/media-root/Movies";
}
