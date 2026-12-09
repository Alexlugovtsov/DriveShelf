// swift-tools-version: 6.0
import PackageDescription

let package = Package(
    name: "DriveShelf",
    platforms: [.macOS(.v14)],
    products: [
        .executable(name: "DriveShelf", targets: ["ShelfApp"]),
        .executable(name: "dshelf", targets: ["shelf-cli"]),
        .library(name: "ShelfCore", targets: ["ShelfCore"]),
    ],
    targets: [
        .target(
            name: "ShelfCore",
            linkerSettings: [
                .linkedLibrary("sqlite3"),
                .linkedFramework("DiskArbitration"),
                .linkedFramework("IOKit"),
            ]
        ),
        .executableTarget(name: "ShelfApp", dependencies: ["ShelfCore"]),
        .executableTarget(name: "shelf-cli", dependencies: ["ShelfCore"]),
        .testTarget(name: "ShelfCoreTests", dependencies: ["ShelfCore"]),
    ]
)
