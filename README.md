# Video Duplicate Finder
Video Duplicate Finder is a cross-platform software to find duplicated video (and image) files on hard disk based on similarity. Unlike other duplicate finders this one also finds duplicates which have a different resolution, frame rate and even watermarked.

# Features
- Cross-platform
- Fast scanning speed
- Ultra fast rescan
- Optional calling ffmpeg functions natively for even more speed
- Finds duplicate videos / images based on similarity (optional scan against pHash at zero cost)
- Partial clip detection — finds when a shorter video is a partial clip of a longer one (audio fingerprinting)
- Optional AI matching — neural image embeddings find cropped, mirrored, zoomed and heavily edited copies the classic methods miss, and locate trimmed clips inside longer recordings without needing audio. Runs 100% locally.
- Desktop GUI (Windows, Linux, macOS)
- Headless CLI for scripting and automation
- Web UI for remote/headless/NAS use
- Docker image for easy self-hosting

# Partial Clip Detection

VDF can detect when a shorter video is a partial clip of a longer one — for example, a scene ripped from a movie, or a clip saved from a longer recording. Candidates are found by audio fingerprinting, so it catches clips the normal visual scan misses; by default each audio match is then visually confirmed by comparing frames at the matched offset.

It runs as an **optional second phase** after the normal visual duplicate scan, using an audio fingerprinting pipeline (Chromaprint-style chroma extraction + sliding-window Hamming similarity matching). Matched pairs appear in the duplicate list with a **Clip Offset** column showing where in the source the clip starts.

### Enabling it

In **Settings → Partial Clip Detection**, check **Enable Partial Clip Detection** and adjust:

| Setting | Default | Description |
|---------|---------|-------------|
| Min clip / source ratio (%) | 10 | Minimum clip duration as a percentage of the source duration. Clips shorter than this are ignored. |
| Min audio similarity (%) | 80 | Minimum average Hamming similarity for the sliding-window fingerprint match to be accepted. |
| Require visual confirmation | on | Reject audio matches whose frames at the matched offset don't also look similar. |
| Min visual similarity (%) | 85 | Minimum frame similarity for the visual confirmation step. |

> **Note:** Partial clip detection requires audio tracks in both files. Videos without audio are skipped — for those, see the visual variant under **AI Matching** below.

Comparing every pair of a large library is the slowest part of a scan, so the audio comparison results are kept in `PartialClipCache.bin` next to the scan database. A rescan only compares pairs that involve a new or changed video. A clip that just misses the threshold is compared a second time in finer steps, and that outcome is kept too, unless the clip's audio had to be read for it and could not be. Changing the ratio, the audio similarity or the folder match setting discards the cache once, and scanning a different set of folders starts the comparison over for the files that are not in that scan. The file is safe to delete: the next scan just compares everything again. A comparison that is stopped, paused or cut short is kept in `PartialClipCache.interrupted.bin`, and the next scan goes on from there; the file is removed once a comparison completes.

What that second look needs of a video's audio is kept in `AudioFrames.bin` next to the scan database, about 116 KB per hour of footage (about 1.2 GB for 10,000 hours), so a video's audio is not read again when another video nearly matches it later. It is written only while partial clip detection is on, and videos scanned before this file existed are added when their audio next has to be read. It takes disk space but no memory, follows files that are renamed or moved, and is rewritten without the data of removed videos once those take up a quarter of it. It is safe to delete: the audio is then read again when needed.

Visual confirmation decodes frames of both videos for every candidate pair, which on a network share can take longer than the audio comparison. Its similarities are kept in `PartialClipVisualCache.bin`, so a rescan only decodes pairs that involve a new or changed video (a changed size or modification date counts). Changing the minimum visual similarity keeps the cache; a pair is only decoded as far as needed to rule it out, so after lowering it, rejected pairs that could now pass are decoded again. Switching pHash on or off, upgrading FFmpeg or changing the custom FFmpeg arguments discards it once. Results are kept per decoding mode (native library or FFmpeg process), and a pair whose frames could not all be decoded, or needed the per-frame fallback, is checked again next scan unless the frames that were compared already ruled it out. Results of videos outside the current scan (another set of folders, or already grouped) are kept for as long as the videos are in the scan database, and the cache is not used (and not rewritten) when FFmpeg's version cannot be read. This file is safe to delete too.

---

# AI Matching (optional)

VDF can additionally compare videos with neural image embeddings (a [DINOv2](https://github.com/facebookresearch/dinov2) vision model running via [ONNX Runtime](https://onnxruntime.ai/)). The classic comparison stays authoritative — the AI pass only **adds** pairs it is confident about, so enabling it never hides results you would otherwise get. It is good at exactly the cases pixel-based methods miss:

- **Transformed copies** — cropped, mirrored, zoomed, letterboxed, color-graded or otherwise heavily edited versions of the same video. Pairs found this way are marked with an **AI** chip in the results.
- **Visual partial detection** — finds trimmed cuts and clips contained in longer recordings by matching sampled keyframes with a consistent time offset, and then comparing the footage itself at that position. Unlike the audio-based partial clip detection above, this also works on silent, muted and re-dubbed videos. Matches appear with the same **Clip Offset** column.

### Enabling it

Both switches are independent and off by default:

| Setting | Where | Default | Description |
|---------|-------|---------|-------------|
| AI matching (additional pass) | Settings → Matching | off | Enables the embedding comparison on top of the selected classic mode. |
| AI similarity threshold (%) | Settings → Matching | 94 | How similar two files' embeddings must be. Lower to ~92 to find more aggressively edited copies at a slightly higher false-positive risk. |
| Detect partial duplicates visually (AI) | Settings → Partial Clip Detection | off | Dense keyframe matching for trimmed/embedded clips, no audio needed. |
| AI frame hit threshold (%) | Settings → Partial Clip Detection | 89 | Per-keyframe similarity needed for a hit. Where several hits agree on one position, the footage there is compared, movement included, and only the same footage is reported. Lower it to find more heavily edited clips, at the cost of a longer scan. |

CLI: `--ai-matching`, `--ai-percent`, `--ai-partial`, `--ai-partial-hit-percent`.

### Components, privacy & footprint

- On first use VDF downloads two components (**~35 MB** once): the [ONNX Runtime](https://github.com/microsoft/onnxruntime) library, taken unchanged from Microsoft's signed package, and the embedding model. Both are checked against a SHA256 that is fixed in VDF. They are stored next to the scan database. The GUI asks before downloading; CLI/Web/Docker download automatically when an AI option is enabled.
- **Everything runs locally on your CPU.** No cloud services, no accounts, nothing is uploaded — the model analyzes your frames on your machine, full stop.
- Cost: roughly 50 ms per file during hashing; embeddings are cached in the scan database (~2 KB per file), so rescans stay fast. Visual partial detection keeps its keyframe cache in a separate `DenseEmbeddings.db` sidecar (~25 KB per video) that cleans itself up. Comparing the footage takes a few seconds per candidate pair; the outcome is kept in `AiPartialVerifyCache.bin`, which is safe to delete.
- Supported on Windows, Linux x64/ARM64 and macOS on Apple Silicon. On Macs with an Intel chip VDF works without AI matching, because ONNX Runtime no longer supports them.

---

# Downloads

[Daily build](https://github.com/0x90d/videoduplicatefinder/releases/tag/4.2.x) — attachments are automatically rebuilt and replaced on every commit.

[Versioned releases](https://github.com/0x90d/videoduplicatefinder/releases) (tags like `v4.1.1`) are published now and then, and their files never change afterwards. Package managers and anyone who needs a fixed download should use those.

> **Prefer the classic interface?** 4.1 introduces a redesigned interface. The final classic-UI build stays available on the [4.0.x release](https://github.com/0x90d/videoduplicatefinder/releases/tag/4.0.x) — databases and settings are compatible both ways.

> **Older PCs:** on x64, VDF needs a CPU with SSE4.2 and POPCNT, a requirement of .NET 11. Without them it does not start. Version [4.1.1](https://github.com/0x90d/videoduplicatefinder/releases/tag/v4.1.1) is the last one that runs on such a CPU (Docker: `ghcr.io/0x90d/vdf-web:4.1.1`). It gets no updates.

> **Upgrading from 3.x:** your scan database is migrated automatically on first load. Cached image hashes are recomputed on the next scan (image processing moved from ImageSharp to FFmpeg); video hashes are unaffected. Downgrading back to 3.x after the migration is not recommended. The last 3.x build remains available on the [3.0.x release](https://github.com/0x90d/videoduplicatefinder/releases/tag/3.0.x).

Available packages per platform:
- `GUI-<platform>` — desktop application
- `CLI-<platform>` — command-line tool
- `Web-<platform>` — self-contained web server

---

# Desktop GUI

### Requirements

FFmpeg and FFprobe are required. On first launch VDF attempts to download them automatically (Windows and Linux, x64 and ARM64; on macOS install them with Homebrew: `brew install ffmpeg`).
Native FFmpeg binding requires FFmpeg 9.x shared libraries (not the master branch). If it finds the FFmpeg 8 an older VDF downloaded, it says so and offers the FFmpeg 9 download.

#### Windows
Download the latest FFmpeg GPL shared package from https://ffmpeg.org/download.html
Extract `ffmpeg.exe` and `ffprobe.exe` into the same folder as `VDF.GUI.exe`, a subfolder named `bin`, or ensure they are on your `PATH`.

#### Linux
```bash
sudo apt-get update && sudo apt-get install ffmpeg
```
Then run:
```bash
chmod +x VDF.GUI
./VDF.GUI
```

**Optional: add to your application menu**

The Linux archive includes `videoduplicatefinder.desktop` and `icon.png`. To register the app with your desktop environment (GNOME, KDE, XFCE, etc.):

```bash
# Edit the Exec= and Icon= paths to match where you extracted the archive, e.g.:
sed -i "s|/opt/videoduplicatefinder|$(pwd)|g" videoduplicatefinder.desktop

# Install for the current user
mkdir -p ~/.local/share/applications
cp videoduplicatefinder.desktop ~/.local/share/applications/
```

The app will then appear in your application launcher with its icon.

#### macOS
```bash
brew install ffmpeg
```
Extract the archive — it contains `Video Duplicate Finder.app`. Double-click it to launch.

If macOS blocks the app with "cannot be opened because the developer cannot be verified", right-click the `.app` and choose **Open**, then confirm. You only need to do this once.

If macOS still refuses to launch the bundle (e.g. "library load disallowed by system policy" on macOS 14+ / Tahoe), clear the quarantine flag and re-sign every binary in the bundle ad-hoc:
```bash
xattr -cr "Video Duplicate Finder.app"
codesign --force --deep --sign - "Video Duplicate Finder.app"
```

**Where your data is:** the app keeps its scan database, caches, AI files and log in `~/Library/Application Support/VDF/` and its settings in `~/Library/Preferences/VDF/`, so replacing the app with a newer version leaves them alone.

**Updating from a version that kept its data in the app:** earlier versions kept everything inside the app, where replacing it deletes the data. Open the new version once *before* you replace the old one, for example from your Downloads folder, with the old app still in `Applications` and closed. It copies your data out of the old app and changes nothing in there. If there was a library in the folder above already, the one with the newer database is used and the other is kept in `Previous library` in the same folder. What you do in the old version after that is not copied again.

---

# CLI (Command-line Interface)

The CLI is useful for scripting, scheduled tasks, and headless servers where no display is available.

### Requirements

Same as the GUI: FFmpeg and FFprobe must be on your `PATH` or in the same directory as the `vdf-cli` binary.

### Installation

Download `CLI-<platform>` from the [releases page](https://github.com/0x90d/videoduplicatefinder/releases/tag/4.2.x) and extract it.

On Linux/macOS, make the binary executable:
```bash
chmod +x vdf-cli
```

### Usage

#### Scan and compare in one step
```bash
vdf-cli scan-and-compare --include /path/to/media
```

#### Scan multiple directories, save results as JSON
```bash
vdf-cli scan-and-compare \
  --include /mnt/movies \
  --include /mnt/series \
  --exclude /mnt/movies/extras \
  --format json \
  --output results.json
```

#### Common options
| Flag | Description | Default |
|------|-------------|---------|
| `--include <path>` | Directory to scan (repeatable) | required |
| `--exclude <path>` | Directory to exclude (repeatable) | — |
| `--threshold <n>` | Hash difference threshold | 5 |
| `--percent <n>` | Minimum similarity % to report | 96 |
| `--parallelism <n>` | Parallel hashing threads | 1 |
| `--include-images` | Also scan image files | off |
| `--use-phash` | Use perceptual hashing | off |
| `--partial-clip-detection` | Enable partial clip detection (audio fingerprinting) | off |
| `--partial-clip-min-ratio <n>` | Min clip/source duration ratio (0.0–1.0) | 0.10 |
| `--partial-clip-similarity <n>` | Min audio fingerprint similarity (0.0–1.0) | 0.80 |
| `--ai-matching` | AI matching pass (downloads components on first use) | off |
| `--ai-percent <n>` | AI similarity threshold (50–100) | 94 |
| `--ai-partial` | Visual partial detection via AI keyframes (no audio needed) | off |
| `--ai-partial-hit-percent <n>` | Per-keyframe hit threshold (70–99) | 89 |
| `--format json\|text\|csv` | Output format | text |
| `--output <file>` | Write results to file instead of stdout | stdout |
| `--settings <file>` | Load full settings from a JSON file | — |

#### Auto-mark and delete duplicates
```bash
# Dry run — shows what would be deleted, no changes made (default)
vdf-cli scan-and-compare --include /mnt/media --action lowest-quality --dry-run

# Move duplicates to trash (safer). Files without a trash, e.g. on a network share, are kept and the exit code is 1
vdf-cli scan-and-compare --include /mnt/media --action lowest-quality --delete

# Permanently delete (use with care)
vdf-cli scan-and-compare --include /mnt/media --action lowest-quality --delete-permanent
```

Available `--action` strategies:

| Strategy | Keeps |
|----------|-------|
| `lowest-quality` | Highest bitrate/resolution per group |
| `smallest-file` | Largest file per group |
| `shortest-duration` | Longest duration per group |
| `worst-resolution` | Highest resolution per group |
| `100-percent-only` | Only acts on 100% identical groups |

> **Note:** Automatic deletion is not recommended. Always review results with `--dry-run` first.

---

# Web UI

The Web UI runs as a local web server and is accessed from your browser. It is designed for headless machines, NAS devices, and remote management.

> **Security note:** The Web UI is password-protected but intended for local/Docker use only. Do not expose it to the internet.

### Authentication

On first launch, a random password is generated and printed to the console:

```
============================================
  Web UI password:  aB3xK9mQ7p
============================================
```

Enter this password in your browser to log in. A "Remember me" cookie keeps you logged in for 30 days.

**Docker users:** Run `docker logs vdf-web` to see the password.

| Environment variable | Description |
|---------------------|-------------|
| `VDF_WEB_PASSWORD` | Set your own password instead of the auto-generated one |
| `VDF_WEB_AUTH=false` | Disable authentication entirely |

### Requirements

FFmpeg and FFprobe are required. When running outside Docker, VDF.Web will attempt to download them automatically on first launch. You can also install them manually via your system package manager or place them on your `PATH`.

### Results

- **They are kept.** Close the browser or restart the server: the groups, your ticks and hidden files are there again. Every open tab shows the same list. A new scan replaces the results when it ends; a scan you stop before it has found anything leaves them alone.
- **Long lists load in parts**, more groups follow as you scroll. The *Select* menu always works on all groups the filter shows, also on those not loaded yet. Before files are deleted, VDF says how many of them have not been on the screen yet and in how many groups no copy would be left. *Show selected only* lists what you have ticked.
- **Only the most similar:** type a percentage into *Min. similarity %* and the list keeps the groups whose files are all at least that similar. It works together with the path filter, and sorting by *Similarity* puts the most similar groups on top.
- **Not a match** takes a group off the list, now and in later scans. *More > Not a match list* shows the marks and takes them back. The marks are shared with the desktop app if both use the same database folder.
- **Compare plays both videos** in step, side by side or on top of each other with a line to drag. One time bar moves both, *Shift B* lines up a copy that starts a moment later, and partial clips are lined up already. A video the browser cannot play is repacked or converted by FFmpeg while it plays, at 720p at most and without writing to the disk. That needs some processor power: *Settings > Playback* turns converting off. While paused, both sides always show the picture of the original file.
- **Keyboard:** J and K move between groups, X ticks all files but the best one, 1 to 9 tick single files. Right click a file for its menu. In the compare window Space plays and pauses, the left and right arrow keys jump between the pictures the scan compared, comma and full stop move a single picture.

### Installation (self-contained archive)

Download `Web-<platform>` from the [releases page](https://github.com/0x90d/videoduplicatefinder/releases/tag/4.2.x) and extract it.

On Linux/macOS:
```bash
chmod +x VDF.Web
./VDF.Web
```

On Windows:
```
VDF.Web.exe
```

Then open **http://localhost:5000** in your browser and enter the password shown in the console.

To change the port:
```bash
ASPNETCORE_URLS=http://+:8080 ./VDF.Web
```

Web settings and login credentials are saved to:
- Windows: `%APPDATA%\VDF\`
- Linux: `~/.config/VDF/` (or `$XDG_CONFIG_HOME/VDF/`)
- macOS: `~/Library/Preferences/VDF/`

The scan database (`ScannedFiles.db`) and the partial clip caches next to it (`PartialClipCache.bin`, `PartialClipCache.interrupted.bin`, `PartialClipVisualCache.bin`, `AiPartialVerifyCache.bin`, `AudioFrames.bin`), the results of the last scan (`web-results.json`, `web-results.review.json`) and the *Not a match* marks (`BlacklistedGroups.json`) are stored next to the executable if that folder is writable; otherwise they fall back to:
- Windows: `%LOCALAPPDATA%\VDF\`
- Linux: `~/.local/state/VDF/` (or `$XDG_STATE_HOME/VDF/`)
- macOS: `~/Library/Application Support/VDF/`

---

# Docker (Web UI)

Docker is the easiest way to run the Web UI on a NAS, home server, or any Linux machine. FFmpeg is included in the image — no separate installation needed.

### Requirements

- [Docker](https://docs.docker.com/get-docker/) installed
- On x64, a CPU with SSE4.2 and POPCNT. For older ones use the image `ghcr.io/0x90d/vdf-web:4.1.1` instead of `latest`, see [Downloads](#downloads)

### Quick start

```bash
docker run -d \
  --name vdf-web \
  -p 8080:8080 \
  -v vdf-db:/root/.config/VDF \
  -v vdf-state:/root/.local/state/VDF \
  -v /path/to/your/media:/media:ro \
  ghcr.io/0x90d/vdf-web:latest
```

`:latest` follows the daily build. To stay on a versioned release, use its number instead, for example `ghcr.io/0x90d/vdf-web:4.1.1`.

Then open **http://localhost:8080** in your browser.
Check the password with `docker logs vdf-web` and enter it to log in.
Inside the Web UI, add `/media` (or whatever path you mounted) as a scan directory.

To delete files from the Web UI, mount the folder without `:ro`. *Move to trash* then moves them to a hidden `.Trash-0` folder at the top of the mounted folder. The space is only freed once you delete that folder's content. *Delete permanently* frees it right away. Where there is no trash, for example on a mounted network share, *Move to trash* leaves the files alone and says so.

To set your own password:
```bash
docker run -d \
  --name vdf-web \
  -p 8080:8080 \
  -e VDF_WEB_PASSWORD=mysecretpassword \
  -v vdf-db:/root/.config/VDF \
  -v vdf-state:/root/.local/state/VDF \
  -v /path/to/your/media:/media:ro \
  ghcr.io/0x90d/vdf-web:latest
```

### docker compose (recommended for permanent installs)

1. Download [`docker-compose.yml`](docker-compose.yml) from this repository.

2. Edit the file and add your media volume mounts. Optionally set your own password:
```yaml
environment:
  - VDF_WEB_PASSWORD=mysecretpassword    # optional — otherwise check docker logs
volumes:
  - /mnt/nas/movies:/mnt/nas/movies:ro
  - /mnt/nas/series:/mnt/nas/series:ro
```

3. Start the service:
```bash
docker compose up -d
```

4. Open **http://localhost:8080** in your browser and enter the password (check `docker logs` if you didn't set one).

5. To update to the latest image:
```bash
docker compose pull && docker compose up -d
```

### Volume reference

| Volume | Purpose |
|--------|---------|
| `/root/.config/VDF` | Settings (`web-settings.json`) and login credentials — mount a named volume here so configuration persists across container updates |
| `/root/.local/state/VDF` | Scan database (`ScannedFiles.db`), results of the last scan and *Not a match* marks — mount a named volume here so they persist across container updates |
| Your media paths | Mount each media directory you want to scan. Read-only (`:ro`) is recommended. |

### Notes

- The container image is built for `linux/amd64` and `linux/arm64` (Raspberry Pi / NAS ARM boards).
- The image is published to [GitHub Container Registry](https://github.com/0x90d/videoduplicatefinder/pkgs/container/vdf-web) and updated automatically on every commit.

---

# Screenshots (outdated)
<img src="https://user-images.githubusercontent.com/46010672/129763067-8855a538-4a4f-4831-ac42-938eae9343bd.png" width="510">

# License
Video Duplicate Finder is licensed under AGPLv3.

The optional AI components are downloaded separately on first use and carry their own licenses: ONNX Runtime (MIT) and the DINOv2-small embedding model (Apache-2.0). Neither is bundled with or linked into the release binaries.

# Credits / Third Party
- [Avalonia](https://github.com/AvaloniaUI/Avalonia)
- [ActiPro Avalonia Controls (Free Edition)](https://github.com/Actipro/Avalonia-Controls)
- [FFmpeg.AutoGen](https://github.com/Ruslan-B/FFmpeg.AutoGen)
- [MemoryPack](https://github.com/Cysharp/MemoryPack)

- [AcoustID.NET by wo80](https://github.com/wo80/AcoustID.NET) — the audio fingerprinting pipeline (Chromaprint-style chroma extraction, FIR smoothing, and fingerprint encoding) used for partial clip detection is derived from this library, licensed under LGPL 2.1

- [ONNX Runtime](https://github.com/microsoft/onnxruntime) (Microsoft, MIT) — inference engine for the optional AI matching feature
- [DINOv2](https://github.com/facebookresearch/dinov2) (Meta AI, Apache-2.0) — the image embedding model behind AI matching, used as the int8-quantized ONNX export from [Xenova/dinov2-small](https://huggingface.co/Xenova/dinov2-small) (mirrored on this repo's [ai-models-v1 release](https://github.com/0x90d/videoduplicatefinder/releases/tag/ai-models-v1))

# Building
- .NET 11.x
- Visual Studio 2026 (18.7) or later is recommended, the .NET 11 SDK needs MSBuild 18.7

# Contributing
- Create a pull request for each addition or fix — do not merge them into one PR
- Unless it refers to an existing issue, write into your pull request what it does
- For larger PRs, open an issue for discussion first
