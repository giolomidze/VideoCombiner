# VideoCombiner

VideoCombiner is a Windows desktop app (C#, WPF, .NET 8) that joins multiple video files into one using FFmpeg.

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
- Previews the combined video before you save it. **Build Preview** runs the same lossless join into a temporary
  file and plays it in the app. You get play/pause, seeking, volume, and a clip strip showing where each clip
  starts; click a clip to jump to it. Because the preview is the real join, a broken concat shows up there first.

## Limitations

- **Clips must share the same encoding.** Videos are joined with `-c copy` (no re-encoding), so every clip needs the
  same codec, resolution and frame rate. This is typical of clips from the same camera or export preset. Mixing
  containers or codecs (for example, a `.webm` with a `.mov`) will usually fail or produce a broken file.
- **Only MOV output keeps extra tracks and metadata.** Other containers keep one video and one audio track, and drop
  the timecode and camera metadata.
- **Metadata comes from the first clip.** Per-clip metadata (for example each clip's own location) isn't merged.
- **Windows only**, because it uses WPF.
- **The preview takes temporary disk space**, about the size of the combined video, in
  `%TEMP%\VideoCombiner\session-<process id>`. It's deleted when the list changes, when you rebuild the preview, and
  when you close the app. If the app is killed (or stopped from the debugger), the next launch deletes the leftover
  folder.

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
4. Optionally, click **Build Preview** to watch the combined result. Changing the list discards the preview; build it
   again to see the new order.
5. Click **Combine Videos**.
6. Choose a location, file name and format for the output. The default is `combined_video` with your clips' shared
   extension (for example `combined_video.mov` for a batch of `.MOV` files), or `.mp4` if they differ.
7. Wait for the progress bar to finish. A confirmation appears when it's done, and the list is cleared.

## Tests

Tests live in `tests/VideoCombinerGUI.Tests` and use xUnit v3.

```
dotnet test VideoCombinerGUI.sln
```

The suite includes integration tests that generate short clips with the bundled FFmpeg and combine, cancel and
preview them. They are tagged `Category=Integration` and skip themselves if `external/ffmpeg.exe` is missing. The
LibVLC player UI has no automated tests. To run only the fast unit
tests:

```
dotnet test VideoCombinerGUI.sln --filter "Category!=Integration"
```

## Project structure

| Path                      | Purpose                                                     |
|---------------------------|-------------------------------------------------------------|
| `MainWindow.xaml(.cs)`    | UI: drag-and-drop list, progress bar, combine button, player |
| `VideoCombiner.cs`        | Core logic: probes durations, runs FFmpeg, reports progress |
| `PreviewService.cs`       | Builds the temporary preview file and deletes it            |
| `PreviewTimeline.cs`      | Maps clips onto the combined timeline (clip strip, labels)  |
| `OutputFormat.cs`         | Output container choices and the default format for a batch |
| `FFmpegProgressParser.cs` | Parses FFmpeg `time=` output into a progress percentage     |
| `external/ffmpeg.exe`     | Bundled FFmpeg binary                                       |
| `external/ffprobe.exe`    | Bundled FFprobe (clip durations), from the same build       |
| `.vscode/`                | VS Code launch config (F5) and build/test tasks             |
| `tests/`                  | xUnit test project                                          |
| `REQUIREMENTS.md`         | Functional and non-functional requirements                  |

## Dependencies

- [FFmpeg](https://ffmpeg.org/) for video processing (bundled)
- [FFprobe](https://ffmpeg.org/ffprobe.html) for reading clip durations (bundled). The concat demuxer starts each clip
  where the previous one's duration ends, and ffprobe reads that same duration, so the preview's clip strip and the
  progress bar match the combined video exactly
- [LibVLCSharp](https://github.com/videolan/libvlcsharp) (NuGet `LibVLCSharp.WPF`) and libvlc (NuGet
  `VideoLAN.LibVLC.Windows`) for the preview player. Both are LGPL-2.1-or-later.

## Contributing

Contributions are welcome! Please run `dotnet test` before opening a pull request.
