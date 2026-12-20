# FastSub for Jellyfin

Some apps can't read a subtitle that is stored inside a video file, so Jellyfin has to copy it out for them. The first
time that happens for a file, Jellyfin has ffmpeg read the whole file. For a large `.mkv` on hard drives, that can take
minutes.

FastSub does the same job in a fraction of the time. An `.mkv` file usually has an index that says where each subtitle
is, so FastSub reads only those parts and puts the subtitles in Jellyfin's own cache. Jellyfin finds them there and
doesn't need ffmpeg.

If FastSub can't handle a file, or isn't sure about it, it does nothing and Jellyfin uses ffmpeg as usual.

| File | Subtitle tracks | ffmpeg | FastSub |
| --- | --- | --- | --- |
| 31 GB, 1080p | 5 | 189 s | 18 s |
| 36 GB, 1080p | 7 | 286 s | 39 s |
| 68 GB, 4K | 64 | 437 s | 98 s |

Treat this as a rough comparison. FastSub was measured on one server with its media on hard drives, using 8 parallel
reads. The first file went through the plugin itself, and the other two through a command-line version of the same code.
The ffmpeg times come from normal use of that server on other days, and at least one was probably measured while someone
was watching the film.

## Requirements

- **Jellyfin 12.4.0, and no other version.** FastSub depends on how that version handles subtitles. On any other version
  it does nothing, so a Jellyfin update turns it off until FastSub is updated too.
- **Linux.** It hasn't been tested on Windows or macOS, and it stays off there unless you turn on a setting.

## Which files it speeds up

A file has to meet all of these:

- It is an `.mkv` file that Jellyfin opens from a folder, not a web link or a `.strm` file. A mounted network share
  should work too, but that hasn't been tested.
- Every subtitle track inside it that Jellyfin would extract is SubRip (SRT) or PGS. One ASS or VobSub track is enough
  for the whole file to go to ffmpeg.
- It has no Opus audio. Opus tracks normally carry a small start delay that FastSub doesn't handle.
- It has an index that lists its subtitles, and statistics tags for its subtitle tracks. MKVToolNix normally writes
  both. Files made with ffmpeg don't have the tags, and neither do some web releases.

FastSub leaves a few other files to ffmpeg too, for example some whose picture or sound doesn't start at exactly 0:00.
How much of your library it covers depends on where your files come from. Jellyfin's log gives the reason for each file
that is left to ffmpeg.

## Install

1. Download `fastsub_0.1.0.0.zip` from [Releases](../../releases).
2. Create a folder named `FastSub_0.1.0.0` in Jellyfin's `plugins` folder, and unzip the file into it. With the official
   Docker image, that folder is `/config/plugins/FastSub_0.1.0.0/`.
3. Give the folder and its files the same owner as the `plugins` folder itself. **Jellyfin must be able to write to them,
   or it won't start.** That is true for any plugin.
4. Restart Jellyfin. For a first install, the Restart button in the dashboard is enough. If you replaced the files of a
   copy that was already running, restart the container or the service instead, because the button keeps using the old
   copy.
5. Look in Jellyfin's log for `FastSub active (server 12.4.0.0)`.

## Settings

Open **Dashboard > Plugins > FastSub > Settings**. Click **Save**, and the changes count from the next file on. You don't
need to restart Jellyfin.

| Setting | Default | What it does |
| --- | --- | --- |
| Enabled | On | When it's off, Jellyfin uses ffmpeg for everything. |
| Also extract files that cannot be verified | Off | Includes files without statistics tags. FastSub then can't check that it found every subtitle. |
| Parallel reads | 16 | How many reads run at once for each file, from 1 to 64. A lower number is slower, but easier on the drives. |
| Enable on untested platforms | Off | Lets FastSub run on systems other than Linux. |

If people stream from the same hard drives, start with 8 parallel reads. Other reads get slower while FastSub works on a
file, and what viewers notice hasn't been measured.

## Turn it off or remove it

- **To turn it off,** untick **Enabled** and click **Save**. If FastSub is reading a file right then, it finishes reading,
  but the result is thrown away.
- **To keep it off for good,** disable FastSub in the plugin list and restart Jellyfin. The **Enabled** box alone isn't
  a guarantee: if Jellyfin's settings file for FastSub is ever damaged, Jellyfin goes back to the defaults, and FastSub
  is on again.
- **To remove it,** delete its folder from `plugins` and restart the container or the service. The subtitles it has
  already extracted are ordinary Jellyfin cache files and keep working.

FastSub also turns itself off until the next restart if it runs into five internal errors within an hour.

## Good to know

- **Undamaged files should give the same result as ffmpeg.** In testing, all 108 subtitle files from 10 real videos were
  identical, byte for byte.
- **Files damaged or altered after they were made can give a different one.** FastSub leaves most of them to ffmpeg. Of
  550 deliberately damaged test files it extracted 109, and 5 of those differed from ffmpeg's result, in timing or in
  which lines were kept.
- **To have ffmpeg redo a file,** turn FastSub off, delete that video's folder in Jellyfin's `data/subtitles`, and play
  the video with the subtitle on before you turn FastSub back on. The folders are named by Jellyfin's ID for the video,
  not by its title.
- **It has limits.** It reads two files at a time. Two more can wait their turn, and go to ffmpeg if that takes longer
  than 30 seconds. Any others go to ffmpeg right away. So does a file that takes longer than 10 minutes, or longer than
  Jellyfin's own time limit for extracting subtitles if that is shorter. It uses roughly 300 MB of extra memory at most.
- **It never changes your videos.** It only writes to Jellyfin's subtitle cache.

## What the log says

| Line | Meaning |
| --- | --- |
| `FastSub active (server 12.4.0.0)` | It's loaded. The line is the same when you've switched FastSub off in its settings. |
| `FastSub inactive: ...` | It's loaded but does nothing, and the line says why. You'll normally see this on a newer Jellyfin. |
| `Skipping disabled plugin` | Jellyfin didn't load it. You'll see this on an older Jellyfin, or if you disabled FastSub in the plugin list. |
| `FastSub: extracted 5 subtitle tracks ... verified=True` | It extracted a file, and the result matched the file's statistics tags. |
| `FastSub: built-in extraction will be used for ...` | It left this file to ffmpeg, and the line says why. |

## Build

With the .NET 10 SDK, run `./build.sh`. The zip goes to `dist/`. The tests that some comments mention aren't in this
repository.

## License

[GPL-3.0](LICENSE). A few methods in `Shell/BuiltInRules.cs` come from
[Jellyfin](https://github.com/jellyfin/jellyfin), because FastSub has to make the same decisions as the server. The
settings page is modeled on the one for Jellyfin's OMDb plugin.
