import Foundation

struct ActiveItem {
    enum State: Int { case copying, waiting, done, failed }
    let job: String
    let folder: String
    let name: String
    var size: Int64 = 0
    var state = State.waiting
    var percent: Int?
    var mtimeMs: Int64 = 0
    /// When it last changed, so only what is new is reported to the PC.
    var seq: Int64 = 0

    init(job: String, path: String, size: Int64 = 0) {
        self.job = job
        self.size = size
        let slash = path.lastIndex(of: "/")
        folder = slash.map { String(path[..<$0]) } ?? ""
        name = slash.map { String(path[path.index(after: $0)...]) } ?? path
    }
}

/// A line of the tree: a job or folder (with what is in it), or one file.
struct ActiveLine: Identifiable {
    let id: String
    let name: String
    let depth: Int
    var file: ActiveItem? = nil
    var open = true
    var size: Int64 = 0
    var total = 0
    var done = 0
    var failed = 0
}

/// The files of the backup that is running (or ran last), for the Active Job panel.
@MainActor final class ActiveRun: ObservableObject {
    static let shared = ActiveRun()
    /// Goes up when the list has changed, at most twice a second.
    @Published private(set) var tick = 0
    private(set) var items: [ActiveItem] = []
    private var current: Int?
    private var pending = false
    private var changes: Int64 = 0   // never starts over, so a report's place in it stays good

    func clear() { items = []; current = nil; changed() }

    /// Adds what one job is about to send; returns where its first entry is.
    func add(job: String, paths: [String], sizes: [Int64] = [], times: [Int64] = []) -> Int {
        let start = items.count
        items += paths.enumerated().map {
            var item = ActiveItem(job: job, path: $0.element, size: sizes.indices.contains($0.offset) ? sizes[$0.offset] : 0)
            item.mtimeMs = times.indices.contains($0.offset) ? times[$0.offset] : 0
            changes += 1
            item.seq = changes
            return item
        }
        changed()
        return start
    }

    func mark(_ index: Int, _ state: ActiveItem.State, percent: Int? = nil) {
        guard items.indices.contains(index) else { return }
        if items[index].state == state && items[index].percent == percent { return }
        changes += 1
        items[index].seq = changes
        items[index].state = state
        items[index].percent = percent
        if state == .copying { current = index }
        changed()
    }

    /// What the PC hasn't heard yet: up to `max` files changed after `since`, oldest change first, and how far that goes.
    func changedSince(_ since: Int64, max: Int) -> (files: [[String: Any]], seq: Int64) {
        let changed = items.indices.filter { items[$0].seq > since }.sorted { items[$0].seq < items[$1].seq }.prefix(max)
        let files: [[String: Any]] = changed.map { i in
            let f = items[i]
            return ["id": i, "job": f.job, "path": f.folder.isEmpty ? f.name : "\(f.folder)/\(f.name)", "size": f.size, "mtimeMs": f.mtimeMs,
                    "action": f.job.contains(" → ") ? "copy" : "send", "state": "\(f.state)", "percent": f.percent ?? 0, "message": ""]
        }
        return (files, changed.last.map { items[$0].seq } ?? since)
    }

    private func changed() {
        if pending { return }
        pending = true
        Task { try? await Task.sleep(nanoseconds: 500_000_000); pending = false; tick += 1 }
    }

    func lines(closed: Set<String>, keepInView: Bool) -> [ActiveLine] {
        Self.build(items, closed: closed, current: keepInView ? current : nil)
    }

    /// Each job, then its folders inside one another as on the device, listed with the files by name. With a `current`
    /// file, the job and folders it is in come first, then those with files still to do, and in each folder the file being
    /// copied, the waiting ones, then the finished ones.
    nonisolated static func build(_ items: [ActiveItem], closed: Set<String>, current: Int?) -> [ActiveLine] {
        final class Node {
            let id: String, name: String
            var folders: [String: Node] = [:]
            var files: [Int] = [], all: [Int] = []
            init(_ id: String, _ name: String) { self.id = id; self.name = name }
        }
        var jobs: [Node] = []
        var byName: [String: Node] = [:]
        for (i, f) in items.enumerated() {
            var at: Node
            if let job = byName[f.job] { at = job } else { at = Node(f.job, f.job); byName[f.job] = at; jobs.append(at) }
            at.all.append(i)
            var path = ""
            for part in f.folder.split(separator: "/").map(String.init) {
                path = path.isEmpty ? part : "\(path)/\(part)"
                if at.folders[part] == nil { at.folders[part] = Node("\(f.job)\n\(path)", part) }
                at = at.folders[part]!
                at.all.append(i)
            }
            at.files.append(i)
        }

        func first(_ n: Node) -> Int {
            if let current, n.all.contains(current) { return -1 }
            return n.all.map { items[$0].state.rawValue }.min() ?? 0
        }
        func sortedKeepingOrder<T>(_ list: [T], by rank: (T) -> Int) -> [T] {
            list.enumerated().map { (rank($0.element), $0.offset, $0.element) }
                .sorted { ($0.0, $0.1) < ($1.0, $1.1) }.map { $0.2 }
        }
        var lines: [ActiveLine] = []
        func add(_ node: Node, _ depth: Int) {
            let open = !closed.contains(node.id)
            lines.append(ActiveLine(id: node.id, name: node.name, depth: depth, open: open,
                                    size: node.all.reduce(0) { $0 + items[$1].size }, total: node.all.count,
                                    done: node.all.filter { items[$0].state == .done }.count,
                                    failed: node.all.filter { items[$0].state == .failed }.count))
            if !open { return }
            var inside: [(name: String, folder: Node?, file: Int)] =
                node.folders.values.map { ($0.name, $0, 0) } + node.files.map { (items[$0].name, nil, $0) }
            inside.sort { $0.name.localizedCaseInsensitiveCompare($1.name) == .orderedAscending }
            if current != nil { inside = sortedKeepingOrder(inside) { $0.folder.map(first) ?? items[$0.file].state.rawValue } }
            for e in inside {
                if let sub = e.folder { add(sub, depth + 1) }
                else { lines.append(ActiveLine(id: "#\(e.file)", name: e.name, depth: depth + 1, file: items[e.file])) }
            }
        }
        for job in current == nil ? jobs : sortedKeepingOrder(jobs, by: first) { add(job, 0) }
        return lines
    }
}
