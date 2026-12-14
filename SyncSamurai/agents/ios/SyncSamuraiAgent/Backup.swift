import Foundation
import Photos
import UniformTypeIdentifiers

/// A file on this device: its path as the PC will show it, and where to read it from.
struct LocalFile {
    let path: String
    let size: Int64
    let mtimeMs: Int64
    let source: Source

    enum Source {
        case file(URL)
        case photo(PHAssetResource)
    }
}

struct Report {
    var checked = 0, sent = 0, errors = 0, recycled = 0
    var bytes: Int64 = 0
    var warnings: [String] = []

    var summary: String {
        var s = "\(checked) file(s) checked, \(sent) sent (\(String(format: "%.1f", Double(bytes) / 1_048_576)) MB)"
        if recycled > 0 { s += ", \(recycled) removed on the PC (kept in Recycle)" }
        if errors > 0 { s += ", \(errors) could not be read" }
        if !warnings.isEmpty { s += ". " + warnings.joined(separator: " ") }
        return s
    }
}

/// Shown by the app while a backup or restore runs.
@MainActor final class BackupState: ObservableObject {
    static let shared = BackupState()
    @Published var running = false
    @Published var progress = ""
}

enum Backup {
    private static let lock = NSLock()
    private static var busy = false

    private static func setProgress(_ s: String) { Task { @MainActor in BackupState.shared.progress = s } }

    /// Backs up every enabled resource. Safe to stop at any point (iOS ends background work when it wants):
    /// finished files are on the PC, and a half-sent file resumes where it stopped next time.
    @discardableResult
    static func run(shouldStop: @escaping () -> Bool = { false }) async throws -> Report {
        let cfg = Config.shared
        guard let token = cfg.token, let fp = cfg.fingerprint else { throw ServerError(message: "This device isn't paired with a SyncSamurai Pro PC.") }
        lock.lock()
        if busy { lock.unlock(); throw ServerError(message: "A backup is already running.") }
        busy = true
        lock.unlock()
        await MainActor.run { BackupState.shared.running = true }
        defer {
            lock.lock(); busy = false; lock.unlock()
            Task { @MainActor in BackupState.shared.running = false; BackupState.shared.progress = "" }
        }

        var report = Report()
        var pc: PcReport?
        do {
            let api = Api(server: cfg.server, pinned: fp, token: token)
            let resources = cfg.resources.filter(\.enabled)
            // Extra targets first: they are on this device's side, so they are copied even when the PC is away.
            var mirrored = Set<UUID>()
            await ActiveRun.shared.clear()
            for res in resources where !(res.extraTargets ?? []).isEmpty {
                if shouldStop() { break }
                guard let (files, listErrors) = try? list(res) else { continue }
                let m = await Targets.run(res, files: files, complete: listErrors == 0, shouldStop: shouldStop, progress: setProgress)
                report.sent += m.copied
                report.bytes += m.bytes
                report.recycled += m.removed
                report.errors += m.errors
                report.warnings += m.warnings
                mirrored.insert(res.id)
            }
            try await api.hello(resources: resources.map(\.name))
            pc = await PcReport(api: api, jobs: resources.map(\.name))
            for res in resources {
                if shouldStop() { break }
                setProgress("\(res.name): listing…")
                let files: [LocalFile], listErrors: Int
                do { (files, listErrors) = try list(res) } catch {
                    report.warnings.append("'\(res.name)' can't be read any more (\(error.localizedDescription)); open the app to choose it again.")
                    AgentLog.write("[\(res.name)] \(error.localizedDescription)")
                    continue
                }
                if res.kind == "photos" && PHPhotoLibrary.authorizationStatus(for: .readWrite) == .limited {
                    report.warnings.append("'\(res.name)': only the photos you selected can be seen, so nothing is removed from the backup. Allow all photos in Settings.")
                }
                report.checked += files.count
                report.errors += listErrors
                let m = try await api.manifest(resource: res.name, files: files, complete: listErrors == 0)
                AgentLog.write("[\(res.name)] \(files.count) files, \(m.needed.count) to send")
                let byPath = Dictionary(files.map { ($0.path, $0) }, uniquingKeysWith: { a, _ in a })
                var resErrors = listErrors
                let shown = await ActiveRun.shared.add(job: res.name, paths: m.needed, sizes: m.needed.map { byPath[$0]?.size ?? 0 },
                                                       times: m.needed.map { byPath[$0]?.mtimeMs ?? 0 })
                for (i, p) in m.needed.enumerated() {
                    if shouldStop() { break }
                    guard let f = byPath[p] else { continue }
                    setProgress("\(res.name): \(i + 1)/\(m.needed.count) \((f.path as NSString).lastPathComponent)")
                    await ActiveRun.shared.mark(shown + i, .copying, percent: 0)
                    do {
                        report.bytes += try await upload(api: api, session: m.sessionId, resource: res.name, file: f, shouldStop: shouldStop) { percent in
                            await ActiveRun.shared.mark(shown + i, .copying, percent: percent)
                        }
                        report.sent += 1
                        await ActiveRun.shared.mark(shown + i, shouldStop() ? .waiting : .done)
                    } catch let e as ServerError where e.status == 422 || e.status == 404 {
                        resErrors += 1; report.errors += 1
                        await ActiveRun.shared.mark(shown + i, .failed)
                        AgentLog.write("[\(res.name)] '\(f.path)': \(e.message)")
                    } catch let e as ServerError {
                        throw e
                    } catch {
                        resErrors += 1; report.errors += 1
                        await ActiveRun.shared.mark(shown + i, .failed)
                        AgentLog.write("[\(res.name)] couldn't send '\(f.path)': \(error.localizedDescription)")
                    }
                }
                // Deletions are mirrored only after a full, error-free pass.
                let stopped = shouldStop()
                let fin = try await api.finish(session: m.sessionId, mirrorDeletes: res.mirrorDeletes && !stopped, errors: stopped ? 1 : resErrors)
                report.recycled += fin.recycled
                if mirrored.contains(res.id) { try await api.backupSet(resource: res.name, Targets.setJson(res, thisTarget: 1)) }
                if let w = fin.warning, !w.isEmpty { report.warnings.append(w); AgentLog.write("[\(res.name)] PC says: \(w)") }
            }
            let result = (shouldStop() ? "Paused by iOS; continues next time. " : "") + report.summary
            await MainActor.run { cfg.lastRun = Date(); cfg.lastResult = result }
            AgentLog.write("Backup finished: " + report.summary)
            await pc?.finish("done", result)
            return report
        } catch {
            let msg = (error as? ServerError)?.message ?? error.localizedDescription
            await MainActor.run { cfg.lastRun = Date(); cfg.lastResult = "Failed: " + msg }
            AgentLog.write("Backup failed: " + msg)
            await pc?.finish("failed", msg)
            throw error
        }
    }

    private static func upload(api: Api, session: String, resource: String, file: LocalFile, shouldStop: () -> Bool,
                               progress: (Int) async -> Void) async throws -> Int64 {
        // Photos are exported to a temporary file first (iCloud originals are downloaded if needed).
        let url: URL
        var temp: URL?
        switch file.source {
        case .file(let u): url = u
        case .photo(let r):
            let t = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + "-" + r.originalFilename)
            let opts = PHAssetResourceRequestOptions()
            opts.isNetworkAccessAllowed = true
            try await PHAssetResourceManager.default().writeData(for: r, toFile: t, options: opts)
            url = t; temp = t
        }
        defer { if let temp { try? FileManager.default.removeItem(at: temp) } }

        let size = Int64((try FileManager.default.attributesOfItem(atPath: url.path)[.size] as? NSNumber)?.int64Value ?? 0)
        let sha = try Api.sha256(file: url)
        var state = try await api.startUpload(session: session, resource: resource, file: file, size: size, sha256: sha)
        let h = try FileHandle(forReadingFrom: url)
        defer { try? h.close() }
        var sent: Int64 = 0
        while !state.done {
            if shouldStop() { return sent }
            // Continue where the PC is (it may already have part of the file from an earlier, interrupted run).
            try h.seek(toOffset: UInt64(state.offset))
            guard let data = try h.read(upToCount: Api.chunk), !data.isEmpty else {
                throw CocoaError(.fileReadCorruptFile, userInfo: [NSLocalizedDescriptionKey: "the file changed while backing up"])
            }
            state = try await api.sendChunk(id: state.uploadId, offset: state.offset, data: data)
            sent += Int64(data.count)
            await progress(Int(min(100, (state.done ? size : state.offset) * 100 / max(1, size))))
        }
        return sent
    }

    // MARK: listing

    static func list(_ res: Resource) throws -> ([LocalFile], Int) {
        switch res.kind {
        case "photos": return try photos()
        case "folder":
            guard let bm = res.bookmark else { throw ServerError(message: "no folder chosen") }
            return try folder(bookmark: bm)
        default: return ([], 0)
        }
    }

    /// The photo library as "2025/06/IMG_0001.HEIC" (year and month taken). Live Photos also send their video part.
    /// The second value counts what could not be listed; above zero, nothing is removed from the backup.
    private static func photos() throws -> ([LocalFile], Int) {
        let status = PHPhotoLibrary.authorizationStatus(for: .readWrite)
        guard status == .authorized || status == .limited else { throw ServerError(message: "no access to Photos") }
        let opts = PHFetchOptions()
        opts.includeAssetSourceTypes = [.typeUserLibrary, .typeCloudShared, .typeiTunesSynced]
        opts.sortDescriptors = [NSSortDescriptor(key: "creationDate", ascending: true)]
        let assets = PHAsset.fetchAssets(with: opts)
        let ym = DateFormatter()
        ym.dateFormat = "yyyy/MM"
        ym.locale = Locale(identifier: "en_US_POSIX")
        var out: [LocalFile] = []
        var seen = Set<String>()
        // With "selected photos only", the photos left out would look deleted.
        var unlisted = status == .limited ? 1 : 0
        assets.enumerateObjects { asset, _, _ in
            let folder = ym.string(from: asset.creationDate ?? Date(timeIntervalSince1970: 0))
            let mtime = Int64(((asset.modificationDate ?? asset.creationDate ?? Date()).timeIntervalSince1970 * 1000).rounded())
            for r in PHAssetResource.assetResources(for: asset) where [.photo, .video, .audio, .pairedVideo].contains(r.type) {
                let size = (r.value(forKey: "fileSize") as? NSNumber)?.int64Value ?? -1
                if size < 0 { unlisted += 1; continue } // can't tell the size without downloading it; picked up next time
                var path = "\(folder)/\(r.originalFilename)"
                if !seen.insert(path.lowercased()).inserted {
                    // Two photos with the same name in one month: add part of the photo's id.
                    let tag = asset.localIdentifier.prefix(8).filter { $0.isLetter || $0.isNumber }
                    path = "\(folder)/\(tag)_\(r.originalFilename)"
                    seen.insert(path.lowercased())
                }
                guard Api.safePath(path) else { continue }
                out.append(LocalFile(path: path, size: size, mtimeMs: mtime, source: .photo(r)))
            }
        }
        return (out, unlisted)
    }

    /// Walks a folder the user picked in the Files app. Hidden files (and iCloud placeholders) and links are skipped.
    private static func folder(bookmark: Data) throws -> ([LocalFile], Int) {
        var stale = false
        let root = try URL(resolvingBookmarkData: bookmark, bookmarkDataIsStale: &stale)
        guard root.startAccessingSecurityScopedResource() else { throw ServerError(message: "no permission for the folder") }
        // Access stays open while the app runs so uploads can read the files; iOS ends it with the process.
        let keys: [URLResourceKey] = [.isRegularFileKey, .isDirectoryKey, .isSymbolicLinkKey, .fileSizeKey, .contentModificationDateKey]
        var errors = 0
        let e = FileManager.default.enumerator(at: root, includingPropertiesForKeys: keys, options: []) { _, _ in
            errors += 1
            return true
        }
        let rootPath = root.standardizedFileURL.path
        var out: [LocalFile] = []
        while let u = e?.nextObject() as? URL {
            guard let v = try? u.resourceValues(forKeys: Set(keys)) else { errors += 1; continue }
            // Hidden items stay out. A ".name.icloud" placeholder is a file that exists but isn't on this device.
            if u.lastPathComponent.hasPrefix(".") {
                if u.pathExtension == "icloud" { errors += 1 } else if v.isDirectory == true { e?.skipDescendants() }
                continue
            }
            if v.isSymbolicLink == true || v.isRegularFile != true { continue }
            let full = u.standardizedFileURL.path
            guard full.hasPrefix(rootPath + "/") else { continue }
            let rel = String(full.dropFirst(rootPath.count + 1))
            guard Api.safePath(rel) else { continue }
            let mtime = Int64(((v.contentModificationDate ?? Date()).timeIntervalSince1970 * 1000).rounded())
            out.append(LocalFile(path: rel, size: Int64(v.fileSize ?? 0), mtimeMs: mtime, source: .file(u)))
        }
        return (out, errors)
    }

    // MARK: restore

    /// Copies a resource from the PC into a folder picked in the Files app. Files already there are left alone.
    static func restore(resource: String, into folder: URL) async throws -> (restored: Int, skipped: Int) {
        let cfg = Config.shared
        guard let token = cfg.token else { throw ServerError(message: "Not paired") }
        let api = Api(server: cfg.server, pinned: cfg.fingerprint, token: token)
        guard folder.startAccessingSecurityScopedResource() else { throw ServerError(message: "no permission for that folder") }
        defer { folder.stopAccessingSecurityScopedResource() }
        let files = try await api.files(resource: resource)
        var restored = 0, skipped = 0
        let fm = FileManager.default
        let rootPath = folder.standardizedFileURL.path
        for (i, f) in files.enumerated() {
            guard Api.safePath(f.path) else { skipped += 1; continue }
            let dest = folder.appendingPathComponent(f.path)
            guard dest.standardizedFileURL.path.hasPrefix(rootPath + "/") else { skipped += 1; continue }
            if fm.fileExists(atPath: dest.path) { skipped += 1; continue }
            setProgress("Restoring \(i + 1)/\(files.count) \((f.path as NSString).lastPathComponent)")
            try fm.createDirectory(at: dest.deletingLastPathComponent(), withIntermediateDirectories: true)
            let tmp = fm.temporaryDirectory.appendingPathComponent(UUID().uuidString)
            try await api.download(resource: resource, path: f.path, to: tmp)
            guard try Api.sha256(file: tmp).caseInsensitiveCompare(f.sha256) == .orderedSame else {
                try? fm.removeItem(at: tmp)
                AgentLog.write("Restore: '\(f.path)' arrived damaged; skipped")
                skipped += 1
                continue
            }
            try fm.moveItem(at: tmp, to: dest)
            try? fm.setAttributes([.modificationDate: Date(timeIntervalSince1970: Double(f.mtimeUnixMs) / 1000)], ofItemAtPath: dest.path)
            restored += 1
        }
        setProgress("")
        AgentLog.write("Restored \(restored) file(s) of '\(resource)'" + (skipped > 0 ? ", \(skipped) already there or skipped" : ""))
        return (restored, skipped)
    }

    /// Adds photos and videos from the PC back into the photo library (as new items: the library can't tell
    /// which ones it already has, so use this on a new or reset device).
    static func restoreToPhotos(resource: String) async throws -> (restored: Int, skipped: Int) {
        let cfg = Config.shared
        guard let token = cfg.token else { throw ServerError(message: "Not paired") }
        guard await PHPhotoLibrary.requestAuthorization(for: .addOnly) == .authorized else { throw ServerError(message: "no permission to add to Photos") }
        let api = Api(server: cfg.server, pinned: cfg.fingerprint, token: token)
        let files = try await api.files(resource: resource)
        var restored = 0, skipped = 0
        for (i, f) in files.enumerated() {
            let ext = (f.path as NSString).pathExtension
            guard let type = UTType(filenameExtension: ext), type.conforms(to: .image) || type.conforms(to: .movie) else { skipped += 1; continue }
            setProgress("Adding to Photos \(i + 1)/\(files.count)")
            let tmp = FileManager.default.temporaryDirectory.appendingPathComponent(UUID().uuidString + "." + ext)
            defer { try? FileManager.default.removeItem(at: tmp) }
            try await api.download(resource: resource, path: f.path, to: tmp)
            do {
                try await PHPhotoLibrary.shared().performChanges {
                    let req = PHAssetCreationRequest.forAsset()
                    req.addResource(with: type.conforms(to: .movie) ? .video : .photo, fileURL: tmp, options: nil)
                }
                restored += 1
            } catch {
                skipped += 1
                AgentLog.write("Photos refused '\(f.path)': \(error.localizedDescription)")
            }
        }
        setProgress("")
        AgentLog.write("Added \(restored) item(s) from '\(resource)' to Photos")
        return (restored, skipped)
    }
}
