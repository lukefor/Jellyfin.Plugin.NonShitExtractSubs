using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.NonShitExtractSubs.Cache;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NonShitExtractSubs.Decorators;

/// <summary>
/// Wraps Jellyfin's <see cref="ISubtitleEncoder"/> so that, before core gets a chance to look at the subtitle cache
/// (playback, burn-in, subtitle API), the cache's .meta sidecars are brought up to date. Core then sees existing
/// subtitles as fresh and never re-extracts them because a file's modification time changed.
/// </summary>
public sealed class FixUpSubtitleEncoder : ISubtitleEncoder, IDisposable
{
    private readonly ISubtitleEncoder _inner;
    private readonly SubtitleCache _cache;
    private readonly ILogger<FixUpSubtitleEncoder> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="FixUpSubtitleEncoder"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's subtitle encoder.</param>
    /// <param name="cache">The subtitle cache helper.</param>
    /// <param name="logger">The logger.</param>
    public FixUpSubtitleEncoder(ISubtitleEncoder inner, SubtitleCache cache, ILogger<FixUpSubtitleEncoder> logger)
    {
        _inner = inner;
        _cache = cache;
        _logger = logger;
    }

    /// <inheritdoc />
    public Task<Stream> GetSubtitles(BaseItem item, string mediaSourceId, int subtitleStreamIndex, string outputFormat, long startTimeTicks, long endTimeTicks, bool preserveOriginalTimestamps, CancellationToken cancellationToken)
    {
        try
        {
            var mediaSource = item?.GetMediaSources(false).FirstOrDefault(m => string.Equals(m.Id, mediaSourceId, StringComparison.OrdinalIgnoreCase));
            if (mediaSource is not null)
            {
                FixUp(mediaSource);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Subtitle cache fix-up failed for {Item}", item?.Path);
        }

        return _inner.GetSubtitles(item, mediaSourceId, subtitleStreamIndex, outputFormat, startTimeTicks, endTimeTicks, preserveOriginalTimestamps, cancellationToken);
    }

    /// <inheritdoc />
    public Task<string> GetSubtitleFileCharacterSet(MediaStream subtitleStream, string language, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
        => _inner.GetSubtitleFileCharacterSet(subtitleStream, language, mediaSource, cancellationToken);

    /// <inheritdoc />
    public Task<string> GetSubtitleFilePath(MediaStream subtitleStream, MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        FixUp(mediaSource);
        return _inner.GetSubtitleFilePath(subtitleStream, mediaSource, cancellationToken);
    }

    /// <inheritdoc />
    public Task ExtractAllExtractableSubtitles(MediaSourceInfo mediaSource, CancellationToken cancellationToken)
    {
        FixUp(mediaSource);
        return _inner.ExtractAllExtractableSubtitles(mediaSource, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose() => (_inner as IDisposable)?.Dispose();

    private void FixUp(MediaSourceInfo? mediaSource)
    {
        if (mediaSource is null)
        {
            return;
        }

        try
        {
            _cache.FixUp(mediaSource, Plugin.Config.ReExtractWhenFileSizeChanges);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Subtitle cache fix-up failed for {Path}", mediaSource.Path);
        }
    }
}
