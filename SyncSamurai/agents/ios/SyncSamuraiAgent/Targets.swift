import Foundation
import Photos
import SwiftUI
import UniformTypeIdentifiers

/// Multi-target backups: besides the SyncSamurai PC, a job can copy to folders picked in the Files app (a USB drive,
/// another folder, a network share). This works without the PC.
enum Targets {
    private static let internalFolder = "_ssync"
    private static let setPrefix = "SyncSamurai-backup-set."

    struct Result { var copied = 0, removed = 0, errors = 0; var bytes: Int64 = 0; var warnings: [String] = [] }

    static func url(_ bookmark: Data) -> URL? {
        var stale = false
        return try? URL(resolvingBookmarkData: bookmark, bookmarkDataIsStale: &stale)
    }

    static func name(_ bookmark: Data) -> String { url(bookmark)?.lastPathComponent ?? "(not available)" }

    /// Why this folder can't be a target of the job, or nil.
    static func problem(_ res: Resource, _ target: URL) -> String? {
        func norm(_ u: URL) -> String { u.standardizedFileURL.path.lowercased() + "/" }
        var others = (res.extraTargets ?? []).compactMap(url)
        if res.kind == "folder", let bm = res.bookmark, let source = url(bm) { others.append(source) }
        let t = norm(target)
        if others.map(norm).contains(where: { t.hasPrefix($0) || $0.hasPrefix(t) }) {
            return "That folder overlaps the folder being backed up or another target. Each needs to be a folder of its own."
        }
        return nil
    }

    static func free(_ folder: URL) -> Int64? {
        let v = try? folder.resourceValues(forKeys: [.volumeAvailableCapacityForImportantUsageKey, .volumeAvailableCapacityKey])
        if let important = v?.volumeAvailableCapacityForImportantUsage, important > 0 { return important }
        return v?.volumeAvailableCapacity.map { Int64($0) }
    }

    /// How full the drive would be, 0 to 100, after writing `need` more bytes; nil when its size isn't known.
    static func fillAfter(_ folder: URL, free: Int64, need: Int64) -> Double? {
        guard let total = (try? folder.resourceValues(forKeys: [.volumeTotalCapacityKey]))?.volumeTotalCapacity, total > 0 else { return nil }
        return min(100, 100 * (Double(total) - Double(free) + Double(need)) / Double(total))
    }

    static func size(_ b: Int64) -> String { ByteCountFormatter.string(fromByteCount: b, countStyle: .file) }

    private static func upToDate(_ dest: URL, _ f: LocalFile) -> Bool {
        guard let a = try? FileManager.default.attributesOfItem(atPath: dest.path),
              let size = (a[.size] as? NSNumber)?.int64Value, size == f.size,
              let date = a[.modificationDate] as? Date else { return false }
        return abs(Int64(date.timeIntervalSince1970 * 1000) - f.mtimeMs) <= 2000
    }

    private static func ours(_ path: String) -> Bool {
        path.hasPrefix(internalFolder + "/") || (path.hasPrefix(setPrefix) && !path.contains("/"))
    }

    /// The same for a job every time: it names the backup set file.
    private static func jobId(_ res: Resource) -> String { res.id.uuidString.replacingOccurrences(of: "-", with: "").lowercased() }

    static func setJson(_ res: Resource, thisTarget: Int) -> [String: Any] {
        func folder(_ path: String) -> [String: Any] { ["Path": path, "VolumeLabel": ""] }
        let source = res.kind == "folder" ? (res.bookmark.map(name) ?? res.name) : res.name
        return ["JobName": res.name, "JobId": jobId(res), "WrittenUtc": ISO8601DateFormatter().string(from: Date()),
                "Computer": UIDevice.current.name, "Source": folder(source),
                "Targets": (res.extraTargets ?? []).map { folder(name($0)) }, "ThisTarget": thisTarget]
    }

    private static func copy(_ f: LocalFile, to dest: URL) async throws {
        let fm = FileManager.default
        try fm.createDirectory(at: dest.deletingLastPathComponent(), withIntermediateDirectories: true)
        // A name no file has: a user's own "…ssagent-tmp" file is never touched.
        let tmp = dest.appendingPathExtension("\(UUID().uuidString.prefix(8)).ssagent-tmp")
        defer { try? fm.removeItem(at: tmp) }
        switch f.source {
        case .file(let u): try fm.copyItem(at: u, to: tmp)
        case .photo(let r):
            let opts = PHAssetResourceRequestOptions()
            opts.isNetworkAccessAllowed = true
            try await PHAssetResourceManager.default().writeData(for: r, toFile: tmp, options: opts)
        }
        try? fm.setAttributes([.modificationDate: Date(timeIntervalSince1970: Double(f.mtimeMs) / 1000)], ofItemAtPath: tmp.path)
        try fm.moveItem(at: tmp, to: dest)
    }

    /// Brings every extra target up to date. Only files this job copied are ever removed, and removed or replaced
    /// files are moved to the target's "_ssync/Recycle".
    static func run(_ res: Resource, files: [LocalFile], complete: Bool, shouldStop: () -> Bool,
                    progress: (String) -> Void) async -> Result {
        var result = Result()
        let fm = FileManager.default
        let source = files.filter { !ours($0.path) }
        let stamp = DateFormatter()
        stamp.dateFormat = "yyyy-MM-dd_HHmmss"
        stamp.locale = Locale(identifier: "en_US_POSIX")
        for (i, bookmark) in (res.extraTargets ?? []).enumerated() {
            if shouldStop() { break }
            let label = "Target \(i + 2)"
            func warn(_ why: String) { result.warnings.append("'\(res.name)' \(label): \(why)"); AgentLog.write("[\(res.name)] \(label): \(why)") }
            guard let root = url(bookmark), root.startAccessingSecurityScopedResource() else { warn("not available; left for next time."); continue }
            defer { root.stopAccessingSecurityScopedResource() }
            guard fm.fileExists(atPath: root.path) else { warn("not available; left for next time."); continue }

            let stateKey = "mirror-\(jobId(res))-\(root.path)"
            var had = Set(UserDefaults.standard.stringArray(forKey: stateKey) ?? [])
            let needed = source.filter { !upToDate(root.appendingPathComponent($0.path), $0) }
            let need = needed.reduce(Int64(0)) { $0 + $1.size }
            if let free = free(root) {
                if need > free { warn("not enough space: needs \(size(need)), \(size(free)) free."); continue }
                if need > 0, let fill = fillAfter(root, free: free, need: need), fill > res.fillLimit {
                    warn(String(format: "storage limit: the drive would be %.1f%% full, over this job's limit of %.1f%%.", fill, res.fillLimit))
                    continue
                }
            }

            let bin = root.appendingPathComponent("\(internalFolder)/Recycle/\(stamp.string(from: Date()))")
            func keep(_ path: String) throws {
                let kept = bin.appendingPathComponent(path)
                try fm.createDirectory(at: kept.deletingLastPathComponent(), withIntermediateDirectories: true)
                try fm.moveItem(at: root.appendingPathComponent(path), to: kept)
            }

            let shown = await ActiveRun.shared.add(job: "\(res.name) → \(label)", paths: needed.map(\.path), sizes: needed.map(\.size))
            for (n, f) in needed.enumerated() {
                if shouldStop() { break }
                await ActiveRun.shared.mark(shown + n, .copying)
                progress("\(res.name) → \(label): \(n + 1)/\(needed.count)")
                do {
                    if fm.fileExists(atPath: root.appendingPathComponent(f.path).path) { try keep(f.path) }
                    try await copy(f, to: root.appendingPathComponent(f.path))
                    had.insert(f.path)
                    await ActiveRun.shared.mark(shown + n, .done)
                    result.copied += 1
                    result.bytes += f.size
                } catch {
                    result.errors += 1
                    await ActiveRun.shared.mark(shown + n, .failed)
                    AgentLog.write("[\(res.name)] \(label): couldn't copy '\(f.path)': \(error.localizedDescription)")
                }
            }
            for f in source where upToDate(root.appendingPathComponent(f.path), f) { had.insert(f.path) }
            if res.mirrorDeletes && complete && !source.isEmpty && !shouldStop() {
                let present = Set(source.map(\.path))
                let gone = had.filter { !present.contains($0) }
                if had.count >= 20 && gone.count * 2 > had.count { warn("\(gone.count) of \(had.count) files disappeared; the target kept them.") }
                else {
                    for path in gone where Api.safePath(path) {
                        do {
                            if fm.fileExists(atPath: root.appendingPathComponent(path).path) { try keep(path); result.removed += 1 }
                            had.remove(path)
                        } catch { result.errors += 1 }
                    }
                }
            }
            if let data = try? JSONSerialization.data(withJSONObject: setJson(res, thisTarget: i + 1), options: .prettyPrinted) {
                try? data.write(to: root.appendingPathComponent("\(setPrefix)\(jobId(res).prefix(8)).json"))
            }
            UserDefaults.standard.set(Array(had), forKey: stateKey)
        }
        return result
    }

    /// What each target needs and has, and the whole.
    static func spaceReport(_ res: Resource, pcFree: Int64?) -> String {
        guard let (files, _) = try? Backup.list(res) else { return "The source can't be read right now." }
        let all = files.reduce(Int64(0)) { $0 + $1.size }
        var lines: [String] = [], short: [String] = []
        var total = all
        var full: [String] = []
        var volumes: [String: (need: Int64, free: Int64)] = [:]
        func line(_ name: String, _ need: Int64, _ free: Int64?) {
            let fits = free.map { need <= $0 } ?? true
            if !fits { short.append(name) }
            lines.append("\(fits ? "✔" : "✖")  \(name): needs \(size(need)), " +
                         (free.map { "\(size($0)) free" + (fits ? "" : " — NOT ENOUGH") } ?? "free space unknown"))
        }
        line("Target 1 (the PC)", all, pcFree)
        for (i, bm) in (res.extraTargets ?? []).enumerated() {
            guard let root = url(bm), root.startAccessingSecurityScopedResource() else { line("Target \(i + 2) (not available)", all, nil); total += all; continue }
            defer { root.stopAccessingSecurityScopedResource() }
            let need = files.filter { !upToDate(root.appendingPathComponent($0.path), $0) }.reduce(Int64(0)) { $0 + $1.size }
            let room = free(root)
            total += need
            line("Target \(i + 2) (\(root.lastPathComponent))", need, room)
            if let room, need <= room, let fill = fillAfter(root, free: room, need: need), fill > 85 {
                full.append(String(format: "Target %d (%.1f%% full)", i + 2, fill))
            }
            if let room, let volume = try? root.resourceValues(forKeys: [.volumeURLKey]).volume?.path {
                volumes[volume] = ((volumes[volume]?.need ?? 0) + need, room)
            }
        }
        var summary = "All \((res.extraTargets ?? []).count + 1) targets together need \(size(total))."
        if !short.isEmpty { summary += " NOT ENOUGH SPACE on: \(short.joined(separator: ", "))." }
        else if volumes.values.contains(where: { $0.need > $0.free }) { summary += " NOT ENOUGH SPACE: each target fits alone, but not all those on one drive together." }
        else { summary += " There is enough space where it could be checked." }
        if !full.isEmpty {
            summary += "\nSTORAGE WARNING: more than 85% full after this job: \(full.joined(separator: ", ")). Full drives get slower and a run can fail part way. " +
                String(format: "This job's limit is %.1f%%; a target over it is not copied to.", res.fillLimit)
        }
        return (lines + [summary]).joined(separator: "\n")
    }

    /// Copies a target back into a folder, using the note left in it. Files already there are kept.
    static func restore(from: URL, to: URL) throws -> (restored: Int, skipped: Int) {
        let fm = FileManager.default
        guard from.startAccessingSecurityScopedResource(), to.startAccessingSecurityScopedResource() else {
            throw ServerError(message: "no permission for those folders")
        }
        defer { from.stopAccessingSecurityScopedResource(); to.stopAccessingSecurityScopedResource() }
        let top = (try? fm.contentsOfDirectory(atPath: from.path)) ?? []
        guard top.contains(where: { $0.hasPrefix(setPrefix) && $0.hasSuffix(".json") }) else {
            throw ServerError(message: "That folder has no SyncSamurai backup-set file, so it isn't a backup target.")
        }
        var restored = 0, skipped = 0
        let rootPath = from.standardizedFileURL.path
        let e = fm.enumerator(at: from, includingPropertiesForKeys: [.isRegularFileKey])
        while let u = e?.nextObject() as? URL {
            guard (try? u.resourceValues(forKeys: [.isRegularFileKey]))?.isRegularFile == true else { continue }
            let rel = String(u.standardizedFileURL.path.dropFirst(rootPath.count + 1))
            if ours(rel) || !Api.safePath(rel) { continue }
            let dest = to.appendingPathComponent(rel)
            if fm.fileExists(atPath: dest.path) { skipped += 1; continue }
            try fm.createDirectory(at: dest.deletingLastPathComponent(), withIntermediateDirectories: true)
            try fm.copyItem(at: u, to: dest)
            restored += 1
        }
        AgentLog.write("Restored \(restored) file(s) from a target" + (skipped > 0 ? ", \(skipped) already there" : ""))
        return (restored, skipped)
    }
}

/// The mark of a multi-target job: one source fanning out to several targets.
struct FanOutIcon: View {
    var body: some View {
        Canvas { ctx, _ in
            let color = GraphicsContext.Shading.color(Color(red: 0.75, green: 0.15, blue: 0.83))
            let source = CGPoint(x: 2, y: 8)
            for y in [CGFloat(2), 8, 14] {
                var line = Path()
                line.move(to: source)
                line.addLine(to: CGPoint(x: 14, y: y))
                ctx.stroke(line, with: color, lineWidth: 1.6)
                ctx.fill(Path(ellipseIn: CGRect(x: 12.4, y: y - 1.6, width: 3.2, height: 3.2)), with: color)
            }
            ctx.fill(Path(ellipseIn: CGRect(x: 0, y: 6, width: 4, height: 4)), with: color)
        }
        .frame(width: 17, height: 16)
    }
}

/// A job's extra targets, with the room on each.
struct TargetsScreen: View {
    @EnvironmentObject var cfg: Config
    let id: UUID
    @State private var picking = false
    @State private var report = ""
    @State private var message = ""

    private var index: Int? { cfg.resources.firstIndex { $0.id == id } }

    var body: some View {
        List {
            if let i = index {
                Section {
                    Text("Target 1 is \(cfg.serverName). Add folders (a USB drive, a network share) and each gets its own copy, also when the PC is away.")
                        .font(.footnote).foregroundStyle(.secondary)
                    ForEach(Array((cfg.resources[i].extraTargets ?? []).enumerated()), id: \.offset) { n, bm in
                        Text("Target \(n + 2): \(Targets.name(bm))")
                    }
                    .onDelete { cfg.resources[i].extraTargets?.remove(atOffsets: $0); Task { await check() } }
                    Button("Add target…") { picking = true }
                }
                Section("Storage limit") {
                    Picker("Never fill the targets' drives beyond", selection: Binding(
                        get: { cfg.resources[i].fillLimit },
                        set: { cfg.resources[i].maxFill = $0; Task { await check() } })) {
                        ForEach([70.0, 80, 85, 90, 95, 98, 99.5], id: \.self) { v in
                            Text(v == 85 ? "85% (recommended)" : String(format: "%g%%", v)).tag(v)
                        }
                    }
                }
                if !report.isEmpty { Section("Space") { Text(report).font(.footnote) } }
                if !message.isEmpty { Section { Text(message).foregroundStyle(.red) } }
            }
        }
        .navigationTitle("Targets")
        .task { await check() }
        .fileImporter(isPresented: $picking, allowedContentTypes: [.folder]) { result in
            guard case .success(let url) = result, let i = index, url.startAccessingSecurityScopedResource() else { return }
            defer { url.stopAccessingSecurityScopedResource() }
            if let problem = Targets.problem(cfg.resources[i], url) { message = problem; return }
            do {
                let bm = try url.bookmarkData(options: .minimalBookmark, includingResourceValuesForKeys: nil, relativeTo: nil)
                cfg.resources[i].extraTargets = (cfg.resources[i].extraTargets ?? []) + [bm]
                message = ""
                Task { await check() }
            } catch { message = "Couldn't keep access to that folder: \(error.localizedDescription)" }
        }
    }

    private func check() async {
        guard let i = index, !(cfg.resources[i].extraTargets ?? []).isEmpty else { report = ""; return }
        let res = cfg.resources[i]
        report = "Checking…"
        let api = Api(server: cfg.server, pinned: cfg.fingerprint, token: cfg.token)
        let pcFree = try? await api.pcFree(resource: res.name)
        report = await Task.detached { Targets.spaceReport(res, pcFree: pcFree ?? nil) }.value
    }
}
