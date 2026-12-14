import Photos
import SwiftUI
import UniformTypeIdentifiers

struct ContentView: View {
    @EnvironmentObject var cfg: Config
    @EnvironmentObject var state: BackupState

    var body: some View {
        NavigationStack {
            if cfg.isPaired { MainScreen() } else { PairScreen() }
        }
    }
}

// MARK: - Pairing

struct PairScreen: View {
    @EnvironmentObject var cfg: Config
    @State private var address = ""
    @State private var code = ""
    @State private var seen: String?       // fingerprint the PC presented
    @State private var serverName = ""
    @State private var busy = false
    @State private var message = ""

    var body: some View {
        Form {
            Section {
                Text("On the PC, open SyncSamurai Pro → Devices, turn on device backups and press \"Pair a device\". Then enter the PC's address and the 6-digit code it shows.")
                    .font(.callout).foregroundStyle(.secondary)
            }
            Section("PC address") {
                TextField("e.g. 192.168.1.20 or mypc.local", text: $address)
                    .textInputAutocapitalization(.never).autocorrectionDisabled().keyboardType(.URL)
                Button("Connect") { Task { await connect() } }.disabled(address.isEmpty || busy)
            }
            if let seen {
                Section("Check the PC") {
                    Text("Make sure the PC named \"\(serverName)\" shows this security code:")
                    Text(Api.short(seen)).font(.system(.body, design: .monospaced)).textSelection(.enabled)
                    TextField("6-digit pairing code", text: $code).keyboardType(.numberPad)
                    Button("The codes match – pair") { Task { await pair() } }.disabled(code.count != 6 || busy)
                }
            }
            if !message.isEmpty { Section { Text(message).foregroundStyle(.red) } }
            Section { } footer: { Text("SyncSamurai Pro - Sync Backup Agent v\(Api.version)") }
        }
        .navigationTitle("SyncSamurai Pro - Sync Backup Agent")
    }

    private func connect() async {
        busy = true; defer { busy = false }
        message = ""; seen = nil
        let api = Api(server: address, pinned: nil)
        do {
            let info = try await api.info()
            guard info.product == "SyncSamurai" else { message = "That isn't a SyncSamurai PC."; return }
            guard info.pairingOpen else { message = "Pairing isn't open on the PC. Press \"Pair a device\" there first."; return }
            serverName = info.serverName
            seen = api.seenFingerprint
        } catch { message = (error as? ServerError)?.message ?? error.localizedDescription }
    }

    private func pair() async {
        guard let seen else { return }
        busy = true; defer { busy = false }
        let api = Api(server: address, pinned: seen) // from now on only this certificate is accepted
        do {
            let r = try await api.pair(code: code, deviceName: UIDevice.current.name)
            cfg.server = address
            cfg.fingerprint = seen
            cfg.serverName = r.serverName
            cfg.deviceId = r.deviceId
            cfg.token = r.token
            if cfg.resources.isEmpty { cfg.resources = [Resource(name: "Photos", kind: "photos")] }
            AgentLog.write("Paired with \(r.serverName)")
            Scheduler.schedule()
        } catch { message = (error as? ServerError)?.message ?? error.localizedDescription }
    }
}

// MARK: - Main

struct MainScreen: View {
    @EnvironmentObject var cfg: Config
    @EnvironmentObject var state: BackupState
    @State private var picking = false
    @State private var alert: String?
    @State private var confirmUnpair = false

    var body: some View {
        Form {
            Section("Backed up to") {
                LabeledContent("PC", value: cfg.serverName)
                LabeledContent("Address", value: cfg.server)
                if let last = cfg.lastRun {
                    LabeledContent("Last backup", value: last.formatted(date: .abbreviated, time: .shortened))
                }
                if !cfg.lastResult.isEmpty { Text(cfg.lastResult).font(.footnote).foregroundStyle(.secondary) }
            }

            Section {
                ForEach($cfg.resources) { $r in
                    VStack(alignment: .leading) {
                        Toggle(isOn: $r.enabled) {
                            HStack {
                                if !(r.extraTargets ?? []).isEmpty { FanOutIcon() }
                                Text(r.name)
                                if let n = r.extraTargets?.count, n > 0 { Text("×\(n + 1)").font(.caption).bold() }
                            }
                        }
                        NavigationLink("Targets…") { TargetsScreen(id: r.id) }.font(.footnote)
                        Toggle("Remove from the PC when deleted here (kept in its Recycle folder)", isOn: $r.mirrorDeletes)
                            .font(.footnote).disabled(!r.enabled)
                    }
                }
                .onDelete { cfg.resources.remove(atOffsets: $0) }
                if !cfg.resources.contains(where: { $0.kind == "photos" }) {
                    Button("Add the photo library") { cfg.resources.append(Resource(name: "Photos", kind: "photos")) }
                }
                Button("Add a folder from Files…") { picking = true }
            } header: { Text("What to back up") } footer: {
                Text("Folders can be on this device, in iCloud Drive or another Files location. Swipe left to remove one.")
            }

            Section("When") {
                Picker("Automatic backups", selection: $cfg.everyHours) {
                    Text("Off").tag(0)
                    Text("Every 6 hours").tag(6)
                    Text("Every 12 hours").tag(12)
                    Text("Daily").tag(24)
                    Text("Weekly").tag(168)
                }
                Toggle("Only on Wi-Fi", isOn: $cfg.wifiOnly)
                Toggle("Only while charging", isOn: $cfg.chargingOnly)
                Toggle("Pause all automatic backups", isOn: $cfg.paused)
                Text("iOS picks the exact time, usually overnight. Opening the app now and then helps it run on time.")
                    .font(.footnote).foregroundStyle(.secondary)
            }
            .onChange(of: cfg.everyHours) { _ in Scheduler.schedule() }
            .onChange(of: cfg.chargingOnly) { _ in Scheduler.schedule() }
            .onChange(of: cfg.paused) { _ in Scheduler.schedule() }

            ActivePanel()

            Section {
                if state.running {
                    HStack { ProgressView(); Text(state.progress).font(.footnote) }
                } else {
                    Button("Back up now") { Task { await backupNow() } }
                }
                NavigationLink("Restore…") { RestoreScreen() }
                NavigationLink("Log") { LogScreen() }
            }

            Section {
                Button("Unpair from this PC", role: .destructive) { confirmUnpair = true }
            } footer: {
                Text("SyncSamurai Pro - Sync Backup Agent v\(Api.version)")
            }
        }
        .navigationTitle("SyncSamurai Pro - Sync Backup Agent")
        .task { await askForPhotos() }
        .fileImporter(isPresented: $picking, allowedContentTypes: [.folder]) { result in add(result) }
        .alert(alert ?? "", isPresented: Binding(get: { alert != nil }, set: { if !$0 { alert = nil } })) { Button("OK") {} }
        .confirmationDialog("Unpair? Backups already on the PC stay there.", isPresented: $confirmUnpair, titleVisibility: .visible) {
            Button("Unpair", role: .destructive) { cfg.unpair(); Scheduler.schedule() }
        }
    }

    private func askForPhotos() async {
        if cfg.resources.contains(where: { $0.kind == "photos" && $0.enabled }),
           PHPhotoLibrary.authorizationStatus(for: .readWrite) == .notDetermined {
            _ = await PHPhotoLibrary.requestAuthorization(for: .readWrite)
        }
    }

    private func add(_ result: Result<URL, Error>) {
        guard case .success(let url) = result else { return }
        guard url.startAccessingSecurityScopedResource() else { alert = "iOS didn't allow access to that folder."; return }
        defer { url.stopAccessingSecurityScopedResource() }
        do {
            let bm = try url.bookmarkData(options: .minimalBookmark, includingResourceValuesForKeys: nil, relativeTo: nil)
            var name = url.lastPathComponent
            var n = 2
            while cfg.resources.contains(where: { $0.name.caseInsensitiveCompare(name) == .orderedSame }) { name = "\(url.lastPathComponent) (\(n))"; n += 1 }
            cfg.resources.append(Resource(name: name, kind: "folder", bookmark: bm))
        } catch { alert = "Couldn't keep access to that folder: \(error.localizedDescription)" }
    }

    private func backupNow() async {
        do { try await Backup.run() } catch { alert = (error as? ServerError)?.message ?? error.localizedDescription }
    }
}

// MARK: - Restore

struct RestoreScreen: View {
    @EnvironmentObject var cfg: Config
    @EnvironmentObject var state: BackupState
    @State private var resources: [String] = []
    @State private var chosen: String?
    @State private var picking = false
    @State private var message = ""
    @State private var loading = true
    @State private var fromTarget: URL?
    @State private var pickingFrom = false
    @State private var pickingTo = false

    var body: some View {
        List {
            Section {
                Text("Copies a backup from the PC back to this device. Files already there are left alone.")
                    .font(.footnote).foregroundStyle(.secondary)
            }
            Section {
                Button("Restore from a target folder…") { pickingFrom = true }
                    .fileImporter(isPresented: $pickingFrom, allowedContentTypes: [.folder]) { result in
                        guard case .success(let url) = result else { return }
                        fromTarget = url
                        message = "Now choose where to put the files."
                        pickingTo = true
                    }
                if fromTarget != nil {
                    Button("Choose where to put the files…") { pickingTo = true }
                        .fileImporter(isPresented: $pickingTo, allowedContentTypes: [.folder]) { result in
                            guard case .success(let url) = result, let from = fromTarget else { return }
                            do {
                                let (n, s) = try Targets.restore(from: from, to: url)
                                message = "Restored \(n) file(s)" + (s > 0 ? "; \(s) were already there." : ".")
                                fromTarget = nil
                            } catch { message = (error as? ServerError)?.message ?? error.localizedDescription }
                        }
                }
            }
            if loading { ProgressView() }
            ForEach(resources, id: \.self) { r in
                Section(r) {
                    Button("Into a folder in Files…") { chosen = r; picking = true }
                    Button("Into the photo library (adds copies)") { Task { await toPhotos(r) } }
                }
            }
            if state.running { HStack { ProgressView(); Text(state.progress).font(.footnote) } }
            if !message.isEmpty { Section { Text(message) } }
        }
        .navigationTitle("Restore")
        .disabled(state.running)
        .task { await load() }
        .fileImporter(isPresented: $picking, allowedContentTypes: [.folder]) { result in
            guard case .success(let url) = result, let r = chosen else { return }
            Task { await toFolder(r, url) }
        }
    }

    private func api() -> Api { Api(server: cfg.server, pinned: cfg.fingerprint, token: cfg.token) }

    private func load() async {
        defer { loading = false }
        do { resources = try await api().resources() }
        catch { message = (error as? ServerError)?.message ?? error.localizedDescription }
    }

    private func toFolder(_ r: String, _ url: URL) async {
        state.running = true; defer { state.running = false }
        do {
            let (n, s) = try await Backup.restore(resource: r, into: url)
            message = "Restored \(n) file(s)" + (s > 0 ? "; \(s) were already there or skipped." : ".")
        } catch { message = (error as? ServerError)?.message ?? error.localizedDescription }
    }

    private func toPhotos(_ r: String) async {
        state.running = true; defer { state.running = false }
        do {
            let (n, s) = try await Backup.restoreToPhotos(resource: r)
            message = "Added \(n) item(s) to Photos" + (s > 0 ? "; \(s) skipped (not photos or videos)." : ".")
        } catch { message = (error as? ServerError)?.message ?? error.localizedDescription }
    }
}

struct LogScreen: View {
    @State private var lines: [String] = []
    var body: some View {
        List(lines.reversed(), id: \.self) { Text($0).font(.system(.footnote, design: .monospaced)) }
            .navigationTitle("Log")
            .onAppear { lines = AgentLog.recent() }
    }
}
