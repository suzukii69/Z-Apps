import SwiftUI

/// The "Active Job panel": the running backup's files as a tree of jobs and folders that open and close.
struct ActivePanel: View {
    @EnvironmentObject var cfg: Config
    @EnvironmentObject var state: BackupState
    @ObservedObject private var run = ActiveRun.shared
    @State private var closed: Set<String> = []

    var body: some View {
        if !run.items.isEmpty {
            Section("Active Job panel") {
                Toggle("Keep current file in view", isOn: $cfg.keepInView).font(.footnote)
                let lines = run.lines(closed: closed, keepInView: cfg.keepInView && state.running)
                ScrollViewReader { proxy in
                    ScrollView {
                        LazyVStack(alignment: .leading, spacing: 6) {
                            ForEach(lines) { line in row(line).id(line.id) }
                        }
                    }
                    .frame(height: 300)
                    .onChange(of: run.tick) { _ in
                        if cfg.keepInView, state.running, let first = lines.first { proxy.scrollTo(first.id, anchor: .top) }
                    }
                }
            }
        }
    }

    /// Chevron, folder or page, name, then the mark and the size: the layout sync programs use.
    @ViewBuilder private func row(_ line: ActiveLine) -> some View {
        let file = line.file
        let content = HStack(spacing: 4) {
            Text(file == nil ? (line.open ? "⌄" : "›") : "").frame(width: 10)
            Image(systemName: file != nil ? "doc" : line.depth == 0 ? "arrow.triangle.2.circlepath" : "folder.fill")
                .foregroundStyle(file != nil ? Color.gray : line.depth == 0 ? Color.blue : Color.yellow)
            Text(line.name).lineLimit(1).truncationMode(.middle).fontWeight(file == nil ? .bold : .regular)
            Spacer()
            mark(line)
            Text(ByteCountFormatter.string(fromByteCount: file?.size ?? line.size, countStyle: .binary))
                .fontWeight(file == nil ? .bold : .regular)
                .frame(width: 80, alignment: .trailing)
                .padding(.vertical, 2)
                .background(Color.blue.opacity(0.08))
        }
        .font(.footnote)
        .padding(.leading, CGFloat(line.depth * 12))
        if file == nil {
            Button {
                if closed.remove(line.id) == nil { closed.insert(line.id) }
            } label: { content.contentShape(Rectangle()) }
            .buttonStyle(.plain)
        } else {
            content
        }
    }

    @ViewBuilder private func mark(_ line: ActiveLine) -> some View {
        if let file = line.file {
            switch file.state {
            case .copying: MovingArrow(percent: file.percent)
            case .waiting: Text("⇨").foregroundStyle(.gray)
            case .done: Text("=").bold().foregroundStyle(.green)
            case .failed: Text("!").bold().foregroundStyle(.red)
            }
        } else if line.failed > 0 {
            Text("!").bold().foregroundStyle(.red)
        } else if line.done == line.total {
            Text("=").bold().foregroundStyle(.green)
        } else {
            Text("\(line.done)/\(line.total)").foregroundStyle(.gray)
        }
    }
}

/// The busy mark: neon green arrows chasing each other round a circle.
private struct MovingArrow: View {
    let percent: Int?
    @State private var turned = false

    var body: some View {
        HStack(spacing: 2) {
            Image(systemName: "arrow.triangle.2.circlepath").fontWeight(.heavy)
                .foregroundStyle(Color(red: 0.13, green: 0.77, blue: 0.04))
                .rotationEffect(.degrees(turned ? 360 : 0))
                .animation(.linear(duration: 0.9).repeatForever(autoreverses: false), value: turned)
                .onAppear { turned = true }
            if let percent { Text("\(percent)%") }
        }
    }
}
