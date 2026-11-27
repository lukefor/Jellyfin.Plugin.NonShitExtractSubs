using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.NonShitExtractSubs.Cache;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NonShitExtractSubs.Decorators;

/// <summary>
/// Wraps Jellyfin's <see cref="IExternalDataManager"/>.
/// </summary>
/// <remarks>
/// When a library scan notices that a video's modification time changed, MetadataService logs
/// "File changed, pruning extracted data" and calls <see cref="DeleteExternalItemDataAsync"/>, which wipes the
/// item's extracted subtitles, attachments, trickplay, chapter images, keyframes and media segments.
/// This decorator keeps the subtitles (and optionally everything else) instead.
/// Item removal goes through <see cref="DeleteExternalItemFiles"/> and is left untouched.
/// </remarks>
public sealed partial class PreservingExternalDataManager : IExternalDataManager
{
    private readonly IExternalDataManager _inner;
    private readonly SubtitleCache _cache;
    private readonly IPathManager _pathManager;
    private readonly ILogger<PreservingExternalDataManager> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="PreservingExternalDataManager"/> class.
    /// </summary>
    /// <param name="inner">Jellyfin's external data manager.</param>
    /// <param name="cache">The subtitle cache helper.</param>
    /// <param name="pathManager">The path manager.</param>
    /// <param name="logger">The logger.</param>
    public PreservingExternalDataManager(IExternalDataManager inner, SubtitleCache cache, IPathManager pathManager, ILogger<PreservingExternalDataManager> logger)
    {
        _inner = inner;
        _cache = cache;
        _pathManager = pathManager;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task DeleteExternalItemDataAsync(BaseItem item, CancellationToken cancellationToken)
    {
        var config = Plugin.Config;

        // Only intervene when the file still exists, i.e. it was modified rather than removed.
        if (item is not Video video || string.IsNullOrEmpty(item.Path) || !File.Exists(item.Path)
            || !(config.PreserveAllExtractedDataOnFileChange || config.PreserveSubtitlesOnFileChange))
        {
            await _inner.DeleteExternalItemDataAsync(item, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (config.PreserveAllExtractedDataOnFileChange)
        {
            _logger.LogInformation("File changed, keeping all extracted data: {Path}", item.Path);
            RenameChapterImages(video);
        }
        else
        {
            _logger.LogInformation("File changed, keeping extracted subtitles: {Path}", item.Path);
            using (_cache.KeepFolder(item.Id.ToString("N", CultureInfo.InvariantCulture)))
            {
                await _inner.DeleteExternalItemDataAsync(item, cancellationToken).ConfigureAwait(false);
            }
        }

        try
        {
            _cache.FixUp(item, config.ReExtractWhenFileSizeChanges);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Subtitle cache fix-up failed for {Path}", item.Path);
        }
    }

    /// <inheritdoc />
    public void DeleteExternalItemFiles(BaseItem item) => _inner.DeleteExternalItemFiles(item);

    /// <summary>
    /// Chapter image file names embed the item's DateModified ticks ("{ticks}_{position}.jpg"), and DateModified has
    /// already been bumped by the time we are called, so rename the existing images to the new ticks. Otherwise the
    /// chapter image extractor would not find them and would decode the video again.
    /// </summary>
    private void RenameChapterImages(Video video)
    {
        try
        {
            var folder = _pathManager.GetChapterImageFolderPath(video);
            if (!Directory.Exists(folder))
            {
                return;
            }

            var ticks = video.DateModified.Ticks.ToString(CultureInfo.InvariantCulture);
            var files = new DirectoryInfo(folder).EnumerateFiles("*.jpg")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();

            foreach (var file in files)
            {
                var match = ChapterImageRegex().Match(file.Name);
                if (!match.Success || match.Groups[1].Value == ticks)
                {
                    continue;
                }

                var target = Path.Combine(folder, ticks + "_" + match.Groups[2].Value + ".jpg");
                if (!File.Exists(target))
                {
                    file.MoveTo(target);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to rename chapter images for {Path}", video.Path);
        }
    }

    [GeneratedRegex(@"^(\d+)_(\d+)\.jpg$", RegexOptions.IgnoreCase)]
    private static partial Regex ChapterImageRegex();
}
