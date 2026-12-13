// swift-tools-version: 6.0
import PackageDescription

// The Mac app's non-UI logic: probing, cut planning and FFmpeg export, ported from the Windows app's C# core so
// both apps cut and join clips the same way. The app (VideoCombiner.xcodeproj) depends on this package; its tests
// run with `swift test`.
let package = Package(
    name: "VideoCombinerCore",
    platforms: [.macOS(.v15)],
    products: [
        .library(name: "VideoCombinerCore", targets: ["VideoCombinerCore"]),
    ],
    targets: [
        .target(name: "VideoCombinerCore"),
        .testTarget(name: "VideoCombinerCoreTests", dependencies: ["VideoCombinerCore"]),
    ]
)
