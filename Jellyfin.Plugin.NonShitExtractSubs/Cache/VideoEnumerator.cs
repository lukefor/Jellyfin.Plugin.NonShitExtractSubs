using System;
using System.Collections.Generic;
using System.Threading;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;

namespace Jellyfin.Plugin.NonShitExtractSubs.Cache;

/// <summary>
/// Pages through library videos that have subtitle streams.
/// </summary>
public sealed class VideoEnumerator
{
    private const int PageSize = 500;
    private static readonly BaseItemKind[] _itemTypes = [BaseItemKind.Movie, BaseItemKind.Episode, BaseItemKind.Video, BaseItemKind.MusicVideo];

    private readonly ILibraryManager _libraryManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="VideoEnumerator"/> class.
    /// </summary>
    /// <param name="libraryManager">The library manager.</param>
    public VideoEnumerator(ILibraryManager libraryManager)
    {
        _libraryManager = libraryManager;
    }

    /// <summary>
    /// Enumerates distinct local file media sources (alternate versions included) of videos with subtitles.
    /// </summary>
    /// <param name="addedSince">Only include items added (DateCreated) at or after this time, or null for all.</param>
    /// <param name="progress">Receives progress as a fraction between 0 and 1.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The video and media source pairs.</returns>
    public IEnumerable<(BaseItem Item, MediaSourceInfo MediaSource)> GetMediaSources(DateTime? addedSince, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var query = new InternalItemsQuery
        {
            MediaTypes = [MediaType.Video],
            IncludeItemTypes = _itemTypes,
            IsVirtualItem = false,
            HasSubtitles = true,
            Recursive = true,
            IncludeOwnedItems = true,
            SourceTypes = [SourceType.Library],
            MinDateCreated = addedSince,
            DtoOptions = new DtoOptions(false) { EnableImages = false },
            OrderBy = [(ItemSortBy.DateCreated, SortOrder.Descending), (ItemSortBy.SortName, SortOrder.Ascending)],
        };

        var total = _libraryManager.GetCount(query);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var done = 0;

        for (var start = 0; start < total; start += PageSize)
        {
            query.StartIndex = start;
            query.Limit = PageSize;

            foreach (var item in _libraryManager.GetItemList(query))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (item is Video { VideoType: VideoType.VideoFile })
                {
                    foreach (var mediaSource in item.GetMediaSources(false))
                    {
                        if (mediaSource.Protocol == MediaProtocol.File && seen.Add(mediaSource.Id))
                        {
                            yield return (item, mediaSource);
                        }
                    }
                }

                done++;
                progress?.Report((double)done / total);
            }
        }

        progress?.Report(1);
    }
}
