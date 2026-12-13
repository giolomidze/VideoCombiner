import Foundation

/// The FFmpeg build the app runs: `ffmpeg` and `ffprobe` from the same build, side by side.
public struct FFmpegTools: Sendable {
    public var ffmpeg: URL
    public var ffprobe: URL

    public init(ffmpeg: URL, ffprobe: URL) {
        self.ffmpeg = ffmpeg
        self.ffprobe = ffprobe
    }

    /// Tools in `directory` (named `ffmpeg` and `ffprobe`).
    public init(directory: URL) {
        self.init(ffmpeg: directory.appendingPathComponent("ffmpeg"), ffprobe: directory.appendingPathComponent("ffprobe"))
    }

    /// The copies bundled in the app (Contents/Helpers, where Xcode signs them with the app).
    public static func bundled(in bundle: Bundle = .main) -> FFmpegTools {
        FFmpegTools(directory: bundle.bundleURL.appendingPathComponent("Contents/Helpers"))
    }

    public struct MissingToolError: LocalizedError {
        public var url: URL
        public var errorDescription: String? { "\(url.lastPathComponent) wasn't found at \(url.path)." }
    }

    func require(_ url: URL) throws {
        guard FileManager.default.isExecutableFile(atPath: url.path) else { throw MissingToolError(url: url) }
    }
}
