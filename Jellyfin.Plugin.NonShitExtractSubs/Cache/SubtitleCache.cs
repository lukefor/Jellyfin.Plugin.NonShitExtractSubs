using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.NonShitExtractSubs.Cache;

/// <summary>
/// State of a single cached subtitle stream.
/// </summary>
public enum CacheState
{
    /// <summary>No usable cached file exists: the stream needs extracting.</summary>
    Missing,

    /// <summary>Cached file exists and its .meta sidecar matches the source file exactly.</summary>
    Fresh,

    /// <summary>Cached file exists, but the .meta sidecar is missing or records a different mtime (or size, when size checks are off).</summary>
    NeedsStamp,

    /// <summary>Cached file exists, but the source file's size changed and size checks are enabled.</summary>
    SizeChanged,

    /// <summary>Cached file exists but the source file cannot be seen (e.g. mount offline). Jellyfin treats this as fresh.</summary>
    SourceUnavailable,
}

/// <summary>
/// A subtitle stream that Jellyfin would extract into its subtitle cache.
/// </summary>
/// <param name="MediaSource">The media source.</param>
/// <param name="Stream">The subtitle stream.</param>
/// <param name="CachePath">Where Jellyfin expects the extracted subtitle.</param>
/// <param name="SourcePath">The file the subtitle is extracted from (media file or external .mks).</param>
/// <param name="Extension">Output file extension, without the dot.</param>
public sealed record CachedSubtitle(MediaSourceInfo MediaSource, MediaStream Stream, string CachePath, string SourcePath, string Extension)
{
    /// <summary>Gets a value indicating whether the stream comes from an external .mks file.</summary>
    public bool IsFromMks => Stream.IsExternal && !string.IsNullOrEmpty(Stream.Path) && Stream.Path.EndsWith(".mks", StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets the ffmpeg output codec.</summary>
    public string OutputCodec => SubtitleCache.IsCodecCopyable(Stream.Codec) ? "copy" : "srt";

    /// <summary>Gets a value indicating whether the output must be muxed as matroska (VobSub).</summary>
    public bool NeedsMatroskaMuxer => MediaStream.IsVobSubFormat(Stream.Codec);
}

/// <summary>
/// Result of fixing up the subtitle cache of one media source.
/// </summary>
/// <param name="NeedExtraction">Streams that have no usable cached file.</param>
/// <param name="Stamped">Number of .meta sidecars written.</param>
public sealed record FixUpResult(IReadOnlyList<CachedSubtitle> NeedExtraction, int Stamped);

/// <summary>
/// Understands Jellyfin's on-disk subtitle cache and its "size:mtimeTicks" .meta sidecars.
/// </summary>
/// <remarks>
/// Jellyfin's SubtitleEncoder re-extracts a cached subtitle whenever the sidecar does not match the source file's
/// current length and LastWriteTimeUtc, or when the sidecar is missing. This class rewrites the sidecars so that core
/// considers an existing cache fresh, which is what stops every other part of Jellyfin from re-extracting.
/// </remarks>
public sealed class SubtitleCache
{
    private const string KeepSuffix = ".nses-keep";

    private readonly IPathManager _pathManager;
    private readonly IFileSystem _fileSystem;
    private readonly ILogger<SubtitleCache> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="SubtitleCache"/> class.
    /// </summary>
    /// <param name="pathManager">The path manager.</param>
    /// <param name="fileSystem">The file system.</param>
    /// <param name="logger">The logger.</param>
    public SubtitleCache(IPathManager pathManager, IFileSystem fileSystem, ILogger<SubtitleCache> logger)
    {
        _pathManager = pathManager;
        _fileSystem = fileSystem;
        _logger = logger;
    }

    /// <summary>
    /// Gets the subtitle cache folder for a media source id, or null if the id is not a GUID.
    /// </summary>
    /// <param name="mediaSourceId">The media source id.</param>
    /// <returns>The folder path.</returns>
    public string? GetFolder(string mediaSourceId) => _pathManager.GetSubtitleFolderPath(mediaSourceId);

    /// <summary>
    /// Mirrors SubtitleEncoder.IsCodecCopyable.
    /// </summary>
    /// <param name="codec">The codec.</param>
    /// <returns>Whether the codec can be stream copied.</returns>
    public static bool IsCodecCopyable(string? codec)
    {
        return string.Equals(codec, "ass", StringComparison.OrdinalIgnoreCase)
            || string.Equals(codec, "ssa", StringComparison.OrdinalIgnoreCase)
            || string.Equals(codec, "srt", StringComparison.OrdinalIgnoreCase)
            || string.Equals(codec, "subrip", StringComparison.OrdinalIgnoreCase)
            || string.Equals(codec, "pgssub", StringComparison.OrdinalIgnoreCase)
            || MediaStream.IsVobSubFormat(codec);
    }

    private static string GetExtractableSubtitleFormat(MediaStream stream)
    {
        if (string.Equals(stream.Codec, "ass", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stream.Codec, "ssa", StringComparison.OrdinalIgnoreCase)
            || string.Equals(stream.Codec, "pgssub", StringComparison.OrdinalIgnoreCase))
        {
            return stream.Codec;
        }

        return MediaStream.IsVobSubFormat(stream.Codec) ? "mks" : "srt";
    }

    private static string GetExtractableSubtitleFileExtension(MediaStream stream)
    {
        if (string.Equals(stream.Codec, "pgssub", StringComparison.OrdinalIgnoreCase))
        {
            return "sup";
        }

        return MediaStream.IsVobSubFormat(stream.Codec) ? "mks" : GetExtractableSubtitleFormat(stream);
    }

    /// <summary>
    /// Lists the subtitle streams of a media source that Jellyfin would extract (same rules as
    /// SubtitleEncoder.ExtractAllExtractableSubtitles), plus external text subtitles that Jellyfin has
    /// already converted to SRT in the cache.
    /// </summary>
    /// <param name="mediaSource">The media source.</param>
    /// <returns>The cached subtitle descriptors.</returns>
    public IReadOnlyList<CachedSubtitle> GetCacheEntries(MediaSourceInfo mediaSource)
    {
        var result = new List<CachedSubtitle>();
        if (mediaSource.MediaStreams is null || string.IsNullOrEmpty(mediaSource.Id))
        {
            return result;
        }

        foreach (var stream in mediaSource.MediaStreams)
        {
            if (stream.Type != MediaStreamType.Subtitle)
            {
                continue;
            }

            var isMks = stream.IsExternal && !string.IsNullOrEmpty(stream.Path) && stream.Path.EndsWith(".mks", StringComparison.OrdinalIgnoreCase);

            if (stream.IsExternal && !isMks)
            {
                // External text subtitles that the parser cannot read are converted to "<index>.srt" in the cache,
                // with a sidecar keyed on the external file. Only stamp those if they already exist.
                if (!string.IsNullOrEmpty(stream.Path))
                {
                    var srtPath = _pathManager.GetSubtitlePath(mediaSource.Id, stream.Index, ".srt");
                    if (srtPath is not null && File.Exists(srtPath))
                    {
                        result.Add(new CachedSubtitle(mediaSource, stream, srtPath, stream.Path, "srt"));
                    }
                }

                continue;
            }

            if (!stream.IsExtractableSubtitleStream || !stream.SupportsExternalStream)
            {
                continue;
            }

            var extension = GetExtractableSubtitleFileExtension(stream);
            var cachePath = _pathManager.GetSubtitlePath(mediaSource.Id, stream.Index, "." + extension);
            if (cachePath is null)
            {
                continue;
            }

            var sourcePath = string.IsNullOrEmpty(stream.Path) ? mediaSource.Path : stream.Path;
            result.Add(new CachedSubtitle(mediaSource, stream, cachePath, sourcePath ?? string.Empty, extension));
        }

        return result;
    }

    /// <summary>
    /// Works out the state of a cached subtitle without changing anything.
    /// </summary>
    /// <param name="entry">The entry.</param>
    /// <param name="compareSize">Whether a changed file size invalidates the cache.</param>
    /// <returns>The state.</returns>
    public CacheState GetState(CachedSubtitle entry, bool compareSize)
    {
        var cacheFile = new FileInfo(entry.CachePath);
        if (!cacheFile.Exists || cacheFile.Length == 0)
        {
            return CacheState.Missing;
        }

        if (string.IsNullOrEmpty(entry.SourcePath))
        {
            return CacheState.SourceUnavailable;
        }

        FileSystemMetadata sourceInfo;
        try
        {
            sourceInfo = _fileSystem.GetFileInfo(entry.SourcePath);
        }
        catch (IOException)
        {
            return CacheState.SourceUnavailable;
        }

        if (!sourceInfo.Exists)
        {
            return CacheState.SourceUnavailable;
        }

        string? meta = null;
        try
        {
            var metaPath = GetMetaPath(entry.CachePath);
            if (File.Exists(metaPath))
            {
                meta = File.ReadAllText(metaPath);
            }
        }
        catch (IOException)
        {
        }

        if (meta is null)
        {
            // No sidecar: either a cache from before Jellyfin tracked sources, or one copied in by hand.
            // We cannot know the old size, so it is adopted as-is.
            return CacheState.NeedsStamp;
        }

        if (string.Equals(meta, FormatMeta(sourceInfo.Length, sourceInfo.LastWriteTimeUtc), StringComparison.Ordinal))
        {
            return CacheState.Fresh;
        }

        if (compareSize && TryParseMetaLength(meta, out var recordedLength) && recordedLength != sourceInfo.Length)
        {
            return CacheState.SizeChanged;
        }

        return CacheState.NeedsStamp;
    }

    /// <summary>
    /// Rewrites the .meta sidecars of every existing cached subtitle of a media source so that Jellyfin
    /// considers them fresh, and reports which streams still need extracting.
    /// </summary>
    /// <param name="mediaSource">The media source.</param>
    /// <param name="compareSize">Whether a changed file size invalidates the cache.</param>
    /// <returns>The result.</returns>
    public FixUpResult FixUp(MediaSourceInfo mediaSource, bool compareSize)
    {
        var needExtraction = new List<CachedSubtitle>();
        var stamped = 0;

        if (mediaSource.Protocol != MediaProtocol.File)
        {
            return new FixUpResult(needExtraction, stamped);
        }

        RestoreKeptFolder(mediaSource.Id);

        foreach (var entry in GetCacheEntries(mediaSource))
        {
            var state = GetState(entry, compareSize);
            switch (state)
            {
                case CacheState.Missing:
                    // Converted external SRTs are only listed when present, so this is always an extractable stream.
                    needExtraction.Add(entry);
                    break;
                case CacheState.SizeChanged:
                    _logger.LogInformation("Size of {Source} changed since subtitle {Index} was extracted; it will be re-extracted", entry.SourcePath, entry.Stream.Index);
                    needExtraction.Add(entry);
                    break;
                case CacheState.NeedsStamp:
                    if (Stamp(entry))
                    {
                        stamped++;
                    }

                    break;
            }
        }

        return new FixUpResult(needExtraction, stamped);
    }

    /// <summary>
    /// Fixes up the subtitle cache of every media source of an item.
    /// </summary>
    /// <param name="item">The item.</param>
    /// <param name="compareSize">Whether a changed file size invalidates the cache.</param>
    /// <returns>The number of sidecars written.</returns>
    public int FixUp(BaseItem item, bool compareSize)
    {
        var stamped = 0;
        foreach (var mediaSource in item.GetMediaSources(false))
        {
            stamped += FixUp(mediaSource, compareSize).Stamped;
        }

        return stamped;
    }

    /// <summary>
    /// Moves an item's subtitle cache folder out of the way so that a bulk delete of extracted data skips it.
    /// </summary>
    /// <param name="mediaSourceId">The media source id.</param>
    /// <returns>A handle that moves the folder back when disposed.</returns>
    public IDisposable KeepFolder(string mediaSourceId)
    {
        var folder = GetFolder(mediaSourceId);
        if (folder is null || !Directory.Exists(folder))
        {
            return NoopDisposable.Instance;
        }

        var kept = folder + KeepSuffix;
        try
        {
            if (Directory.Exists(kept))
            {
                Directory.Delete(kept, true);
            }

            Directory.Move(folder, kept);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Unable to protect subtitle cache {Folder} from pruning", folder);
            return NoopDisposable.Instance;
        }

        return new RestoreOnDispose(this, mediaSourceId);
    }

    private void RestoreKeptFolder(string mediaSourceId)
    {
        var folder = GetFolder(mediaSourceId);
        if (folder is null)
        {
            return;
        }

        var kept = folder + KeepSuffix;
        if (!Directory.Exists(kept))
        {
            return;
        }

        try
        {
            if (!Directory.Exists(folder))
            {
                Directory.Move(kept, folder);
                return;
            }

            // Something was extracted while the folder was moved aside: merge, preferring the kept copies.
            foreach (var file in Directory.EnumerateFiles(kept))
            {
                File.Move(file, Path.Combine(folder, Path.GetFileName(file)), true);
            }

            Directory.Delete(kept, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Unable to restore protected subtitle cache {Folder}", kept);
        }
    }

    private bool Stamp(CachedSubtitle entry)
    {
        try
        {
            var sourceInfo = _fileSystem.GetFileInfo(entry.SourcePath);
            if (!sourceInfo.Exists)
            {
                return false;
            }

            var metaPath = GetMetaPath(entry.CachePath);
            var adopting = !File.Exists(metaPath);

            if (adopting && entry.CachePath.EndsWith(".ass", StringComparison.OrdinalIgnoreCase))
            {
                // Jellyfin applies this after its own extractions; do the same for subtitles extracted elsewhere.
                // Idempotent: the replacement does not contain the search string.
                SetAssFont(entry.CachePath);
            }

            File.WriteAllText(metaPath, FormatMeta(sourceInfo.Length, sourceInfo.LastWriteTimeUtc));
            _logger.LogDebug("{Action} subtitle cache {CachePath} for {Source}", adopting ? "Adopted" : "Re-stamped", entry.CachePath, entry.SourcePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to write subtitle cache metadata for {CachePath}", entry.CachePath);
            return false;
        }
    }

    private static void SetAssFont(string file)
    {
        string text;
        Encoding encoding;
        using (var reader = new StreamReader(file, true))
        {
            text = reader.ReadToEnd();
            encoding = reader.CurrentEncoding;
        }

        var newText = text.Replace(",Arial,", ",Arial Unicode MS,", StringComparison.Ordinal);
        if (!string.Equals(text, newText, StringComparison.Ordinal))
        {
            File.WriteAllText(file, newText, encoding);
        }
    }

    // Must match SubtitleEncoder.GetCacheMetaPath / FormatCacheMeta byte for byte.
    private static string GetMetaPath(string cachePath) => cachePath + ".meta";

    private static string FormatMeta(long length, DateTime lastWriteUtc)
        => string.Create(CultureInfo.InvariantCulture, $"{length}:{lastWriteUtc.Ticks}");

    private static bool TryParseMetaLength(string meta, out long length)
    {
        var colon = meta.IndexOf(':', StringComparison.Ordinal);
        return long.TryParse(colon < 0 ? meta : meta[..colon], NumberStyles.Integer, CultureInfo.InvariantCulture, out length);
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private sealed class RestoreOnDispose(SubtitleCache cache, string mediaSourceId) : IDisposable
    {
        public void Dispose() => cache.RestoreKeptFolder(mediaSourceId);
    }
}
