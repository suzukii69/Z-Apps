import XCTest
@testable import SyncSamurai_Agent

final class ApiTests: XCTestCase {
    func testAddressGetsTheDefaultPort() {
        XCTAssertEqual(Api.normalize("mypc"), "mypc:47321")
        XCTAssertEqual(Api.normalize("https://192.168.1.5:50000/"), "192.168.1.5:50000")
        XCTAssertEqual(Api.normalize("[fe80::1]"), "[fe80::1]:47321")
    }

    func testPathsMatchThePcRules() {
        XCTAssertTrue(Api.safePath("2025/06/IMG_0001.HEIC"))
        XCTAssertTrue(Api.safePath("a:b?.jpg"))
        XCTAssertFalse(Api.safePath("../etc/passwd"))
        XCTAssertFalse(Api.safePath("/abs"))
        XCTAssertFalse(Api.safePath("a//b"))
        XCTAssertFalse(Api.safePath("a\\b"))
    }

    func testFingerprintFormat() {
        let fp = Api.fingerprint(Data([1, 2, 3]))
        XCTAssertEqual(fp.split(separator: ":").count, 32)
        XCTAssertEqual(Api.short(fp).split(separator: ":").count, 8)
    }

    func testSha256IsUppercaseHex() throws {
        let f = FileManager.default.temporaryDirectory.appendingPathComponent("abc.txt")
        try Data("abc".utf8).write(to: f)
        XCTAssertEqual(try Api.sha256(file: f), "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD")
    }
}
