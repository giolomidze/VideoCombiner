import Foundation

/// Output container choices.
public struct OutputFormat: Hashable, Sendable, Identifiable {
    public let fileExtension: String
    public let label: String

    public var id: String { fileExtension }

    public static let mp4 = OutputFormat(fileExtension: "mp4", label: "MP4")
    public static let all: [OutputFormat] = [
        .mp4,
        OutputFormat(fileExtension: "mov", label: "MOV"),
        OutputFormat(fileExtension: "mkv", label: "MKV"),
        OutputFormat(fileExtension: "avi", label: "AVI"),
        OutputFormat(fileExtension: "webm", label: "WebM"),
    ]

    /// Input extensions the app accepts.
    public static let inputExtensions: Set<String> = ["mp4", "avi", "mkv", "webm", "mov"]

    public static func isSupportedInput(_ path: String) -> Bool {
        inputExtensions.contains((path as NSString).pathExtension.lowercased())
    }

    /// The inputs' shared format when they all have the same supported extension; otherwise MP4.
    public static func defaultFormat(for inputs: [String]) -> OutputFormat {
        let extensions = Set(inputs.map { ($0 as NSString).pathExtension.lowercased() })
        if extensions.count == 1, let format = all.first(where: { $0.fileExtension == extensions.first }) {
            return format
        }
        return .mp4
    }
}
