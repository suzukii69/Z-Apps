import SwiftUI

@main
struct SyncSamuraiAgentApp: App {
    @Environment(\.scenePhase) private var phase

    init() {
        Scheduler.register()
    }

    var body: some Scene {
        WindowGroup {
            ContentView()
                .environmentObject(Config.shared)
                .environmentObject(BackupState.shared)
        }
        .onChange(of: phase) { p in
            if p == .background { Scheduler.schedule() }
        }
    }
}
