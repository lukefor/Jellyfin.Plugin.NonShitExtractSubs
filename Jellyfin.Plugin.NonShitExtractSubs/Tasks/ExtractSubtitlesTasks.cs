using System;
using System.Collections.Generic;
using Jellyfin.Plugin.NonShitExtractSubs.Cache;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NonShitExtractSubs.Tasks;

/// <summary>
/// Extracts subtitles for the whole library.
/// </summary>
public class ExtractSubtitlesTask : ExtractSubtitlesTaskBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ExtractSubtitlesTask"/> class.
    /// </summary>
    /// <param name="videos">The video enumerator.</param>
    /// <param name="cache">The subtitle cache helper.</param>
    /// <param name="subtitleEncoder">The subtitle encoder.</param>
    /// <param name="logger">The logger.</param>
    public ExtractSubtitlesTask(VideoEnumerator videos, SubtitleCache cache, ISubtitleEncoder subtitleEncoder, ILogger<ExtractSubtitlesTask> logger)
        : base(videos, cache, subtitleEncoder, logger)
    {
    }

    /// <inheritdoc />
    public override string Name => "Extract Subtitles";

    /// <inheritdoc />
    public override string Key => "NonShitExtractSubsAll";

    /// <inheritdoc />
    public override string Description => "Extracts embedded subtitles that have never been extracted. Never re-extracts because a file's modification time changed.";

    /// <inheritdoc />
    protected override DateTime? AddedSince => null;

    /// <inheritdoc />
    public override IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
}

/// <summary>
/// Extracts subtitles for items added recently.
/// </summary>
public class ExtractRecentSubtitlesTask : ExtractSubtitlesTaskBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ExtractRecentSubtitlesTask"/> class.
    /// </summary>
    /// <param name="videos">The video enumerator.</param>
    /// <param name="cache">The subtitle cache helper.</param>
    /// <param name="subtitleEncoder">The subtitle encoder.</param>
    /// <param name="logger">The logger.</param>
    public ExtractRecentSubtitlesTask(VideoEnumerator videos, SubtitleCache cache, ISubtitleEncoder subtitleEncoder, ILogger<ExtractRecentSubtitlesTask> logger)
        : base(videos, cache, subtitleEncoder, logger)
    {
    }

    /// <inheritdoc />
    public override string Name => "Extract Subtitles (Recently Added)";

    /// <inheritdoc />
    public override string Key => "NonShitExtractSubsRecent";

    /// <inheritdoc />
    public override string Description => "Same as Extract Subtitles, limited to items added in the last 24 hours (configurable in the plugin settings).";

    /// <inheritdoc />
    protected override DateTime? AddedSince => DateTime.UtcNow.AddHours(-Math.Max(1, Plugin.Config.RecentHours));

    /// <inheritdoc />
    public override IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
    [
        new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(24).Ticks }
    ];
}

/// <summary>
/// Writes .meta sidecars for existing cached subtitles (including ones copied in by hand) without running ffmpeg.
/// </summary>
public class RegisterSubtitleCacheTask : ExtractSubtitlesTaskBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RegisterSubtitleCacheTask"/> class.
    /// </summary>
    /// <param name="videos">The video enumerator.</param>
    /// <param name="cache">The subtitle cache helper.</param>
    /// <param name="subtitleEncoder">The subtitle encoder.</param>
    /// <param name="logger">The logger.</param>
    public RegisterSubtitleCacheTask(VideoEnumerator videos, SubtitleCache cache, ISubtitleEncoder subtitleEncoder, ILogger<RegisterSubtitleCacheTask> logger)
        : base(videos, cache, subtitleEncoder, logger)
    {
    }

    /// <inheritdoc />
    public override string Name => "Register Existing Subtitle Cache";

    /// <inheritdoc />
    public override string Key => "NonShitExtractSubsRegister";

    /// <inheritdoc />
    public override string Description => "Marks every cached subtitle (including ones copied in from a remote server) as up to date so Jellyfin never re-extracts it. Does not run ffmpeg.";

    /// <inheritdoc />
    protected override DateTime? AddedSince => null;

    /// <inheritdoc />
    protected override bool FixUpOnly => true;

    /// <inheritdoc />
    public override IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];
}
