// swift-tools-version: 5.9
// Steam Controller 桌面鼠 macOS 原生 SwiftUI 菜单栏薄壳（零 FFI 托管 desk-daemon）

import PackageDescription

let package = Package(
    name: "DeskMouseMac",
    platforms: [
        .macOS(.v13),
    ],
    products: [
        .executable(name: "DeskMouseMac", targets: ["DeskMouseMac"]),
    ],
    targets: [
        .executableTarget(
            name: "DeskMouseMac",
            path: "Sources/DeskMouseMac",
            linkerSettings: [
                .linkedFramework("AppKit"),
                .linkedFramework("ApplicationServices"),
                .linkedFramework("IOKit"),
            ]
        ),
    ]
)
