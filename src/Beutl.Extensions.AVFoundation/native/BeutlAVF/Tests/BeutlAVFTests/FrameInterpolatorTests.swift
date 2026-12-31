import XCTest
@testable import BeutlAVF

final class FrameInterpolatorTests: XCTestCase {
    private let width = 320
    private let height = 180

    func testWhatCannotBeUsedIsRefused() {
        var handle: OpaquePointer?
        XCTAssertNotEqual(beutl_vt_interpolator_create(0, 180, &handle), 0)
        XCTAssertNil(handle)
        XCTAssertNotEqual(beutl_vt_interpolator_create(320, 180, nil), 0)
        XCTAssertNotEqual(beutl_vt_interpolator_process(nil, nil, nil, 0, 0, nil, nil, 0), 0)
        beutl_vt_interpolator_release(nil)
    }

    /// The runners of CI are virtual machines, which do not have it.
    func testASquareIsHalfWayBetweenItsPlaces() throws {
        try XCTSkipIf(beutl_vt_interpolator_is_supported() == 0, "macOS 15.4 and Apple silicon are needed.")

        var handle: OpaquePointer?
        XCTAssertEqual(beutl_vt_interpolator_create(Int32(width), Int32(height), &handle), 0)
        defer { beutl_vt_interpolator_release(handle) }

        try check(handle, format: 0, bytesPerPixel: 4) { value in [value, value, value, 255] }
        try check(handle, format: 1, bytesPerPixel: 8) { value in [value, value, value, value, value, value, 255, 255] }
    }

    private func check(_ handle: OpaquePointer?, format: Int32, bytesPerPixel: Int, pixel: (UInt8) -> [UInt8]) throws {
        func draw(left: Int) -> [UInt8] {
            (0..<height).flatMap { y in
                (0..<width).flatMap { x in
                    pixel(x >= left && x < left + 60 && y >= 60 && y < 120 ? 220 : 20)
                }
            }
        }

        let before = draw(left: 100)
        let after = draw(left: 120)
        var made = [UInt8](repeating: 0, count: before.count)
        let status = made.withUnsafeMutableBytes { buffer in
            var output = buffer.baseAddress
            var time: Float = 0.5
            return beutl_vt_interpolator_process(handle, before, after, width * bytesPerPixel, format, &time, &output, 1)
        }

        XCTAssertEqual(status, 0)
        let row = 90 * width * bytesPerPixel
        let first = (0..<width).first { made[row + $0 * bytesPerPixel + 1] > 120 }
        XCTAssertEqual(Double(try XCTUnwrap(first)), 110, accuracy: 2)
        XCTAssertEqual(Int(made[row + 115 * bytesPerPixel + 1]), 220, accuracy: 3)
        XCTAssertEqual(Int(made[row + 20 * bytesPerPixel + 1]), 20, accuracy: 3)
    }
}
