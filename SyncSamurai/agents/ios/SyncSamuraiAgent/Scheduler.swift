import BackgroundTasks
import Foundation

/// Background backups through BGTaskScheduler. iOS decides the exact time (usually overnight while charging);
/// the "every N hours" setting is the earliest it may run again. If iOS stops the task early, the next run continues.
enum Scheduler {
    static let taskId = "com.syncsamurai.agent.backup"

    static func register() {
        BGTaskScheduler.shared.register(forTaskWithIdentifier: taskId, using: nil) { task in
            handle(task as! BGProcessingTask)
        }
    }

    static func schedule() {
        let cfg = Config.shared
        BGTaskScheduler.shared.cancel(taskRequestWithIdentifier: taskId)
        guard cfg.isPaired, cfg.everyHours > 0, !cfg.paused else { return }
        let req = BGProcessingTaskRequest(identifier: taskId)
        req.requiresNetworkConnectivity = true
        req.requiresExternalPower = cfg.chargingOnly
        let next = (cfg.lastRun ?? .distantPast).addingTimeInterval(Double(cfg.everyHours) * 3600)
        req.earliestBeginDate = max(next, Date().addingTimeInterval(15 * 60))
        do { try BGTaskScheduler.shared.submit(req) }
        catch { AgentLog.write("Couldn't schedule background backups: \(error.localizedDescription)") }
    }

    private static func handle(_ task: BGProcessingTask) {
        schedule() // the next one
        let stopFlag = StopFlag()
        let work = Task {
            var ok = true
            if Config.shared.wifiOnly && !WifiCheck.onWifi() {
                AgentLog.write("Background backup skipped: not on Wi-Fi")
            } else {
                do { try await Backup.run(shouldStop: { stopFlag.value }) } catch { ok = false }
            }
            task.setTaskCompleted(success: ok && !stopFlag.value)
        }
        task.expirationHandler = {
            stopFlag.value = true
            _ = work
        }
    }
}

final class StopFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var v = false
    var value: Bool {
        get { lock.lock(); defer { lock.unlock() }; return v }
        set { lock.lock(); v = newValue; lock.unlock() }
    }
}
