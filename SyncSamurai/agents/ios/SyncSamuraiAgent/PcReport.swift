import Foundation

/// Tells the PC about once a second what a backup is copying, for its Device Monitor. It must never get in the backup's
/// way: a report that fails is simply made again with the next one.
@MainActor final class PcReport {
    private let api: Api
    private let names: [String]
    private let runId = UUID().uuidString.replacingOccurrences(of: "-", with: "")
    private let started = Date()
    private var told: Int64 = 0
    private var loop: Task<Void, Never>?
    private let filesAReport = 1500

    init(api: Api, jobs: [String]) {
        self.api = api
        names = jobs
        loop = Task { [weak self] in
            while !Task.isCancelled {
                _ = await self?.send("running", "")
                try? await Task.sleep(nanoseconds: 1_000_000_000)
            }
        }
    }

    /// How it ended ("done" or "failed"), and any files still to tell about.
    func finish(_ state: String, _ message: String) async {
        loop?.cancel()
        await loop?.value
        var rounds = 0
        while await send(state, message), rounds < 100 { rounds += 1 }
    }

    private func send(_ state: String, _ message: String) async -> Bool {
        let run = ActiveRun.shared
        let (files, seq) = run.changedSince(told, max: filesAReport)
        let elapsed = Int64(Date().timeIntervalSince(started) * 1000)
        var listed = names
        var byJob: [String: [ActiveItem]] = [:]
        for item in run.items {
            if byJob[item.job] == nil && !listed.contains(item.job) { listed.append(item.job) }
            byJob[item.job, default: []].append(item)
        }
        let jobs: [[String: Any]] = listed.map { name in
            let items = byJob[name] ?? []
            let sent = items.filter { $0.state == .done }
            let left = items.contains { $0.state == .waiting || $0.state == .copying }
            let jobState = items.isEmpty ? (state == "running" ? "waiting" : "done") : !left ? "done" : state == "running" ? "sending" : "failed"
            let bytes = items.reduce(Int64(0)) { $0 + $1.size }
            return ["name": name, "state": jobState, "files": items.count, "bytes": bytes, "filesToSend": items.count, "bytesToSend": bytes,
                    "filesSent": sent.count, "bytesSent": sent.reduce(Int64(0)) { $0 + $1.size },
                    "errors": items.filter { $0.state == .failed }.count, "durationMs": elapsed]
        }
        let current = run.items.last { $0.state == .copying }.map { $0.folder.isEmpty ? $0.name : "\($0.folder)/\($0.name)" } ?? ""
        do {
            try await api.progress(["runId": runId, "state": state, "startedUnixMs": Int64(started.timeIntervalSince1970 * 1000),
                                    "durationMs": elapsed, "currentFile": state == "running" ? current : "", "message": message,
                                    "jobs": jobs, "files": files])
            told = seq
            return files.count == filesAReport
        } catch {
            return false
        }
    }
}
