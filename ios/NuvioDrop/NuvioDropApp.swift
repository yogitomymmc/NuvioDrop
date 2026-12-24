import SwiftUI
import PhotosUI
import UniformTypeIdentifiers
import UserNotifications

final class NoticeDelegate: NSObject, UNUserNotificationCenterDelegate {
    func userNotificationCenter(_ center: UNUserNotificationCenter, willPresent notification: UNNotification,
                                withCompletionHandler completionHandler: @escaping (UNNotificationPresentationOptions) -> Void) {
        completionHandler([.banner, .sound])
    }
}

@main
struct NuvioDropApp: App {
    private let notices = NoticeDelegate()
    init() {
        UNUserNotificationCenter.current().delegate = notices
        try? FileManager.default.removeItem(at: Media.directory)
    }
    var body: some Scene {
        WindowGroup { Home().preferredColorScheme(.dark) }
    }
}

struct Home: View {
    @StateObject private var network = Discovery()
    @State private var settings = false
    @State private var items: [PhotosPickerItem] = []
    @State private var files: [Media] = []
    @State private var browse = false
    @State private var importing = false
    @State private var review = false
    @State private var demo = false
    @State private var search = false
    @State private var receive = false
    @State private var failed = false
    @Environment(\.openURL) private var openURL
    @AppStorage("checkBluetooth") private var autoCheck = true
    @AppStorage("automaticSearch") private var automaticSearch = true
    @AppStorage("notify") private var notify = false
    let cyan = Color(red: 0.1, green: 0.71, blue: 1)

    var body: some View {
        ZStack {
            Color(white: 0.13).ignoresSafeArea()
            VStack(alignment: .leading, spacing: 4) {
                Text(settings ? "Settings" : "Welcome to NuvioDrop!")
                    .font(.title2.bold()).enter().id(settings)
                Text(settings ? "NuvioDrop for iOS" : "Send files to your Mac or Windows PC.")
                    .foregroundStyle(.secondary).font(.subheadline).enter(0.09).id(settings)
                GeometryReader { area in
                ScrollView {
                    if settings {
                        VStack(spacing: 24) {
                            Toggle("Search for PCs automatically", isOn: $automaticSearch)
                                .onChange(of: automaticSearch) { enabled in
                                    if enabled && !files.isEmpty { network.start() } else { network.stop() }
                                }
                            Toggle("Notify when complete", isOn: $notify)
                                .onChange(of: notify) { enabled in
                                    guard enabled else { return }
                                    Task { @MainActor in
                                        notify = (try? await UNUserNotificationCenter.current().requestAuthorization(options: [.alert, .sound])) ?? false
                                    }
                                }
                            Toggle("Check Bluetooth after selection", isOn: $autoCheck)
                            BluetoothCompatibility()
                            Button("Open iOS Settings") {
                                if let url = URL(string: UIApplication.openSettingsURLString) { openURL(url) }
                            }
                            .buttonStyle(NuvioGlass())
                            Button("Forget paired PC") { KnownPC.forget(); network.peer = nil }
                            Button("Preview transfer animation") { demo = true }.buttonStyle(NuvioGlass(blue: true))
                            Text("Local network access is needed to find a PC. Compare codes once to remember your PC. QR is optional.")
                                .foregroundStyle(.secondary).font(.footnote)
                        }.padding(.top, 44).enter(0.12)
                    } else { selection.frame(minHeight: area.size.height) }
                } }
                HStack(spacing: 2) {
                    tab(false, "Send files", "photo.on.rectangle")
                    tab(true, "Settings", "gearshape.fill")
                }
                .padding(4).background(GlassSurface())

                .frame(maxWidth: .infinity).padding(.bottom, 8).enter(0.24)
            }.padding(.horizontal, 24).padding(.top, 18)
        }
        .fullScreenCover(isPresented: $demo) { TransferPreview() }
        .onChange(of: files.isEmpty) { empty in if empty { network.stop() } }
        .sheet(isPresented: $review) { SelectionList(files: $files) }
        .fullScreenCover(isPresented: $search) { Nearby(network: network, files: $files) }
        .fullScreenCover(isPresented: $receive) { Nearby(network: network, files: $files, receiveOnly: true) }
        .fileImporter(isPresented: $browse, allowedContentTypes: [.data], allowsMultipleSelection: true) { result in
            guard case .success(let urls) = result else { failed = true; return }
            importing = true
            Task { @MainActor in
                var errors = false
                for url in urls {
                    if files.count >= 500 { errors = true; break }
                    do {
                        let file = try await Task.detached(priority: .userInitiated) {
                            try Media.document(url)
                        }.value
                        files.append(file)
                    } catch { errors = true }
                }
                finishImport(errors)
            }
        }
        .alert("Some items could not be imported", isPresented: $failed) {
            Button("OK") {}
        } message: { Text("Select up to 500 non-empty files, 64 GiB each. Check available storage and access.") }
        .onChange(of: items) { batch in
            guard !batch.isEmpty else { return }
            importing = true
            Task { @MainActor in
                var errors = false
                for item in batch {
                    if files.count >= 500 { errors = true; break }
                    do {
                        if let file = try await item.loadTransferable(type: Media.self) { files.append(file) }
                        else { errors = true }
                    } catch { errors = true }
                }
                items = []
                finishImport(errors)
            }
        }
    }

    private func finishImport(_ errors: Bool) {
        importing = false
        failed = errors
        if automaticSearch && !files.isEmpty { network.start() }
        if autoCheck && !files.isEmpty { network.checkRadio() }
    }

    private var selection: some View {
        VStack(spacing: 12) {
            if importing { ProgressView("Preparing selection…") }
            else {
                Text(files.count == 1 ? "1 file selected" : "\(files.count) files selected")
                    .font(.largeTitle.bold()).minimumScaleFactor(0.75).enter(0.12).id(files.count)
                Text(files.isEmpty ? "Choose photos, videos or files for your Windows PC." : "Review your selection before choosing a PC.")
                    .foregroundStyle(.secondary).font(.subheadline).multilineTextAlignment(.center)
                    .frame(maxWidth: 280).enter(0.19)
                if !files.isEmpty {
                    Button("Preview selection") { review = true }.buttonStyle(NuvioGlass()).enter(0.2)
                    VStack(alignment: .leading, spacing: 16) {
                        Label(network.wifi, systemImage: "wifi")
                        Button { network.checkRadio() } label: {
                            Label(network.bluetooth, systemImage: "antenna.radiowaves.left.and.right")
                        }.buttonStyle(NuvioGlass())
                    }.padding(.vertical, 16).enter(0.22)
                }
                HStack(spacing: 12) {
                    PhotosPicker(selection: $items, matching: .any(of: [.images, .videos]), preferredItemEncoding: .current) {
                        Label("Photos", systemImage: "photo").frame(minHeight: 30)
                    }.buttonStyle(NuvioGlass())
                    Button { browse = true } label: {
                        Label("Files", systemImage: "folder").frame(minHeight: 30)
                    }.buttonStyle(NuvioGlass())
                }.enter(0.28)
                if !files.isEmpty {
                    Button { search = true } label: {
                        Label("Send to PC", systemImage: "arrow.up.circle.fill").frame(minHeight: 30)
                    }.buttonStyle(NuvioGlass(blue: true))
                }
                Button { receive = true } label: {
                    Label("Receive files", systemImage: "arrow.down.circle.fill").frame(minHeight: 30)
                }.buttonStyle(NuvioGlass(blue: files.isEmpty))
            }
        }.frame(maxWidth: .infinity).padding(.vertical, 20)
    }

    private func tab(_ value: Bool, _ title: String, _ symbol: String) -> some View {
        Button { settings = value } label: {
            VStack(spacing: 3) {
                Image(systemName: symbol).font(.title3.weight(.semibold))
                Text(title).font(.caption2.weight(.medium))
            }.frame(width: 92, height: 54)
            .foregroundColor(settings == value ? cyan : .white)
            .background { if settings == value { GlassSurface() } }
        }.buttonStyle(NuvioGlass(tab: true)).accessibilityAddTraits(settings == value ? .isSelected : [])
    }
}

struct GlassSurface: View {
    var blue = false
    var pressed = false
    @Environment(\.accessibilityReduceTransparency) private var opaque

    var body: some View {
        Capsule()
            .fill(.ultraThinMaterial)
            .overlay {
                Capsule().fill(blue
                    ? Color(red: 0.01, green: 0.41, blue: 0.85).opacity(opaque ? 1 : 0.82)
                    : Color(white: 0.23).opacity(opaque ? 1 : 0.36))
            }
            .overlay {
                Capsule().fill(LinearGradient(
                    colors: [.white.opacity(pressed ? 0.34 : 0.16), .clear, .white.opacity(0.05)],
                    startPoint: .top, endPoint: .bottom))
            }
            .overlay {
                Capsule().strokeBorder(LinearGradient(
                    colors: [.white.opacity(0.72), .white.opacity(0.12), .white.opacity(0.38)],
                    startPoint: .topLeading, endPoint: .bottomTrailing), lineWidth: 1)
            }
            .shadow(color: .black.opacity(0.22), radius: pressed ? 2 : 6, y: 3)
            .allowsHitTesting(false)
    }
}

struct NuvioGlass: ButtonStyle {
    var blue = false
    var tab = false
    @Environment(\.isEnabled) private var enabled
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .foregroundColor(.white)
            .padding(.horizontal, tab ? 0 : 14)
            .frame(minHeight: 44)
            .background {
                if !tab { GlassSurface(blue: blue, pressed: configuration.isPressed) }
            }
            .contentShape(Capsule())
            .opacity(enabled ? 1 : 0.45)
            .brightness(configuration.isPressed ? 0.08 : 0)
            .scaleEffect(configuration.isPressed && !reduceMotion ? 0.96 : 1)
            .animation(reduceMotion ? nil : .spring(response: 0.24, dampingFraction: 0.75),
                       value: configuration.isPressed)
    }
}
