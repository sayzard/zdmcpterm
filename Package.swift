// swift-tools-version: 6.2
import PackageDescription

let package = Package(
    name: "zdmcpterm",
    defaultLocalization: "en",
    platforms: [
        .macOS(.v14),
    ],
    products: [
        .library(name: "ZDMCPTermCore", targets: ["ZDMCPTermCore"]),
        .executable(name: "zdmcpterm", targets: ["ZDMCPTermApp"]),
        .executable(name: "zdmcpterm-mcp", targets: ["zdmcpterm-mcp"]),
    ],
    dependencies: [
        .package(url: "https://github.com/Lakr233/libghostty-spm.git", branch: "main"),
    ],
    targets: [
        .target(
            name: "CPTYHelper",
            path: "Sources/CPTYHelper",
            publicHeadersPath: "include"
        ),
        .target(
            name: "ZDMCPTermCore",
            dependencies: ["CPTYHelper"],
            path: "Sources/ZDMCPTermCore",
            resources: [
                .process("Resources"),
            ]
        ),
        .executableTarget(
            name: "ZDMCPTermApp",
            dependencies: [
                "ZDMCPTermCore",
                .product(name: "GhosttyTerminal", package: "libghostty-spm"),
                .product(name: "GhosttyTheme", package: "libghostty-spm"),
            ],
            path: "Sources/ZDMCPTermApp"
        ),
        .executableTarget(
            name: "zdmcpterm-mcp",
            dependencies: ["ZDMCPTermCore"],
            path: "Sources/zdmcpterm-mcp"
        ),
        .testTarget(
            name: "ZDMCPTermCoreTests",
            dependencies: ["ZDMCPTermCore"],
            path: "Tests/ZDMCPTermCoreTests"
        ),
    ],
    swiftLanguageModes: [.v6]
)
