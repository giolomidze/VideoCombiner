import Foundation

/// Runs a command-line tool without blocking, collecting its output. Cancelling the calling task terminates the
/// process (FFmpeg exits cleanly on SIGTERM) and throws `CancellationError` once it has exited.
public enum ProcessRunner {
    public struct Result: Sendable {
        public var status: Int32
        public var stdout: String
        public var stderr: String
    }

    /// - Parameters:
    ///   - onStdoutLine: called on a background thread for each line FFmpeg writes to stdout (`-progress pipe:1`).
    ///   - onStderrLine: likewise for stderr.
    public static func run(_ executable: URL, _ arguments: [String], qualityOfService: QualityOfService = .userInitiated,
                           onStdoutLine: (@Sendable (String) -> Void)? = nil,
                           onStderrLine: (@Sendable (String) -> Void)? = nil) async throws -> Result {
        try Task.checkCancellation()
        let process = Process()
        process.executableURL = executable
        process.arguments = arguments
        process.qualityOfService = qualityOfService
        process.standardInput = FileHandle.nullDevice
        let stdout = Pipe()
        let stderr = Pipe()
        process.standardOutput = stdout
        process.standardError = stderr

        let out = LineCollector(onLine: onStdoutLine)
        let err = LineCollector(onLine: onStderrLine)

        let status: Int32 = try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Int32, Error>) in
                // Done when the process has exited and both pipes have reached end of file, so no output is lost.
                let group = DispatchGroup()
                group.enter()
                process.terminationHandler = { _ in group.leave() }
                do {
                    try process.run()
                } catch {
                    process.terminationHandler = nil
                    continuation.resume(throwing: error)
                    return
                }
                if Task.isCancelled { process.terminate() } // cancelled while starting
                for (pipe, collector) in [(stdout, out), (stderr, err)] {
                    group.enter()
                    // Blocking reads on their own threads, so a chatty tool never stalls on a full pipe.
                    Thread.detachNewThread {
                        let handle = pipe.fileHandleForReading
                        while case let chunk = handle.availableData, !chunk.isEmpty { collector.append(chunk) }
                        collector.finish()
                        group.leave()
                    }
                }
                group.notify(queue: .global()) { continuation.resume(returning: process.terminationStatus) }
            }
        } onCancel: {
            if process.isRunning { process.terminate() }
        }
        // If the kill won the race, report a cancel, not a tool error.
        try Task.checkCancellation()
        return Result(status: status, stdout: out.text, stderr: err.text)
    }
}

/// Thread-safe output buffer that also reports complete lines.
private final class LineCollector: @unchecked Sendable {
    private let lock = NSLock()
    private var data = Data()
    private var pending = Data()
    private let onLine: (@Sendable (String) -> Void)?

    init(onLine: (@Sendable (String) -> Void)?) {
        self.onLine = onLine
    }

    func append(_ chunk: Data) {
        guard !chunk.isEmpty else { return }
        var lines: [String] = []
        lock.lock()
        data.append(chunk)
        if onLine != nil {
            pending.append(chunk)
            while let newline = pending.firstIndex(where: { $0 == 0x0A || $0 == 0x0D }) {
                let line = pending[pending.startIndex..<newline]
                if !line.isEmpty { lines.append(String(decoding: line, as: UTF8.self)) }
                pending.removeSubrange(pending.startIndex...newline)
            }
        }
        lock.unlock()
        lines.forEach { onLine?($0) }
    }

    func finish() {
        lock.lock()
        let rest = pending
        pending.removeAll()
        lock.unlock()
        if !rest.isEmpty { onLine?(String(decoding: rest, as: UTF8.self)) }
    }

    var text: String {
        lock.lock()
        defer { lock.unlock() }
        return String(decoding: data, as: UTF8.self)
    }
}
