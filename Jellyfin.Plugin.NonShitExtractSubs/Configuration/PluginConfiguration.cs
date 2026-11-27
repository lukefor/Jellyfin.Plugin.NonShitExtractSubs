using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.NonShitExtractSubs.Configuration;

/// <summary>
/// Plugin configuration.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether a cached subtitle is considered stale when the source file's size
    /// differs from the size recorded when it was extracted. When false (default) a subtitle that has been extracted
    /// once for a path is never extracted again, whatever happens to the file.
    /// </summary>
    public bool ReExtractWhenFileSizeChanges { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the extracted subtitle cache survives Jellyfin's
    /// "File changed, pruning extracted data" step when a file's modification time changes.
    /// </summary>
    public bool PreserveSubtitlesOnFileChange { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether ALL extracted data (trickplay, chapter images, keyframes,
    /// media segments, attachments and subtitles) survives a modification time change.
    /// </summary>
    public bool PreserveAllExtractedDataOnFileChange { get; set; }

    /// <summary>
    /// Gets or sets how far back (in hours) the "recently added" task and the command page look.
    /// </summary>
    public int RecentHours { get; set; } = 24;

    /// <summary>
    /// Gets or sets the path mappings, one per line, in the form <c>/jellyfin/prefix =&gt; /remote/prefix</c>.
    /// </summary>
    public string PathMappings { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the directory on the remote server the generated ffmpeg commands write into.
    /// Its contents are later copied into Jellyfin's subtitle cache directory as-is.
    /// </summary>
    public string RemoteOutputDirectory { get; set; } = "jellyfin-subtitles";

    /// <summary>
    /// Gets or sets the ffmpeg executable used in the generated commands.
    /// </summary>
    public string FfmpegCommand { get; set; } = "ffmpeg";
}
