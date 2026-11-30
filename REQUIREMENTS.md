# VideoCombinerGUI - Requirements Document

## 1. Introduction/Overview

### 1.1 Purpose
VideoCombinerGUI is a desktop application that enables users to combine multiple video files into a single output video file. The application provides an intuitive graphical interface for video merging operations using FFmpeg as the underlying video processing engine.

### 1.2 Target Users
- End users who need to merge multiple video clips into a single video file
- Users who prefer a simple, graphical interface over command-line tools
- Users who require real-time progress feedback during video processing

### 1.3 High-Level Description
The application allows users to add multiple video files through a drag-and-drop interface, arrange them in a desired order, and combine them into a single output file. The process includes real-time progress tracking and error handling to provide a smooth user experience.

## 2. Functional Requirements

### 2.1 Video File Input
- **FR-1.1**: The application shall support drag-and-drop functionality for adding video files to the video list
- **FR-1.2**: The application shall validate file extensions to ensure only supported video formats are added
- **FR-1.3**: The application shall support adding multiple video files in a single operation
- **FR-1.4**: The application shall display all added video files in a list view
- **FR-1.5**: The application shall maintain the order of videos as added by the user for sequential combining
- **FR-1.6**: The application shall ignore a video file that is already in the list
- **FR-1.7**: The application shall let the user reorder videos with move up/down buttons or by dragging items within the list
- **FR-1.8**: The application shall let the user remove an individual video from the list

### 2.2 Video Format Support
- **FR-2.1**: The application shall support the following video formats:
  - MP4 (.mp4)
  - AVI (.avi)
  - MKV (.mkv)
  - WebM (.webm)
  - MOV (.mov)
- **FR-2.2**: The application shall reject files with unsupported extensions
- **FR-2.3**: The application shall let the user choose the output container (MP4, MOV, MKV, AVI, WebM); it defaults to the input files' shared format, or MP4 when they differ
- **FR-2.4**: When the output is MOV, the application shall keep all video and audio tracks, the timecode track, and the first input's container metadata

### 2.3 Video Combination Functionality
- **FR-3.1**: The application shall combine multiple video files sequentially into a single output file
- **FR-3.2**: The application shall use FFmpeg's concat demuxer for efficient video combination
- **FR-3.3**: The application shall preserve video quality by using stream copy (no re-encoding); input videos must therefore share the same codec, resolution and frame rate, and mismatched inputs cause processing to fail
- **FR-3.4**: The application shall calculate total duration of all input videos before processing, reading each duration with FFprobe
- **FR-3.5**: The application shall create a temporary file list for FFmpeg processing
- **FR-3.6**: The application shall clean up temporary files after processing completes

### 2.4 Progress Tracking
- **FR-4.1**: The application shall display real-time progress percentage during video processing
- **FR-4.2**: The application shall parse FFmpeg progress output to calculate progress percentage
- **FR-4.3**: The application shall display progress in a progress bar component
- **FR-4.4**: The application shall display progress as a percentage with two decimal places
- **FR-4.5**: The application shall update progress based on processed video time relative to total duration
- **FR-4.6**: The application shall reset progress display after completion

### 2.5 Output File Management
- **FR-5.1**: The application shall prompt the user to select output file location and name
- **FR-5.2**: The application shall provide a file save dialog with a filter for each supported output format, preselecting the default format
- **FR-5.3**: The application shall set a default output filename of "combined_video" with the default format's extension
- **FR-5.4**: The application shall validate that at least one video file is selected before allowing combination
- **FR-5.5**: The application shall clear the video list after successful combination
- **FR-5.6**: The application shall overwrite an existing output file once the user has confirmed the overwrite in the save dialog

### 2.6 Error Handling
- **FR-6.1**: The application shall validate that FFmpeg executable exists before processing
- **FR-6.2**: The application shall display error messages to the user when processing fails
- **FR-6.3**: The application shall handle exceptions during video file reading gracefully
- **FR-6.4**: The application shall display warnings when no videos are selected for combination
- **FR-6.5**: The application shall validate FFmpeg exit codes and report errors appropriately
- **FR-6.6**: The application shall re-enable the combine button after processing completes or fails

### 2.7 Sequence Playback
- **FR-7.1**: The application shall show all clips end to end on one timeline as soon as they have been read
- **FR-7.2**: The application shall play the sequence straight through, applying every cut, without building a file first
- **FR-7.3**: While paused, the application shall show the exact frame under the playhead
- **FR-7.7**: Moving the playhead shall show its frame immediately, using small copies of the clip's frames prepared in the background, and replace it with the full-quality frame when the playhead rests
- **FR-7.4**: Each piece shall be placed at its exact start in the combined video
- **FR-7.5**: Playback shall not show frames that have been cut away
- **FR-7.6**: The application shall mark clips that can't be joined with the first one, explain why, and refuse to combine them

### 2.8 Cutting
- **FR-8.1**: The user shall be able to set a start and an end point for each clip in the list; the frame shown when the end is set is the last one kept
- **FR-8.2**: The user shall be able to split a clip at the playhead into two list entries for the same file; removing a piece cuts it out
- **FR-8.3**: Each clip shall have a cut mode: Snap (default) or Precise
- **FR-8.4**: Snap cuts shall not re-encode: the start moves back to a keyframe a piece can start at, and the end forward to a keyframe boundary when the video has B-frames (exact otherwise). Open-GOP HEVC in MP4/MOV shall be supported
- **FR-8.5**: Precise cuts shall be frame-accurate for 8- and 10-bit 4:2:0 H.264 and HEVC, exported by re-encoding everything (Full, default) or only the frames near cuts (Fast); the reason shall be visible when a choice isn't available
- **FR-8.9**: Combining shall be cancellable, and shall replace an existing output file only once the new one is complete
- **FR-8.6**: Playback and the combined output shall apply every clip's cuts, and the timeline shall show each piece's cut length
- **FR-8.8**: Edits shall act on the piece under the playhead and be undoable
- **FR-8.7**: Cuts shall preserve the MOV behaviour of FR-2.4 (all tracks, timecode, first clip's metadata)

## 3. Technical Requirements

### 3.1 Platform and Technology Stack
- **TR-1.1**: The application shall be built using .NET 8.0 framework
- **TR-1.2**: The application shall use WPF (Windows Presentation Foundation) for the user interface
- **TR-1.3**: The application shall target Windows platform (.NET 8.0-windows)
- **TR-1.4**: The application shall use C# programming language

### 3.2 Dependencies
- **TR-2.1**: The application requires FFmpeg executables (ffmpeg.exe and ffprobe.exe, from the same build) to be present in the `external` folder
- **TR-2.2**: The application shall read clip durations, keyframes (packet flag `K`) and stream info with FFprobe, printed with `-unit`
- **TR-2.3**: The application shall use LibVLCSharp (`LibVLCSharp.WPF`) with the native libvlc package (`VideoLAN.LibVLC.Windows`) for playback
- **TR-2.4**: The application shall have no third-party dependencies beyond FFmpeg/FFprobe and LibVLCSharp/libvlc

### 3.3 File Format Support
- **TR-3.1**: Input formats: MP4, AVI, MKV, WebM, MOV
- **TR-3.2**: Output formats: MP4, MOV, MKV, AVI, WebM (default: inputs' shared format, else MP4)
- **TR-3.3**: The application shall join pieces with FFmpeg's concat demuxer. In MP4/MOV, copied pieces are cut by packet timestamps and, for open-GOP HEVC, marked as splice points; other containers use `inpoint`/`outpoint`/`duration`. Full exports use the trim and concat filters

### 3.4 Process Management
- **TR-4.1**: The application shall execute FFmpeg as a separate process
- **TR-4.2**: The application shall redirect FFmpeg standard output and error streams
- **TR-4.3**: The application shall monitor FFmpeg process exit codes
- **TR-4.4**: The application shall use async/await pattern for non-blocking operations
- **TR-4.5**: The application shall properly dispose of process resources

## 4. User Interface Requirements

### 4.1 Main Window Layout
- **UI-1.1**: The application shall display a main window titled "Video Combiner"
- **UI-1.2**: The main window shall have a default size of 1200x760 pixels and a minimum size of 900x520
- **UI-1.3**: The window shall have two resizable columns separated by a splitter:
  - Left: video list (expandable), progress display and the Combine button
  - Right: the player, the timeline and the editing controls

### 4.2 Video List Display
- **UI-2.1**: The application shall display added video files in a ListBox component
- **UI-2.2**: The ListBox shall support drag-and-drop operations
- **UI-2.3**: The ListBox shall display each entry's file name and cut range, trimmed with an ellipsis when too long, with the full path in a tooltip
- **UI-2.4**: The ListBox shall have margins for proper spacing
- **UI-2.5**: Each list item shall show Move Up (↑), Move Down (↓) and Remove (✕) buttons with tooltips
- **UI-2.6**: The Move Up button shall be disabled on the first item and the Move Down button on the last item
- **UI-2.7**: The user shall be able to reorder items by dragging one item onto another

### 4.3 Progress Indicator
- **UI-3.1**: The application shall display a progress bar with range 0-100
- **UI-3.2**: The progress bar shall have a height of 20 pixels
- **UI-3.3**: The application shall display progress text showing current percentage
- **UI-3.4**: Progress text format: "Processing: X.XX%"
- **UI-3.5**: Progress indicators shall be horizontally aligned to the left

### 4.4 Action Buttons
- **UI-4.1**: The application shall provide a "Combine Videos" button
- **UI-4.2**: The button shall be disabled during video processing
- **UI-4.3**: The button shall have appropriate padding (10,5) for visual appeal
- **UI-4.4**: The button shall be enabled after processing completes or fails

### 4.5 Player and Timeline
- **UI-5.1**: The timeline shall show one block per piece with its name and source range, a gap at every cut, the playhead in red, and the current piece outlined; pieces of one file share a color and clips that don't match are red
- **UI-5.2**: The timeline shall share the seek slider's scale; slider ticks mark keyframes
- **UI-5.3**: The panel shall provide play/pause, frame and keyframe steps, volume, and a time label with milliseconds
- **UI-5.4**: The panel shall provide Split, Trim start, Trim end, Delete piece, Reset piece, Undo and Snap/Precise, with keyboard shortcuts; the status line shall say when a cut moved to a keyframe
- **UI-5.5**: WPF content over the video shall be placed in the VideoView's overlay content

## 5. Non-Functional Requirements

### 5.1 Performance Requirements
- **NFR-1.1**: The application shall process videos without blocking the UI thread
- **NFR-1.2**: Progress updates shall be reflected in the UI within 500ms intervals
- **NFR-1.3**: The application shall use stream copy mode to minimize processing time
- **NFR-1.4**: File list operations shall be performed asynchronously

### 5.2 Usability Requirements
- **NFR-2.1**: The application shall provide clear visual feedback during all operations
- **NFR-2.2**: Error messages shall be user-friendly and informative
- **NFR-2.3**: The interface shall be intuitive for users without technical expertise
- **NFR-2.4**: The application shall prevent invalid operations (e.g., combining without videos)

### 5.3 Reliability Requirements
- **NFR-3.1**: The application shall handle file access errors gracefully
- **NFR-3.2**: The application shall ensure temporary files are cleaned up even on errors
- **NFR-3.3**: The application shall validate FFmpeg executable availability before use
- **NFR-3.4**: The application shall recover UI state after processing errors

### 5.4 Maintainability Requirements
- **NFR-4.1**: Code shall follow separation of concerns (UI logic vs. business logic)
- **NFR-4.2**: The application shall use event-driven architecture for progress updates
- **NFR-4.3**: Error handling shall be centralized and consistent
- **NFR-4.4**: Core (non-UI) logic shall be covered by automated tests (xUnit, `tests/VideoCombinerGUI.Tests`), including an FFmpeg integration test

## 6. Installation and Deployment Requirements

### 6.1 Distribution
- **IDR-1.1**: The application shall include the FFmpeg and FFprobe executables in the deployment package
- **IDR-1.2**: The FFmpeg and FFprobe executables shall be located in the `external` folder relative to the application executable
- **IDR-1.3**: The application shall automatically copy FFmpeg and FFprobe to the output directory during build
- **IDR-1.4**: The build shall copy the x64 and arm64 libvlc binaries (from the `VideoLAN.LibVLC.Windows` package) to `libvlc\win-<arch>`; the x86 copy is turned off

### 6.2 Prerequisites
- **IDR-2.1**: Users must have the .NET 8.0 Desktop Runtime installed
- **IDR-2.2**: The application requires Windows operating system

## 7. Future Enhancements (Out of Scope)

The following features are considered for future versions but are not part of the current requirements:
- Video quality/encoding options
- Batch processing capabilities

