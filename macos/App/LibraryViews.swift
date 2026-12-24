import AppKit
import SwiftUI
import QuickLookThumbnailing

@MainActor
struct MacLibrarySidebar: View {
    @ObservedObject var model: MacLibraryModel
    var body: some View {
        VStack(spacing: 0) {
            List(selection: $model.selection) {
                Section {
                    item(.recent)
                    item(.shared)
                }
                Section("Favorites") {
                    item(.send)
                    item(.images)
                    item(.downloads)
                    item(.settings)
                }
            }
            .listStyle(.sidebar)
            .scrollContentBackground(.hidden)
            .padding(.top, 8)
            VStack(alignment: .leading, spacing: 6) {
                HStack(spacing: 7) {
                    Circle().fill(model.enabled ? Color.green : Color.secondary).frame(width: 6, height: 6)
                    Text(model.status).lineLimit(2)
                }.font(.caption).foregroundStyle(.secondary)
                Text("Seamless. Simple. Wireless.").font(.caption2).foregroundStyle(.tertiary)
            }.frame(maxWidth: .infinity, alignment: .leading).padding(18)
        }
    }
    private func item(_ section: LibrarySection) -> some View {
        Label(section.title, systemImage: section.symbol)
            .padding(.vertical, 3).tag(section)
    }
}

@MainActor
struct MacLibraryContent: View {
    @ObservedObject var model: MacLibraryModel
    @ObservedObject var sender: MacSender
    @Environment(\.accessibilityReduceMotion) private var reduced
    var body: some View {
        VStack(spacing: 0) {
            ZStack(alignment: .topLeading) {
                page.id(model.section)
                    .transition(.asymmetric(insertion: .opacity.combined(with: .offset(y: reduced ? 0 : 9)), removal: .opacity))
            }
            .frame(maxWidth: .infinity, maxHeight: .infinity)
            .clipped()
            .animation(reduced ? nil : .easeInOut(duration: 0.22), value: model.section)
            if !model.notice.isEmpty {
                HStack(alignment: .top, spacing: 10) {
                    Image(systemName: "info.circle").foregroundStyle(.secondary)
                    Text(model.notice).font(.callout).textSelection(.enabled)
                    Spacer(minLength: 0)
                }.padding(14).frame(maxWidth: .infinity, alignment: .leading)
                    .background(.bar)
            }
        }.background(Color(nsColor: .windowBackgroundColor))
    }

    @ViewBuilder private var page: some View {
        switch model.section {
        case .send: MacSendView(sender: sender)
        case .settings: MacLibrarySettings(model: model)
        case .images: images
        default: library
        }
    }

    private var library: some View {
        VStack(spacing: 0) {
            if model.visibleFiles.isEmpty {
                ScrollView { MacLibraryWelcome().padding(.horizontal, 28).padding(.top, 40) }
            } else {
                HStack {
                    Text("\(model.visibleFiles.count) received files").foregroundStyle(.secondary)
                    Spacer()
                    Button {
                        if let file = model.records.first(where: { $0.id == model.selectedFile }) { model.preview(file) }
                    } label: { Image(systemName: "eye") }
                    .keyboardShortcut(.space, modifiers: [])
                    .help("Quick Look")
                    .disabled(model.selectedFile == nil)
                    Button { model.action?(.openFolder) } label: { Label("Open Folder", systemImage: "folder") }
                }.padding(20)
                Table(model.visibleFiles, selection: $model.selectedFile) {
                    TableColumn("Name") { file in
                        HStack(spacing: 9) {
                            Image(nsImage: NSWorkspace.shared.icon(forFile: file.path)).resizable().frame(width: 22, height: 22)
                            Text(file.name).lineLimit(1)
                        }
                        .contentShape(Rectangle())
                        .onTapGesture(count: 2) { model.open(file) }
                        .contextMenu { fileMenu(file) }
                    }.width(min: 170, ideal: 300)
                    TableColumn("Date Received") { file in Text(file.date, format: .dateTime.day().month(.abbreviated).hour().minute()) }.width(min: 120, ideal: 160)
                    TableColumn("Size") { file in Text(file.formattedSize) }.width(80)
                    TableColumn("From", value: \.sender).width(80)
                }.tableStyle(.inset(alternatesRowBackgrounds: true))
            }
        }
    }

    private var images: some View {
        ScrollView {
            if model.visibleFiles.isEmpty {
                VStack(spacing: 12) {
                    Image(systemName: "photo.on.rectangle").font(.system(size: 42, weight: .light)).foregroundStyle(.secondary)
                    Text("No Received Images").font(.title2.weight(.semibold))
                    Text("Images received through NuvioDrop will appear here.").foregroundStyle(.secondary)
                }.frame(maxWidth: .infinity).padding(.top, 100)
            } else {
                LazyVGrid(columns: [GridItem(.adaptive(minimum: 135, maximum: 200), spacing: 20)], spacing: 22) {
                    ForEach(model.visibleFiles) { file in
                        VStack(spacing: 7) {
                            MacFileThumbnail(file: file).frame(height: 125)
                            Text(file.name).font(.caption).lineLimit(1)
                        }.contentShape(Rectangle()).onTapGesture(count: 2) { model.preview(file) }
                            .contextMenu { fileMenu(file) }
                    }
                }.padding(24)
            }
        }
    }

    @ViewBuilder private func fileMenu(_ file: MacReceivedFile) -> some View {
        Button("Open") { model.open(file) }
        Button("Quick Look") { model.preview(file) }
        Button("Show in Finder") { model.reveal(file) }
    }
}

private struct MacHeroArtwork: View {
    private static let artwork: NSImage? = {
        guard let url = Bundle.main.url(forResource: "TransferHero", withExtension: "png") else { return nil }
        return NSImage(contentsOf: url)
    }()
    var body: some View {
        GeometryReader { area in
            let width = area.size.width
            let height = width * 0.9
            ZStack(alignment: .top) {
                if let image = Self.artwork {
                    Image(nsImage: image).resizable().interpolation(.high)
                        .scaledToFit()
                        .frame(width: width, height: width * 4 / 3, alignment: .top)
                        .offset(y: -width * 0.12)
                }
            }
            .frame(width: width, height: height, alignment: .top)
            .clipped()
            .mask(LinearGradient(stops: [
                .init(color: .black, location: 0),
                .init(color: .black, location: 0.48),
                .init(color: .black.opacity(0.90), location: 0.64),
                .init(color: .black.opacity(0.38), location: 0.82),
                .init(color: .clear, location: 1)
            ], startPoint: .top, endPoint: .bottom))
        }
        .aspectRatio(1 / 0.9, contentMode: .fit)
        .accessibilityHidden(true)
    }
}

private struct MacLibraryWelcome: View {
    var body: some View {
        HStack(alignment: .top, spacing: 10) {
            VStack(alignment: .leading, spacing: 12) {
                Text("NuvioDrop").font(.system(size: 34, weight: .bold))
                Text("Send photos, videos and files between your phone and Mac. Wireless, original quality, right on your local network.")
                    .font(.system(size: 15)).fixedSize(horizontal: false, vertical: true)
                Text("No recent files here.\nOpen NuvioDrop on your iPhone or Android, select files and tap Send to PC.")
                    .font(.callout).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }.frame(maxWidth: .infinity, alignment: .leading).padding(.top, 46)
            MacHeroArtwork().frame(minWidth: 230, maxWidth: 400, alignment: .top)
        }.frame(minHeight: 370, alignment: .top)
    }
}

private struct MacFileThumbnail: View {
    let file: MacReceivedFile
    @State private var image: NSImage?
    @State private var request: QLThumbnailGenerator.Request?
    var body: some View {
        ZStack {
            RoundedRectangle(cornerRadius: 9).fill(Color(nsColor: .controlBackgroundColor))
            if let image { Image(nsImage: image).resizable().scaledToFit().padding(4) }
            else { Image(systemName: "photo").font(.largeTitle).foregroundStyle(.secondary) }
        }
        .clipShape(RoundedRectangle(cornerRadius: 9))
        .onAppear {
            guard request == nil else { return }
            let job = QLThumbnailGenerator.Request(fileAt: file.url, size: CGSize(width: 240, height: 240),
                                                    scale: NSScreen.main?.backingScaleFactor ?? 1, representationTypes: .thumbnail)
            request = job
            QLThumbnailGenerator.shared.generateBestRepresentation(for: job) { thumbnail, _ in
                DispatchQueue.main.async { image = thumbnail?.nsImage }
            }
        }
        .onDisappear { if let request { QLThumbnailGenerator.shared.cancel(request) }; request = nil }
    }
}

@MainActor
private struct MacLibrarySettings: View {
    @ObservedObject var model: MacLibraryModel
    @AppStorage("reduceTransferMotion") private var reduceMotion = false
    @AppStorage("playTransferSound") private var sound = true
    @State private var forget = false
    var body: some View {
        Form {
            Section {
                Toggle("Receive files from phones", isOn: Binding(get: { model.enabled }, set: { _ in model.action?(.receiving) }))
                    .disabled(model.busy)
                LabeledContent("Save received files to") {
                    VStack(alignment: .trailing, spacing: 8) {
                        Text(model.folder.path).font(.callout).foregroundStyle(.secondary).textSelection(.enabled)
                        HStack {
                            Button("Choose…") { model.action?(.folder) }.disabled(model.busy)
                            Button("Open in Finder") { model.action?(.openFolder) }
                        }
                    }
                }
            } header: { Text("Receiving") }
            Section {
                Toggle("Reduce transfer motion", isOn: $reduceMotion)
                Toggle("Play a sound when transfer starts", isOn: $sound)
                Button("Preview Transfer Animation") { model.action?(.demo) }.disabled(model.busy)
            } header: { Text("Appearance & Sound") }
            Section {
                LabeledContent("Connection", value: "Local Wi-Fi or Ethernet")
                Text("This Mac receiver uses Wi-Fi with approval. Nearby BLE reception is unavailable in this Mac release.")
                    .font(.callout).foregroundStyle(.secondary)
                HStack {
                    Button("Bluetooth Compatibility…") { model.action?(.compatibility) }
                    Button("Backup QR Code…") { model.action?(.qr) }.disabled(model.busy || !model.enabled)
                }
                Button("Forget Paired Phones…") { forget = true }.disabled(model.busy || !model.enabled)
            } header: { Text("Devices") }
            Section {
                LabeledContent("NuvioDrop for macOS", value: "0.3.1")
                Text("Seamless. Simple. Wireless.").foregroundStyle(.secondary)
            }
        }.formStyle(.grouped)
            .confirmationDialog("Forget paired phones?", isPresented: $forget, titleVisibility: .visible) {
                Button("Forget Phones", role: .destructive) { model.action?(.forget) }
                Button("Cancel", role: .cancel) { }
            } message: { Text("Your phones will need to pair with this Mac again.") }
    }
}
