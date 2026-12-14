import XCTest
@testable import SyncSamurai_Agent

final class ActiveRunTests: XCTestCase {
    private func item(_ job: String, _ path: String, _ state: ActiveItem.State = .waiting) -> ActiveItem {
        var i = ActiveItem(job: job, path: path)
        i.state = state
        return i
    }

    private var items: [ActiveItem] {
        [item("A", "root"), item("A", "x/x1", .done),
         item("B", "y/y1", .done), item("B", "y/y2", .copying), item("B", "y/y3"), item("B", "z/z1")]
    }

    private func draw(current: Int? = nil, closed: Set<String> = []) -> String {
        ActiveRun.build(items, closed: closed, current: current)
            .map { $0.file != nil ? $0.name : $0.open ? "[\($0.name)]" : "(\($0.name))" }
            .joined(separator: " ")
    }

    func testJobsHoldFoldersWhichHoldTheirFiles() { XCTAssertEqual(draw(), "[A] root [x] x1 [B] [y] y1 y2 y3 [z] z1") }
    func testAClosedFolderOrJobHidesWhatIsInIt() { XCTAssertEqual(draw(closed: ["A\nx", "B"]), "[A] root (x) (B)") }
    func testTheFileBeingCopiedIsBroughtToTheTop() { XCTAssertEqual(draw(current: 3), "[B] [y] y2 y3 y1 [z] z1 [A] root [x] x1") }
}
