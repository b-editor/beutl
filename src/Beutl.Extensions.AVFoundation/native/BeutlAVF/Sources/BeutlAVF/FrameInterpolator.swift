import Accelerate
import CBeutlAVFShim
import CoreMedia
import CoreVideo
import Foundation
import VideoToolbox

// MARK: - Frame interpolation

/// How the pixels of the pictures are laid out. The values are part of the C interface.
enum InterpolatedPixelFormat: Int32 {
    /// 8 bits a channel, blue first.
    case bgra8 = 0
    /// 16 bits a channel, red first.
    case rgba16 = 1

    var bytesPerPixel: Int { self == .bgra8 ? 4 : 8 }
}

/// Whether macOS can make the frames between two frames here: macOS 15.4 and later, on Apple silicon.
@_cdecl("beutl_vt_interpolator_is_supported")
public func beutl_vt_interpolator_is_supported() -> Int32 {
    guard #available(macOS 15.4, *) else { return 0 }
    // The headers have `isSupported` for macOS 15.4 as well, but it ends the application there: macOS 15 has only the older name.
    guard #available(macOS 26.0, *) else { return VTFrameRateConversionConfiguration.processorSupported ? 1 : 0 }
    return VTFrameRateConversionConfiguration.isSupported ? 1 : 0
}

/// Gets macOS ready for pictures of one size. The first time an application asks for a size, that takes ten seconds and more.
@_cdecl("beutl_vt_interpolator_create")
public func beutl_vt_interpolator_create(
    _ width: Int32,
    _ height: Int32,
    _ outHandle: UnsafeMutablePointer<OpaquePointer?>?
) -> Int32 {
    return withErrorHandling {
        guard let outHandle, width > 0, height > 0 else { throw BeutlAVFError.invalidArgument("outHandle or the size") }
        outHandle.pointee = nil
        guard #available(macOS 15.4, *) else { throw BeutlAVFError.unknown("macOS 15.4 is needed.") }
        outHandle.pointee = HandleRegistry.retain(try FrameInterpolator(width: Int(width), height: Int(height)))
    }
}

/// Makes the pictures at `times`, each between 0 (`before`) and 1 (`after`) and later than the one before it.
///
/// Every picture has the size that the interpolator was made for, `bytesPerRow` and `format`.
@_cdecl("beutl_vt_interpolator_process")
public func beutl_vt_interpolator_process(
    _ handle: OpaquePointer?,
    _ before: UnsafeRawPointer?,
    _ after: UnsafeRawPointer?,
    _ bytesPerRow: Int,
    _ format: Int32,
    _ times: UnsafePointer<Float>?,
    _ outputs: UnsafePointer<UnsafeMutableRawPointer?>?,
    _ count: Int32
) -> Int32 {
    return withErrorHandling {
        guard #available(macOS 15.4, *), let interpolator: FrameInterpolator = HandleRegistry.borrow(handle) else {
            throw BeutlAVFError.invalidHandle
        }
        guard let before, let after, let times, let outputs, count > 0,
            let format = InterpolatedPixelFormat(rawValue: format),
            bytesPerRow >= interpolator.width * format.bytesPerPixel
        else { throw BeutlAVFError.invalidArgument("the pictures or the times") }

        let destinations = try UnsafeBufferPointer(start: outputs, count: Int(count)).map { pointer in
            guard let pointer else { throw BeutlAVFError.invalidArgument("a picture is null") }
            return pointer
        }
        // The caller may come from a thread that never drains a pool.
        try autoreleasepool {
            try interpolator.process(
                before: before, after: after, bytesPerRow: bytesPerRow, format: format,
                times: Array(UnsafeBufferPointer(start: times, count: Int(count))), outputs: destinations)
        }
    }
}

@_cdecl("beutl_vt_interpolator_release")
public func beutl_vt_interpolator_release(_ handle: OpaquePointer?) {
    guard #available(macOS 15.4, *) else { return }
    HandleRegistry.release(handle, as: FrameInterpolator.self)
}

/// Keeps a session of the frame rate conversion for pictures of one size. It is used by one thread at a time.
@available(macOS 15.4, *)
private final class FrameInterpolator {
    let width: Int
    let height: Int
    private let processor = VTFrameProcessor()
    private let pool: CVPixelBufferPool
    private var pairs: Int64 = 0

    init(width: Int, height: Int) throws {
        self.width = width
        self.height = height
        guard
            let configuration = VTFrameRateConversionConfiguration(
                frameWidth: width, frameHeight: height, usePrecomputedFlow: false, qualityPrioritization: .normal,
                revision: VTFrameRateConversionConfiguration.defaultRevision)
        else { throw BeutlAVFError.unknown("Pictures of \(width) x \(height) cannot be interpolated.") }

        // It takes half floats only, which hold what 8 and 10 bits do.
        let attributes: [CFString: Any] = [
            kCVPixelBufferPixelFormatTypeKey: kCVPixelFormatType_64RGBAHalf,
            kCVPixelBufferWidthKey: width,
            kCVPixelBufferHeightKey: height,
            kCVPixelBufferIOSurfacePropertiesKey: [CFString: Any](),
        ]
        var pool: CVPixelBufferPool?
        guard CVPixelBufferPoolCreate(nil, nil, attributes as CFDictionary, &pool) == kCVReturnSuccess, let pool else {
            throw BeutlAVFError.unknown("No memory for the pictures.")
        }
        self.pool = pool
        try processor.startSession(configuration: configuration)
    }

    deinit {
        processor.endSession()
    }

    func process(
        before: UnsafeRawPointer, after: UnsafeRawPointer, bytesPerRow: Int, format: InterpolatedPixelFormat,
        times: [Float], outputs: [UnsafeMutableRawPointer]
    ) throws {
        // The times only have to rise: each pair stands for itself.
        let start = CMTime(value: pairs * 1000, timescale: 1000)
        pairs += 10
        let source = try frame(try load(before, bytesPerRow, format), at: start)
        let next = try frame(try load(after, bytesPerRow, format), at: start + CMTime(value: 1000, timescale: 1000))
        let made = try times.map { time in
            try frame(try makeBuffer(), at: start + CMTime(value: Int64((time * 1000).rounded()), timescale: 1000))
        }
        guard
            let parameters = VTFrameRateConversionParameters(
                sourceFrame: source, nextFrame: next, opticalFlow: nil, interpolationPhase: times, submissionMode: .random,
                destinationFrames: made)
        else { throw BeutlAVFError.unknown("The times cannot be interpolated.") }

        if let failure = BeutlVTProcess(processor, parameters) { throw BeutlAVFError.unknown(failure) }
        for (picture, output) in zip(made, outputs) {
            try save(picture.buffer, to: output, bytesPerRow, format)
        }
    }

    private func frame(_ buffer: CVPixelBuffer, at time: CMTime) throws -> VTFrameProcessorFrame {
        guard let frame = VTFrameProcessorFrame(buffer: buffer, presentationTimeStamp: time) else {
            throw BeutlAVFError.unknown("A picture cannot be interpolated.")
        }
        return frame
    }

    private func makeBuffer() throws -> CVPixelBuffer {
        var buffer: CVPixelBuffer?
        guard CVPixelBufferPoolCreatePixelBuffer(nil, pool, &buffer) == kCVReturnSuccess, let buffer else {
            throw BeutlAVFError.unknown("No memory for the pictures.")
        }
        // The values go through as they are, so any space does as long as it is the same for all.
        CVBufferSetAttachment(buffer, kCVImageBufferColorPrimariesKey, kCVImageBufferColorPrimaries_ITU_R_709_2, .shouldPropagate)
        CVBufferSetAttachment(buffer, kCVImageBufferTransferFunctionKey, kCVImageBufferTransferFunction_ITU_R_709_2, .shouldPropagate)
        return buffer
    }

    private func load(_ pixels: UnsafeRawPointer, _ bytesPerRow: Int, _ format: InterpolatedPixelFormat) throws -> CVPixelBuffer {
        let buffer = try makeBuffer()
        CVPixelBufferLockBaseAddress(buffer, [])
        defer { CVPixelBufferUnlockBaseAddress(buffer, []) }
        var source = image(UnsafeMutableRawPointer(mutating: pixels), bytesPerRow)
        var halves = image(CVPixelBufferGetBaseAddress(buffer), CVPixelBufferGetBytesPerRow(buffer))
        let error: vImage_Error
        switch format {
        case .bgra8:
            // Red goes before green, which vImage does where it converts to floats of either size.
            error = vImageConvert_BGRA8888toRGBA16F(&source, &halves)
        case .rgba16:
            error = widen(&source, &halves) { vImageConvert_16Uto16F(&$0, &$1, vImage_Flags(kvImageNoFlags)) }
        }
        guard error == kvImageNoError else { throw BeutlAVFError.unknown("A picture cannot be converted (\(error)).") }
        return buffer
    }

    private func save(_ buffer: CVPixelBuffer, to pixels: UnsafeMutableRawPointer, _ bytesPerRow: Int, _ format: InterpolatedPixelFormat) throws {
        CVPixelBufferLockBaseAddress(buffer, .readOnly)
        defer { CVPixelBufferUnlockBaseAddress(buffer, .readOnly) }
        var halves = image(CVPixelBufferGetBaseAddress(buffer), CVPixelBufferGetBytesPerRow(buffer))
        var destination = image(pixels, bytesPerRow)
        let error: vImage_Error
        switch format {
        case .bgra8:
            error = vImageConvert_RGBA16FtoBGRA8888(&halves, &destination)
        case .rgba16:
            error = widen(&halves, &destination) { vImageConvert_16Fto16U(&$0, &$1, vImage_Flags(kvImageNoFlags)) }
        }
        guard error == kvImageNoError else { throw BeutlAVFError.unknown("A picture cannot be converted (\(error)).") }
    }

    private func image(_ pixels: UnsafeMutableRawPointer?, _ bytesPerRow: Int) -> vImage_Buffer {
        vImage_Buffer(data: pixels, height: vImagePixelCount(height), width: vImagePixelCount(width), rowBytes: bytesPerRow)
    }

    /// Converts four channels as one plane that is four times as wide.
    private func widen(
        _ source: inout vImage_Buffer, _ destination: inout vImage_Buffer,
        _ convert: (inout vImage_Buffer, inout vImage_Buffer) -> vImage_Error
    ) -> vImage_Error {
        source.width *= 4
        destination.width *= 4
        return convert(&source, &destination)
    }

    private func vImageConvert_BGRA8888toRGBA16F(_ source: inout vImage_Buffer, _ halves: inout vImage_Buffer) -> vImage_Error {
        let bytesPerRow = width * 4
        let swapped = UnsafeMutableRawPointer.allocate(byteCount: bytesPerRow * height, alignment: 16)
        defer { swapped.deallocate() }
        var rgba = image(swapped, bytesPerRow)
        let error = vImagePermuteChannels_ARGB8888(&source, &rgba, [2, 1, 0, 3], vImage_Flags(kvImageNoFlags))
        guard error == kvImageNoError else { return error }
        return widen(&rgba, &halves) { vImageConvert_Planar8toPlanar16F(&$0, &$1, vImage_Flags(kvImageNoFlags)) }
    }

    private func vImageConvert_RGBA16FtoBGRA8888(_ halves: inout vImage_Buffer, _ destination: inout vImage_Buffer) -> vImage_Error {
        let error = widen(&halves, &destination) { vImageConvert_Planar16FtoPlanar8(&$0, &$1, vImage_Flags(kvImageNoFlags)) }
        guard error == kvImageNoError else { return error }
        destination.width = vImagePixelCount(width)
        return vImagePermuteChannels_ARGB8888(&destination, &destination, [2, 1, 0, 3], vImage_Flags(kvImageNoFlags))
    }
}
