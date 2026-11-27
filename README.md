# Non-Shit Extract Subs

A Jellyfin plugin that extracts embedded subtitles and **never re-extracts them just because a file's modification
time changed**. It can also print the ffmpeg commands to run on the servers that host your files, so the video
never has to cross the network to be extracted.

Built against **Jellyfin 12.4** (`net10.0`).

## Why Jellyfin re-extracts

Jellyfin 12.x stores extracted subtitles in `<data>/subtitles/<xx>/<item-guid>/<stream>.<ext>`, each with a
`<file>.meta` sidecar containing `size:mtimeTicks` of the source file. It throws the cache away in two places:

1. **Freshness check (`SubtitleEncoder.IsCachedSubtitleFresh`)**: on every playback, burn-in or subtitle request,
   the cache is re-extracted if the sidecar is missing or doesn't match the file's current size *and* mtime.
   Caches created before sidecars existed have none, so all of them get re-extracted.
2. **Pruning (`MetadataService.BeforeSaveInternal`)**: when a library scan sees a new mtime, it logs
   `File changed, pruning extracted data` and deletes the item's subtitles, attachments, trickplay, chapter images,
   keyframes and media segments.

## What the plugin does

### Fixes up the subtitle metadata so the rest of Jellyfin doesn't re-extract

The plugin wraps two core services through dependency injection:

* **`ISubtitleEncoder`**: before core looks at the cache, the plugin rewrites the `.meta` sidecar of every subtitle
  that is already cached for that media source so it matches the file as it is now. Core then sees the cache as
  fresh and never runs ffmpeg for it. Caches with no sidecar (old caches, or ones copied in by hand) are adopted the
  same way, with the same `Arial` → `Arial Unicode MS` fix core applies to `.ass` files.
* **`IExternalDataManager`**: when a scan prunes an item because its mtime changed, the subtitle folder is moved
  aside and restored afterwards, then its sidecars are re-stamped. Removing an item from the library still deletes
  its subtitles.

The rule is: **a subtitle that exists in the cache is never extracted again**. The only optional check is
**file size**: turn on *Re-extract when the file size changes* and a cached subtitle is re-extracted only when the
file's size differs from the size recorded when it was extracted.

### Optional: keep *all* extracted data when the mtime changes

*Keep ALL extracted data when a file's modification time changes* skips the pruning step entirely, so trickplay,
chapter images, keyframes, media segments and attachments survive too. Chapter image file names contain the item's
`DateModified` ticks, so they are renamed to the new ticks; otherwise Jellyfin would decode the video again to make
them.

Not bypassable from a plugin: Jellyfin still re-runs **ffprobe** on a file whose mtime changed (that only reads the
container header).

### Scheduled tasks (Dashboard → Scheduled Tasks → *Non-Shit Extract Subs*)

| Task | What it does |
| --- | --- |
| **Extract Subtitles** | Every video in the library: fixes up existing caches, then extracts only the streams with no cached subtitle (one ffmpeg pass per file, using Jellyfin's own extractor). No default trigger. |
| **Extract Subtitles (Recently Added)** | Same, limited to items whose *Date added* is within the last 24 hours (configurable). Runs every 24 hours by default. |
| **Register Existing Subtitle Cache** | Fixes up sidecars for every cached subtitle without running ffmpeg. Run it once after installing to stop Jellyfin regenerating caches that have no sidecar, and after copying in subtitles extracted remotely. |

### Remote extraction (plugin settings page)

1. Under **Path mappings**, add one line per file server: `path as Jellyfin sees it => same path on that server`,
   e.g. `/mnt/seedbox/media => /home/me/media`. If a media file is a **symlink**, the command uses its final
   destination (following chains and relative links, even if the destination doesn't exist on the Jellyfin server),
   and the mapping is matched against that destination rather than the link's own path.
2. Set the **output directory on the remote server** (default `jellyfin-subtitles`, relative to where you run the
   script) and the **ffmpeg command** there.
3. Click **Generate commands**. You get one POSIX `sh` script per mapping (copy or download), covering only the
   streams that still need extracting. Tick *Only items added in the last N hours* to limit it. Each line looks like:

   ```sh
   mkdir -p 'jellyfin-subtitles/96/9663ba14-…' && ffmpeg -nostdin -hide_banner -loglevel error -y \
     -i 'file:/home/me/media/Movie/Movie.mkv' \
     -map 0:2 -an -vn -c:s copy -flush_packets 1 'jellyfin-subtitles/96/9663ba14-…/2.srt' \
     -map 0:3 -an -vn -c:s copy -flush_packets 1 'jellyfin-subtitles/96/9663ba14-…/3.ass'
   ```

   These are the same arguments Jellyfin would use (same stream indexes, codecs and output names).
4. Run the script on the server, then copy the **contents** of the output directory into Jellyfin's subtitle cache
   (the page shows the exact path), e.g. `rsync -av jellyfin-subtitles/ jellyfin:/var/lib/jellyfin/data/subtitles/`.
5. Click **Register copied subtitles** (or just play the files; adoption also happens on demand).

The listing is also available at `GET /NonShitExtractSubs/Commands?hours=24` (admin only).

## Limitations

* Only plain video files are handled. BluRay/DVD folder rips are skipped.
* Generated commands target a POSIX shell.
* Font attachments for ASS subtitles are not part of the command listing; Jellyfin extracts those itself on demand.
* "Recently added" uses Jellyfin's *Date added*, which follows your library's "date added" setting
  (file creation time or scan time).
* The plugin depends on Jellyfin's `size:mtimeTicks` sidecar format and the services it wraps. Re-check it when
  upgrading Jellyfin to a new minor version.

## Installing

**From the plugin repository (recommended):** in Jellyfin go to Dashboard → Plugins → Repositories → **+** and add

```
https://github.com/lukefor/Jellyfin.Plugin.NonShitExtractSubs/releases/latest/download/manifest.json
```

then install *Non-Shit Extract Subs* from the catalogue and restart Jellyfin.

**Manually:** download `nonshitextractsubs_<version>.zip` from the
[releases page](https://github.com/lukefor/Jellyfin.Plugin.NonShitExtractSubs/releases), extract it into
`<jellyfin data>/plugins/NonShitExtractSubs_<version>/` and restart Jellyfin.

## Releasing

GitHub Actions builds every push and pull request (the zip is attached to the run as an artifact). To release,
run the **Build** workflow from the Actions tab with a `release_version` (e.g. `1.1.0`), or push a tag
`vX.Y.Z`. Either creates a GitHub release with the plugin zip and a `manifest.json` for the plugin repository URL above.

## Building

```bash
dotnet build Jellyfin.Plugin.NonShitExtractSubs/Jellyfin.Plugin.NonShitExtractSubs.csproj -c Release
```

Copy `Jellyfin.Plugin.NonShitExtractSubs/bin/Release/net10.0/Jellyfin.Plugin.NonShitExtractSubs.dll` into
`<jellyfin data>/plugins/NonShitExtractSubs_1.0.0.0/` and restart Jellyfin.
