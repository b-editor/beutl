import Accelerate
import CoreGraphics
import Foundation
import Vision

// MARK: - Background removal

/// Fills `matte`, a square of `side` pixels, with 255 where a subject of the picture is and with 0 elsewhere.
///
/// The picture is opaque sRGB with 8 bits a channel, red first. The square covers all of it, whatever its shape.
///
/// - Returns: How many subjects there are, -1 before macOS 14, and -2 where Vision failed.
@_cdecl("beutl_vision_find_subjects")
public func beutl_vision_find_subjects(
    _ rgba: UnsafeRawPointer?,
    _ width: Int32,
    _ height: Int32,
    _ bytesPerRow: Int,
    _ matte: UnsafeMutablePointer<UInt8>?,
    _ side: Int32
) -> Int32 {
    guard #available(macOS 14.0, *) else { return -1 }
    guard let rgba, let matte, width > 0, height > 0, side > 0 else { return -2 }

    // The caller may come from a thread that never drains a pool.
    return autoreleasepool {
        do {
            return try findSubjects(
                rgba, width: Int(width), height: Int(height), bytesPerRow: bytesPerRow, matte: matte, side: Int(side))
        } catch {
            setLastErrorMessage("Vision could not find the subjects: \(error.localizedDescription)")
            return -2
        }
    }
}

@available(macOS 14.0, *)
private func findSubjects(
    _ rgba: UnsafeRawPointer, width: Int, height: Int, bytesPerRow: Int, matte: UnsafeMutablePointer<UInt8>, side: Int
) throws -> Int32 {
    guard
        let provider = CGDataProvider(data: Data(bytes: rgba, count: bytesPerRow * height) as CFData),
        let colorSpace = CGColorSpace(name: CGColorSpace.sRGB),
        let image = CGImage(
            width: width, height: height, bitsPerComponent: 8, bitsPerPixel: 32, bytesPerRow: bytesPerRow, space: colorSpace,
            bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.noneSkipLast.rawValue), provider: provider, decode: nil,
            shouldInterpolate: false, intent: .defaultIntent)
    else { return -2 }

    let handler = VNImageRequestHandler(cgImage: image)
    let request = VNGenerateForegroundInstanceMaskRequest()
    try handler.perform([request])
    guard let observation = request.results?.first, !observation.allInstances.isEmpty else {
        memset(matte, 0, side * side)
        return 0
    }

    let mask = try observation.generateScaledMaskForImage(forInstances: observation.allInstances, from: handler)
    CVPixelBufferLockBaseAddress(mask, .readOnly)
    defer { CVPixelBufferUnlockBaseAddress(mask, .readOnly) }
    guard CVPixelBufferGetPixelFormatType(mask) == kCVPixelFormatType_OneComponent32Float,
        let values = CVPixelBufferGetBaseAddress(mask)
    else { return -2 }

    var source = vImage_Buffer(
        data: values, height: vImagePixelCount(CVPixelBufferGetHeight(mask)), width: vImagePixelCount(CVPixelBufferGetWidth(mask)),
        rowBytes: CVPixelBufferGetBytesPerRow(mask))
    let scaled = UnsafeMutablePointer<Float>.allocate(capacity: side * side)
    defer { scaled.deallocate() }
    var square = vImage_Buffer(
        data: scaled, height: vImagePixelCount(side), width: vImagePixelCount(side), rowBytes: side * MemoryLayout<Float>.stride)
    var bytes = vImage_Buffer(data: matte, height: vImagePixelCount(side), width: vImagePixelCount(side), rowBytes: side)
    guard vImageScale_PlanarF(&source, &square, nil, vImage_Flags(kvImageEdgeExtend)) == kvImageNoError,
        // Clamps what the scaling overshoots.
        vImageConvert_PlanarFtoPlanar8(&square, &bytes, 1, 0, vImage_Flags(kvImageNoFlags)) == kvImageNoError
    else { return -2 }

    return Int32(observation.allInstances.count)
}
