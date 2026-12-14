import Foundation
import Network

/// Wi-Fi check for the "only on Wi-Fi" setting (cellular and personal hotspots count as not Wi-Fi).
enum WifiCheck {
    static func onWifi(timeout: TimeInterval = 3) -> Bool {
        let monitor = NWPathMonitor()
        let done = DispatchSemaphore(value: 0)
        var wifi = false
        monitor.pathUpdateHandler = { path in
            wifi = path.status == .satisfied && path.usesInterfaceType(.wifi) && !path.isExpensive
            done.signal()
        }
        monitor.start(queue: DispatchQueue(label: "ssagent.net"))
        _ = done.wait(timeout: .now() + timeout)
        monitor.cancel()
        return wifi
    }
}
