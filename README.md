# Video Repairer

A .NET 10 tool that diagnoses and repairs broken video files. The input file is never modified; the result is written beside it as `<name>.repaired.<ext>`.

| Problem | What it does | Needs |
| --- | --- | --- |
| MP4/MOV with no index (recording interrupted, `moov` missing or cut off) | Scans the raw media data for H.264/H.265 frames and audio, then builds a new file | A healthy reference file from the same device; ffmpeg to produce the final file |
| Truncated files, broken seeking, wrong duration, missing AVI/MKV index (MP4, MOV, MKV, WebM, AVI, TS, FLV, WMV, ...) | Lossless stream copy into a fresh container | ffmpeg |
| Damage a stream copy cannot fix | Decodes what is readable and re-encodes it (`--reencode`) | ffmpeg |

## Setup

```
winget install Gyan.FFmpeg        # ffmpeg + ffprobe; or pass --ffmpeg <path>, or set VIDEOREPAIRER_FFMPEG
dotnet build
```

## Usage

```
dotnet run --project src/VideoRepairer.Cli -- diagnose broken.mp4
dotnet run --project src/VideoRepairer.Cli -- repair broken.mp4 --reference good.mp4 --verify
```

`diagnose <file> [--json]` reports the container, its box structure and what is wrong. It works without ffmpeg.

`repair <files...>` options:

| Option | Meaning |
| --- | --- |
| `-r, --reference <file>` | A playable file recorded by the same device with the same settings. Supplies the codec parameters that were lost with the index. |
| `-o, --output <file>` | Output path (single input only). |
| `--reencode` | Fall back to a slow, lossy re-encode if a stream copy does not produce a valid file. |
| `--verify` | Decode the whole output afterwards and report the number of decode errors. |
| `--fps <rate>` | Frame rate for rebuilt files, e.g. `30` or `30000/1001`. Overrides the reference. |
| `--keep-streams` | Keep the extracted `.h264`/`.h265` and `.aac` streams beside the output. |
| `--force` | Overwrite existing outputs. |
| `--ffmpeg <path>` | ffmpeg executable or its directory. |

Exit codes: `0` repaired, `1` failed, `2` usage error or ffmpeg missing.

Without ffmpeg, an index rebuild still saves the extracted elementary streams (`.h264`/`.h265`, `.aac`), which VLC can play.

## Limits

- Rebuilding an unfinalized MP4/MOV needs a reference file, unless the stream carries its own SPS/PPS (some screen recorders do).
- The reference may have a different frame size than the broken file (common with screen and window recorders): for H.264 the real size is detected automatically by trial decoding. Other differences in encoder settings are not handled.
- Video with B-frames is recovered, but their display order is stored in the lost index, so playback can stutter until the file is re-encoded.
- An index rebuild needs free disk space for the output (about the size of the broken file) on the output drive.
- Only H.264 and H.265 video is recovered from index-less files; audio is recovered for AAC and PCM.
- The original timestamps are stored in the lost index. Rebuilt files get a constant frame rate, so variable-frame-rate recordings (many phones) can drift out of sync with their audio.
- AAC frames carry no length, so their boundaries are inferred from patterns in the reference. Brief audio glitches are possible, and if nothing can be identified the output is video-only.
- With PCM audio, any other data stored between video chunks (timecode, telemetry) ends up in the audio as noise.

## Layout

- `src/VideoRepairer.Core`: the library. `Repair/RepairEngine.cs` is the entry point; `Mp4/` holds the box parser, media-data scanner and audio splitter; `Ffmpeg/` wraps the external tools.
- `src/VideoRepairer.Cli`: the `videorepair` command line.
- `tests/VideoRepairer.Tests`: unit tests on synthetic MP4s, plus end-to-end tests that run only when ffmpeg is installed.
