using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.NonShitExtractSubs.Cache;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NonShitExtractSubs.Tasks;

/// <summary>
/// Shared implementation of the extraction tasks.
/// </summary>
public abstract class ExtractSubtitlesTaskBase : IScheduledTask
{
    private readonly VideoEnumerator _videos;
    private readonly SubtitleCache _cache;
    private readonly ISubtitleEncoder _subtitleEncoder;
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExtractSubtitlesTaskBase"/> class.
    /// </summary>
    /// <param name="videos">The video enumerator.</param>
    /// <param name="cache">The subtitle cache helper.</param>
    /// <param name="subtitleEncoder">The subtitle encoder.</param>
    /// <param name="logger">The logger.</param>
    protected ExtractSubtitlesTaskBase(VideoEnumerator videos, SubtitleCache cache, ISubtitleEncoder subtitleEncoder, ILogger logger)
    {
        _videos = videos;
        _cache = cache;
        _subtitleEncoder = subtitleEncoder;
        _logger = logger;
    }

    /// <inheritdoc />
    public abstract string Name { get; }

    /// <inheritdoc />
    public abstract string Key { get; }

    /// <inheritdoc />
    public abstract string Description { get; }

    /// <inheritdoc />
    public string Category => "Non-Shit Extract Subs";

    /// <summary>
    /// Gets the earliest DateCreated to include, or null for the whole library.
    /// </summary>
    protected abstract DateTime? AddedSince { get; }

    /// <summary>
    /// Gets a value indicating whether to only fix up existing caches and never run ffmpeg.
    /// </summary>
    protected virtual bool FixUpOnly => false;

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var compareSize = Plugin.Config.ReExtractWhenFileSizeChanges;
        var progressFraction = new Progress<double>(p => progress.Report(p * 100));
        int sources = 0, stamped = 0, extracted = 0, failed = 0;

        foreach (var (item, mediaSource) in _videos.GetMediaSources(AddedSince, progressFraction, cancellationToken))
        {
            sources++;
            var result = _cache.FixUp(mediaSource, compareSize);
            stamped += result.Stamped;

            if (FixUpOnly || result.NeedExtraction.Count == 0)
            {
                continue;
            }

            try
            {
                // Core only extracts streams it does not consider fresh, and FixUp has just made every existing
                // cache fresh, so this extracts exactly the missing streams in a single ffmpeg pass.
                await _subtitleEncoder.ExtractAllExtractableSubtitles(mediaSource, cancellationToken).ConfigureAwait(false);
                extracted += result.NeedExtraction.Count;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                failed++;
                _logger.LogError(ex, "Subtitle extraction failed for {Path}", item.Path);
            }
        }

        _logger.LogInformation(
            "{Task}: checked {Sources} media sources, fixed up {Stamped} cached subtitles, extracted {Extracted} streams, {Failed} failures",
            Name,
            sources,
            stamped,
            extracted,
            failed);
    }

    /// <inheritdoc />
    public abstract IEnumerable<TaskTriggerInfo> GetDefaultTriggers();
}
