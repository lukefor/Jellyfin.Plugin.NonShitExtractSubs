using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Jellyfin.Plugin.NonShitExtractSubs.Cache;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.MediaEncoding;

namespace Jellyfin.Plugin.NonShitExtractSubs.Commands;

/// <summary>
/// The generated commands for one remote server (path mapping).
/// </summary>
/// <param name="Label">The mapping the section is for.</param>
/// <param name="FileCount">Number of ffmpeg invocations.</param>
/// <param name="StreamCount">Number of subtitle streams extracted.</param>
/// <param name="Script">The shell script.</param>
public sealed record CommandSection(string Label, int FileCount, int StreamCount, string Script);

/// <summary>
/// The full command listing.
/// </summary>
/// <param name="SubtitleCacheDirectory">Jellyfin's subtitle cache directory, where the output must be copied to.</param>
/// <param name="RemoteOutputDirectory">The directory the commands write into on the remote server.</param>
/// <param name="TotalFiles">Total ffmpeg invocations.</param>
/// <param name="TotalStreams">Total subtitle streams.</param>
/// <param name="Sections">One section per path mapping.</param>
public sealed record CommandListing(string SubtitleCacheDirectory, string RemoteOutputDirectory, int TotalFiles, int TotalStreams, IReadOnlyList<CommandSection> Sections);

/// <summary>
/// Builds the ffmpeg commands Jellyfin would run to extract subtitles, rewritten for the servers hosting the files.
/// </summary>
public sealed class FfmpegCommandBuilder
{
    private const string UnmappedLabel = "Unmapped (paths as Jellyfin sees them)";

    private readonly VideoEnumerator _videos;
    private readonly SubtitleCache _cache;

    /// <summary>
    /// Initializes a new instance of the <see cref="FfmpegCommandBuilder"/> class.
    /// </summary>
    /// <param name="videos">The video enumerator.</param>
    /// <param name="cache">The subtitle cache helper.</param>
    public FfmpegCommandBuilder(VideoEnumerator videos, SubtitleCache cache)
    {
        _videos = videos;
        _cache = cache;
    }

    /// <summary>
    /// Parses "jellyfin prefix =&gt; remote prefix" lines.
    /// </summary>
    /// <param name="text">The configuration text.</param>
    /// <returns>The mappings, longest Jellyfin prefix first.</returns>
    public static IReadOnlyList<(string From, string To)> ParseMappings(string? text)
    {
        var result = new List<(string From, string To)>();
        foreach (var rawLine in (text ?? string.Empty).Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrow <= 0)
            {
                continue;
            }

            var from = line[..arrow].Trim();
            var to = line[(arrow + 2)..].Trim();
            if (from.Length > 0)
            {
                result.Add((from, to));
            }
        }

        return result.OrderByDescending(m => m.From.Length).ToList();
    }

    /// <summary>
    /// Quotes a string for a POSIX shell.
    /// </summary>
    /// <param name="value">The value.</param>
    /// <returns>The quoted value.</returns>
    public static string ShellQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Builds the listing.
    /// </summary>
    /// <param name="addedSince">Only include items added since then, or null for all.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The listing.</returns>
    public CommandListing Build(DateTime? addedSince, CancellationToken cancellationToken)
    {
        var config = Plugin.Config;
        var mappings = ParseMappings(config.PathMappings);
        var outputRoot = string.IsNullOrWhiteSpace(config.RemoteOutputDirectory) ? "jellyfin-subtitles" : config.RemoteOutputDirectory.Trim().TrimEnd('/');
        var ffmpeg = string.IsNullOrWhiteSpace(config.FfmpegCommand) ? "ffmpeg" : config.FfmpegCommand.Trim();

        var sections = new Dictionary<string, (StringBuilder Script, int Files, int Streams)>(StringComparer.Ordinal);
        string? cacheRoot = null;

        foreach (var (item, mediaSource) in _videos.GetMediaSources(addedSince, null, cancellationToken))
        {
            var missing = _cache.GetCacheEntries(mediaSource)
                .Where(e => !e.Stream.IsExternal || e.IsFromMks)
                .Where(e => _cache.GetState(e, config.ReExtractWhenFileSizeChanges) is CacheState.Missing or CacheState.SizeChanged)
                .ToList();

            if (missing.Count == 0)
            {
                continue;
            }

            var folder = Path.GetDirectoryName(missing[0].CachePath)!;
            cacheRoot ??= Path.GetDirectoryName(Path.GetDirectoryName(folder));
            var relativeFolder = Path.GetRelativePath(cacheRoot!, folder).Replace('\\', '/');
            var remoteFolder = outputRoot + "/" + relativeFolder;

            // One ffmpeg pass per input file, like Jellyfin: the media file itself, then each external .mks.
            foreach (var group in missing.GroupBy(e => e.IsFromMks ? e.Stream.Path : mediaSource.Path))
            {
                var inputPath = group.Key ?? string.Empty;

                // If the file is a symlink, the command (and the path mapping) uses its final destination.
                var resolvedPath = ResolveSymlink(inputPath);
                var (remoteInput, label) = MapPath(resolvedPath, mappings);

                var args = new StringBuilder();
                var streams = 0;
                foreach (var entry in group)
                {
                    var index = entry.IsFromMks
                        ? EncodingHelper.FindIndex(mediaSource.MediaStreams, entry.Stream)
                        : EncodingHelper.GetSubtitleStreamIndexForFfmpeg(mediaSource, entry.Stream);
                    if (index < 0)
                    {
                        continue;
                    }

                    args.Append(CultureInfo.InvariantCulture, $" -map 0:{index} -an -vn -c:s {entry.OutputCodec}");
                    if (entry.NeedsMatroskaMuxer)
                    {
                        args.Append(" -f matroska");
                    }

                    args.Append(" -flush_packets 1 ").Append(ShellQuote(remoteFolder + "/" + Path.GetFileName(entry.CachePath)));
                    streams++;
                }

                if (streams == 0)
                {
                    continue;
                }

                if (!sections.TryGetValue(label, out var section))
                {
                    section = (new StringBuilder(), 0, 0);
                }

                section.Script.Append("# ").Append(DescribeItem(item)).Append('\n');
                if (!string.Equals(resolvedPath, inputPath, StringComparison.Ordinal))
                {
                    section.Script.Append("# symlink: ").Append(OneLine(inputPath)).Append(" -> ").Append(OneLine(resolvedPath)).Append('\n');
                }

                section.Script
                    .Append("mkdir -p ").Append(ShellQuote(remoteFolder))
                    .Append(" && ").Append(ffmpeg)
                    .Append(" -nostdin -hide_banner -loglevel error -y -i ").Append(ShellQuote("file:" + remoteInput))
                    .Append(args)
                    .Append("\n\n");

                sections[label] = (section.Script, section.Files + 1, section.Streams + streams);
            }
        }

        cacheRoot ??= GuessCacheRoot();

        var result = sections
            .OrderBy(s => s.Key == UnmappedLabel ? 1 : 0)
            .ThenBy(s => s.Key, StringComparer.Ordinal)
            .Select(s => new CommandSection(s.Key, s.Value.Files, s.Value.Streams, BuildHeader(s.Key, s.Value.Files, s.Value.Streams, outputRoot, cacheRoot) + s.Value.Script))
            .ToList();

        return new CommandListing(cacheRoot, outputRoot, result.Sum(s => s.FileCount), result.Sum(s => s.StreamCount), result);
    }

    private static (string Path, string Label) MapPath(string path, IReadOnlyList<(string From, string To)> mappings)
    {
        foreach (var (from, to) in mappings)
        {
            if (path.StartsWith(from, StringComparison.Ordinal))
            {
                return (to + path[from.Length..], from + " => " + to);
            }
        }

        return (path, UnmappedLabel);
    }

    /// <summary>
    /// Follows a symlink (including chains and relative targets) to its final destination.
    /// </summary>
    /// <remarks>
    /// The destination does not have to exist on the Jellyfin server: a link pointing at a path that only exists on
    /// the remote server still resolves to that path. Only the file itself is dereferenced, not symlinked parent
    /// directories. Returns the original path if it is not a symlink or cannot be resolved (e.g. a link loop).
    /// </remarks>
    /// <param name="path">The path.</param>
    /// <returns>The final symlink destination, or <paramref name="path"/>.</returns>
    public static string ResolveSymlink(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return path;
        }

        try
        {
            return new FileInfo(path).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return path;
        }
    }

    private static string OneLine(string text) => text.Replace('\n', ' ').Replace('\r', ' ');

    private static string DescribeItem(BaseItem item)
    {
        var name = item is MediaBrowser.Controller.Entities.TV.Episode ep && !string.IsNullOrEmpty(ep.SeriesName)
            ? string.Create(CultureInfo.InvariantCulture, $"{ep.SeriesName} S{ep.ParentIndexNumber ?? 0:00}E{ep.IndexNumber ?? 0:00} {ep.Name}")
            : item.Name;
        return OneLine(name ?? string.Empty);
    }

    private static string BuildHeader(string label, int files, int streams, string outputRoot, string cacheRoot)
    {
        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("# Generated by Non-Shit Extract Subs ").Append(DateTime.UtcNow.ToString("u", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("# Server: ").Append(label).Append('\n');
        sb.Append(CultureInfo.InvariantCulture, $"# {files} ffmpeg runs, {streams} subtitle streams.\n");
        sb.Append("#\n");
        sb.Append("# When done, copy the CONTENTS of ").Append(outputRoot).Append("/ into Jellyfin's subtitle cache, e.g.\n");
        sb.Append("#   rsync -av ").Append(ShellQuote(outputRoot + "/")).Append(" JELLYFIN_HOST:").Append(ShellQuote(cacheRoot.Replace('\\', '/') + "/")).Append('\n');
        sb.Append("# then run the \"Register Existing Subtitle Cache\" task (playing the file also registers it).\n\n");
        return sb.ToString();
    }

    private string GuessCacheRoot()
    {
        var folder = _cache.GetFolder(Guid.Empty.ToString("N", CultureInfo.InvariantCulture));
        return folder is null ? "subtitles" : Path.GetDirectoryName(Path.GetDirectoryName(folder)) ?? folder;
    }
}
