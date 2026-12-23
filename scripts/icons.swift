import AppKit

let tile = NSRect(x: 100, y: 100, width: 824, height: 824)
let full = NSRect(x: 0, y: 0, width: 1024, height: 1024)
let large = NSImage(contentsOfFile: "design/icon/peekbus.svg")!
let small = NSImage(contentsOfFile: "design/icon/peekbus-small.svg")!

func png(_ image: NSImage, _ size: Int, _ part: NSRect) -> Data {
    let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size, bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
    let scale = CGFloat(size) / part.width
    image.draw(in: NSRect(x: -part.minX * scale, y: -part.minY * scale, width: 1024 * scale, height: 1024 * scale))
    NSGraphicsContext.restoreGraphicsState()
    precondition(rep.colorAt(x: 0, y: 0)!.alphaComponent < 0.5, "The corners must be transparent")
    return rep.representation(using: .png, properties: [:])!
}

func icon(_ size: Int) -> Data { size <= 48 ? png(small, size, full) : png(large, size, tile) }

func write(_ data: Data, _ path: String) { try! data.write(to: URL(fileURLWithPath: path)) }

func bytes<T: FixedWidthInteger>(_ value: T) -> Data { withUnsafeBytes(of: value.littleEndian) { Data($0) } }

write(icon(256), "src/Peekbus/Assets/Icon/peekbus.png")

let images = [16, 24, 32, 48, 64, 128, 256].map { ($0, icon($0)) }
var ico = bytes(UInt16(0)) + bytes(UInt16(1)) + bytes(UInt16(images.count))
var offset = 6 + 16 * images.count
for (size, data) in images {
    let side = UInt8(size == 256 ? 0 : size)
    ico += Data([side, side, 0, 0]) + bytes(UInt16(1)) + bytes(UInt16(32)) + bytes(UInt32(data.count)) + bytes(UInt32(offset))
    offset += data.count
}
images.forEach { ico += $0.1 }
write(ico, "src/Peekbus/Assets/Icon/peekbus.ico")

let folder = FileManager.default.temporaryDirectory.appendingPathComponent("\(UUID().uuidString).iconset")
try! FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
for points in [16, 32, 128, 256, 512] {
    for scale in [1, 2] {
        let name = "icon_\(points)x\(points)\(scale == 2 ? "@2x" : "").png"
        write(points == 16 ? png(small, points * scale, full) : png(large, points * scale, full), folder.appendingPathComponent(name).path)
    }
}
let tool = Process()
tool.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
tool.arguments = ["-c", "icns", folder.path, "-o", "design/icon/peekbus.icns"]
try! tool.run()
tool.waitUntilExit()
try! FileManager.default.removeItem(at: folder)
exit(tool.terminationStatus)
