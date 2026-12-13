# VideoCombiner

VideoCombiner joins multiple video files into one using FFmpeg. It comes as two native apps that cut and join clips
the same way:

- **Windows:** C#, WPF, .NET 8 (repository root)
- **macOS:** Swift, SwiftUI and AVFoundation, in [`mac/`](#macos-app)

## Features

- Drag and drop video files onto the window to queue them (files already in the list are skipped)
- Reorder the list with the ↑/↓ buttons or by dragging items, and remove items with ✕
- Accepts `.mp4`, `.avi`, `.mkv`, `.webm` and `.mov` files
- Joins clips with FFmpeg's concat demuxer without re-encoding, so it's fast and lossless
- Lets you choose the output container (MP4, MOV, MKV, AVI, WebM). It defaults to the format your clips share, or MP4
  if they differ
- MOV output keeps all video and audio tracks, the timecode, and the first clip's metadata (creation time, camera
  make/model, location), so combining iPhone or camera `.MOV` clips into `.mov` keeps that data
- Shows progress while combining
- Shows the whole sequence on one timeline: a block per clip, the playhead, and keyframe ticks. Play it straight
  through, cuts included; when paused you see the exact frame under the playhead
- Warns when a clip can't be joined with the others (different codec, resolution, pixel format or audio codec) and
  refuses to combine them, instead of writing a broken file
- Cuts clips: trim a clip's start and end, or split it into pieces and remove the parts you don't want. Two modes,
  chosen per clip:
  - **Snap (lossless, default):** cut points sit on keyframes (ticks on the seek bar), so nothing is re-encoded.
    The start moves back and the end moves forward to the nearest keyframe, so you may keep up to one keyframe
    interval (often 1–2 s) more than you marked, never less.
  - **Precise (H.264 and HEVC, including iPhone):** cuts on the exact frame. When you combine, choose how:
    - **Full (default):** re-encodes everything into one uniform file (`hvc1` for HEVC). Most compatible, slower.
    - **Fast:** re-encodes only the frames between a cut and the nearest keyframe and copies the rest. Decoder settings
      then change inside the file (HEVC uses `hev1`), which some players, notably Apple's, may not play.
- A combine can be cancelled, and the output file is replaced only once the new one is complete

## Limitations

- **Clips must share the same encoding.** Videos are joined with `-c copy` (no re-encoding), so every clip needs the
  same codec, resolution and frame rate. This is typical of clips from the same camera or export preset. Mixing
  containers or codecs (for example, a `.webm` with a `.mov`) will usually fail or produce a broken file.
- **Only MOV output keeps extra tracks and metadata.** Other containers keep one video and one audio track, and drop
  the timecode and camera metadata.
- **Scrubbing uses temporary disk space** for small copies of each clip's frames (deleted when the app closes). Right
  after adding a clip, dragging shows the nearest keyframe (marked ≈) until every frame is prepared; an NVIDIA GPU makes
  that about three times faster. Clips over 18,000 frames (5 minutes at 60 fps) scrub on
  every 2nd frame or fewer; the exact frame appears when you stop.
- **Playback is a preview.** It plays the source files piece by piece, so there can be a short hitch between pieces that
  isn't in the combined file.
- **Metadata comes from the first clip.** Per-clip metadata (for example each clip's own location) isn't merged.
- **Precise needs 8- or 10-bit 4:2:0 H.264 or HEVC.** Re-encoding drops Dolby Vision data; HDR (HLG/HDR10 color) stays.
- **Snap on open-GOP HEVC** (iPhone footage): splitting a clip and keeping both halves shows one frame twice at the
  split, because the frames before a keyframe are stored after it. Deleting either half leaves no repeat.
- **Open-GOP H.264, and open-GOP HEVC in MKV:** Snap goes back to a keyframe that can start cleanly, which may be
  further away.
- **Cut ends with B-frames.** Audio stops where the video's last kept frame is decoded, so the very end of a cut piece
  can lose a few tens of milliseconds of audio.

## Prerequisites

- Windows
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer (to build), or the .NET 8 Desktop Runtime
  (to run a prebuilt copy)

FFmpeg is included at `external/ffmpeg.exe` and `external/ffprobe.exe` (the same gyan.dev build,
`2024-08-01-git-bcf08c1171-essentials`), and the build copies both next to the app, so you don't need to install it.
The video player (libvlc) comes from NuGet and is copied to `libvlc\win-x64` and `libvlc\win-arm64` on build, so VLC
doesn't need to be installed either.

## Build and run

From the repository root:

```
dotnet run --project VideoCombinerGUI.csproj
```

Name the project explicitly: the solution contains both the app and its tests, so a bare `dotnet run` can't tell
which one to start.

Alternatively, open `VideoCombinerGUI.sln` in Visual Studio or Rider, set **VideoCombinerGUI** as the startup
project, and run it. A build places the executable at `bin\Debug\net8.0-windows\VideoCombinerGUI.exe`.

In VS Code (with the C# Dev Kit extension), press **F5** to build and debug the app. **Ctrl+Shift+B** runs the
`build` task, and the `test` task (Terminal > Run Task) runs the test suite.

## Usage

1. Launch the application.
2. Drag and drop video files onto the list.
3. Arrange them in the order you want: use ↑/↓ or drag an item onto another to move it, and ✕ to remove it.
4. Optionally, edit. Edits act on the piece under the playhead (the one outlined on the timeline):
   - Move with the timeline, the slider, the frame buttons (← →) or **Keyframe** (Shift+← →). Space plays and pauses.
   - **Split** (S) cuts the piece in two; **Delete piece** (Delete) removes the one under the playhead.
   - **Trim start here** (I) and **Trim end here** (O) cut away what's before or after the playhead.
   - **Snap** / **Precise** sets how the piece is cut. **Reset piece** removes its trims, **Undo** (Ctrl+Z) steps back.
5. Click **Combine Videos**.
6. Choose a location, file name and format for the output. The default is `combined_video` with your clips' shared
   extension (for example `combined_video.mov` for a batch of `.MOV` files), or `.mp4` if they differ.
7. Wait for the progress bar to finish. A confirmation appears when it's done, and the list is cleared.

## Tests

Tests live in `tests/VideoCombinerGUI.Tests` and use xUnit v3.

```
dotnet test VideoCombinerGUI.sln
```

The suite includes integration tests that generate short clips with the bundled FFmpeg and combine, cancel and cut
them. Cut tests use H.264, closed- and open-GOP HEVC, MKV and camera-style MOV sources and check exact frame
counts and a clean decode. They are tagged `Category=Integration` and skip themselves if `external/ffmpeg.exe` is
missing. The LibVLC player UI has no automated tests. To run only the fast unit tests:

```
dotnet test VideoCombinerGUI.sln --filter "Category!=Integration"
```

## Project structure

| Path                      | Purpose                                                     |
|---------------------------|-------------------------------------------------------------|
| `MainWindow.xaml(.cs)`    | UI: clip list, player, timeline and editing                 |
| `VideoCombiner.cs`        | Core logic: plans cuts, runs FFmpeg, reports progress       |
| `ClipEntry.cs`            | A list entry: source file, cut points and cut mode          |
| `CutPlanner.cs`           | Turns cut points into stream-copied and re-encoded pieces   |
| `ConcatList.cs`           | Writes the concat demuxer's file list                       |
| `PreciseExport.cs`        | FFmpeg arguments for copied and re-encoded pieces           |
| `HevcSplice.cs`           | Marks a cut HEVC piece's first keyframe as a splice point   |
| `MediaProbe.cs`, `SourceInfo.cs` | Reads durations, keyframes and stream info with ffprobe |
| `Sequence.cs`             | The clips end to end: timeline/source mapping, frame steps  |
| `TimelineLayout.cs`       | Timeline placement and time formatting                      |
| `FrameGrabber.cs`         | Decodes the exact frame shown while paused                  |
| `ScrubProxy.cs`           | Small copies of a clip's frames for instant scrubbing       |
| `OutputFormat.cs`         | Output container choices and the default format for a batch |
| `FFmpegProgressParser.cs` | Parses FFmpeg `time=` output into a progress percentage     |
| `external/ffmpeg.exe`     | Bundled FFmpeg binary                                       |
| `external/ffprobe.exe`    | Bundled FFprobe (clip durations), from the same build       |
| `.vscode/`                | VS Code launch config (F5) and build/test tasks             |
| `tests/`                  | xUnit test project                                          |
| `REQUIREMENTS.md`         | Functional and non-functional requirements                  |

## Dependencies

- [FFmpeg](https://ffmpeg.org/) for video processing (bundled)
- [FFprobe](https://ffmpeg.org/ffprobe.html) for reading clip durations and keyframes (bundled). The concat demuxer
  starts each clip where the previous one's duration ends, and ffprobe reads that same duration, so the timeline
  and the progress bar match the combined video exactly
- [LibVLCSharp](https://github.com/videolan/libvlcsharp) (NuGet `LibVLCSharp.WPF`) and libvlc (NuGet
  `VideoLAN.LibVLC.Windows`) for playback. Both are LGPL-2.1-or-later.

## macOS app

A native Mac app in `mac/`, built with SwiftUI and AVFoundation. It has the same features as the Windows app: the
clip list, timeline, Snap and Precise cuts, Full and Fast export, output formats and MOV metadata.

- **Core:** `mac/Sources/VideoCombinerCore` is a Swift port of the Windows app's core (cut planning, probing, export
  arguments, combining), with the same rules and tests. It's a Swift package, so it builds and tests without Xcode's
  UI.
- **Preview:** AVFoundation plays the timeline as one composition, so playback runs straight through cuts with no hitch
  between pieces, and paused seeks show the exact frame. That replaces VLC, the frame grabber and the scrub proxies.
  Files AVFoundation can't open (MKV, WebM, AVI) play from a preview copy that FFmpeg makes in the background: remuxed
  for H.264/HEVC, otherwise re-encoded with VideoToolbox. Preview copies are deleted when the app quits.
- **FFmpeg is bundled, as on Windows:** `mac/external/ffmpeg` and `ffprobe` are a static arm64 build (FFmpeg 9.1 by
  Martin Riedl, with libx264 and libx265). The build signs them into `Video Combiner.app/Contents/Helpers`.
  `mac/scripts/fetch-ffmpeg.sh` downloads them again and checks pinned SHA-256 sums.

Requirements: macOS 15 or newer on Apple silicon, and Xcode 16 or newer to build.

### Build and run

Open `mac/VideoCombiner.xcodeproj` in Xcode and run the **VideoCombiner** scheme, or from the terminal:

```
xcodebuild -project mac/VideoCombiner.xcodeproj -scheme VideoCombiner -configuration Release build
```

Builds are signed to run locally. To distribute, set your team under Signing & Capabilities, then archive and
notarize. The hardened runtime is already on.

### Shortcuts

Space plays and pauses. ← → step frames and ⇧← ⇧→ step keyframes. S splits, I trims the start, O trims the end,
Delete removes the piece, ⌘Z undoes, ⌘O adds clips and ⌘E combines. Every command is also in the **Clip** and
**Playback** menus. Videos can be dropped on the list, opened with the app from Finder, or dropped on its Dock icon.

### Tests

```
cd mac
swift test
```

Integration tests need FFmpeg. They use `mac/external` by default, or a folder given in `VIDEOCOMBINER_FFMPEG_DIR`
(for example `VIDEOCOMBINER_FFMPEG_DIR=/opt/homebrew/bin swift test`), and skip when neither has it. They are the
Windows suite's frame-exact checks: Snap, Precise Full and Precise Fast on H.264, closed-GOP HEVC and iPhone-style
open-GOP 10-bit HEVC, plus MOV tracks, timecode and metadata, cancellation, and refusing mismatched clips.

### Mac project structure

| Path                               | Purpose                                                       |
|------------------------------------|---------------------------------------------------------------|
| `mac/VideoCombiner.xcodeproj`      | The app target; `App/` is a synchronized folder               |
| `mac/App/EditorModel.swift`        | The editor: clip list, timeline, playhead, edits, undo, combine |
| `mac/App/PreviewPlayer.swift`      | AVFoundation preview, frame-exact seeking, preview copies     |
| `mac/App/*View.swift`, `TimelineStrip.swift` | SwiftUI views                                       |
| `mac/Package.swift`, `mac/Sources/VideoCombinerCore` | Core logic (Swift package)                  |
| `mac/Tests/VideoCombinerCoreTests` | Unit and FFmpeg integration tests (Swift Testing)             |
| `mac/external/`                    | Bundled `ffmpeg` and `ffprobe`                                |
| `mac/scripts/fetch-ffmpeg.sh`      | Downloads and verifies the bundled FFmpeg                     |
| `mac/Support/Info.plist`           | Document types for "Open With" (merged with build settings)   |

## Contributing

Contributions are welcome! Please run `dotnet test` (Windows) or `swift test` in `mac/` before opening a pull
request.
