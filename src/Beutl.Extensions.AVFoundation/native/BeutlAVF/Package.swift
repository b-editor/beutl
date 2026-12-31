// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "BeutlAVF",
    platforms: [.macOS(.v12)],
    products: [
        .library(
            name: "BeutlAVF",
            type: .dynamic,
            targets: ["BeutlAVF"]
        )
    ],
    targets: [
        .target(
            name: "CBeutlAVFTypes",
            path: "Sources/CBeutlAVFTypes",
            publicHeadersPath: "include"
        ),
        .target(
            name: "CBeutlAVFShim",
            path: "Sources/CBeutlAVFShim",
            publicHeadersPath: "include",
            linkerSettings: [.linkedFramework("AVFoundation"), .linkedFramework("VideoToolbox")]
        ),
        .target(
            name: "BeutlAVF",
            dependencies: ["CBeutlAVFTypes", "CBeutlAVFShim"],
            path: "Sources/BeutlAVF"
        ),
        .testTarget(
            name: "BeutlAVFTests",
            dependencies: ["BeutlAVF"],
            path: "Tests/BeutlAVFTests"
        )
    ]
)
