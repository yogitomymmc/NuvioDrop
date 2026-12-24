import AppKit
import SwiftUI

struct AvailablePhone: Decodable, Identifiable {
    let id: String
    let name: String
}

@MainActor
final class MacSender: NSObject, ObservableObject {
    enum Page: Equatable { case files, phones, waiting }

    @Published var page: Page = .files
    @Published var selected: [URL] = []
    @Published var phones: [AvailablePhone] = []
    @Published var phoneID: String?
    @Published var status = ""
    @Published var waitingTitle = ""
    private let send: @MainActor (String, String?, [String]?) -> Bool
    private var refresh: Task<Void, Never>?
    private var prepared: [URL] = []

    init(send: @escaping @MainActor (String, String?, [String]?) -> Bool) {
        self.send = send
    }

    func chooseFiles() {
        let dialog = NSOpenPanel()
        dialog.canChooseFiles = true
        dialog.canChooseDirectories = false
        dialog.allowsMultipleSelection = true
        dialog.prompt = "Select"
        guard dialog.runModal() == .OK else { return }
        for file in dialog.urls where !selected.contains(file) && selected.count < 500 { selected.append(file) }
        status = ""
    }

    func findPhones() {
        page = .phones
        phones = []
        phoneID = nil
        status = "Waiting for a paired phone…"
        refresh?.cancel()
        refresh = Task { @MainActor [weak self] in
            while !Task.isCancelled, let self {
                if !self.send("outgoingPhones", nil, nil) {
                    self.status = "Turn NuvioDrop on in the menu bar."
                    return
                }
                do { try await Task.sleep(nanoseconds: 1_000_000_000) }
                catch { return }
            }
        }
    }

    func updatePhones(_ available: [AvailablePhone]) {
        guard page == .phones else { return }
        phones = available.sorted { $0.name < $1.name }
        if !phones.contains(where: { $0.id == phoneID }) {
            phoneID = phones.count == 1 ? phones.first?.id : nil
        }
        status = phones.isEmpty ? "Waiting for a paired phone…" : ""
    }

    func back() {
        refresh?.cancel()
        refresh = nil
        page = .files
        status = ""
    }

    func offer() {
        guard let phoneID, !selected.isEmpty else { return }
        prepared = selected
        guard send("outgoingSend", phoneID, prepared.map(\.path)) else {
            fail("Reopen NuvioDrop and try again.")
            return
        }
        refresh?.cancel()
        refresh = nil
        page = .waiting
        waitingTitle = "Preparing files…"
        status = ""
    }

    func waiting(on phone: String) {
        waitingTitle = "Waiting for approval"
        status = "Accept the transfer on \(phone)."
    }

    func finish(saved: Int, complete: Bool) {
        selected.removeAll { prepared.prefix(saved).contains($0) }
        prepared = []
        back()
        status = complete ? "Files sent: \(saved)" : "Transfer stopped. Files sent: \(saved)."
    }

    func fail(_ detail: String) {
        prepared = []
        back()
        status = detail
    }

    func cancel() {
        _ = send("outgoingCancel", nil, nil)
        back()
    }

    func resetConnection() {
        refresh?.cancel()
        refresh = nil
        if page != .files { fail("The local connection closed.") }
    }

}

@MainActor
struct MacSendView: View {
    @ObservedObject var sender: MacSender
    private let glass = Color.white.opacity(0.10)

    var body: some View {
        VStack(alignment: .leading, spacing: 6) {
            Text("Send to Phone").font(.title2.bold())
            Text("Send files to your phone").foregroundStyle(.secondary)
            Spacer()
            Group {
                switch sender.page {
                case .files: files
                case .phones: devices
                case .waiting:
                    VStack(spacing: 16) {
                        ProgressView().controlSize(.small)
                        Text(sender.waitingTitle).font(.title.bold())
                        control("Cancel", icon: "xmark.circle") { sender.cancel() }
                    }
                }
            }.frame(maxWidth: .infinity)
            Spacer()
            if !sender.status.isEmpty {
                Text(sender.status).foregroundStyle(.secondary)
                    .frame(maxWidth: .infinity, alignment: .center)
            }
        }
        .padding(30)
        .frame(minWidth: 480, minHeight: 420)
        .background(Color(nsColor: .windowBackgroundColor))
        .animation(NSWorkspace.shared.accessibilityDisplayShouldReduceMotion ? nil : .easeInOut(duration: 0.22), value: sender.page)
    }

    private var files: some View {
        VStack(spacing: 14) {
            Text(sender.selected.count == 1 ? "1 file selected" : "\(sender.selected.count) files selected")
                .font(.largeTitle.bold())
            if !sender.selected.isEmpty {
                ScrollView {
                    VStack(alignment: .leading, spacing: 10) {
                        ForEach(sender.selected, id: \.self) { file in
                            HStack {
                                Label(file.lastPathComponent, systemImage: "doc.fill").lineLimit(1)
                                Spacer()
                                Button {
                                    sender.selected.removeAll { $0 == file }
                                } label: { Image(systemName: "xmark.circle.fill") }
                                .buttonStyle(.plain)
                                .accessibilityLabel("Remove \(file.lastPathComponent)")
                            }
                        }
                    }.padding(12)
                }.frame(maxHeight: 118).background(glass, in: RoundedRectangle(cornerRadius: 16))
            }
            HStack(spacing: 10) {
                control("Select files", icon: "folder") { sender.chooseFiles() }
                control("Send to phone", icon: "paperplane.fill", primary: true) { sender.findPhones() }
                    .disabled(sender.selected.isEmpty).opacity(sender.selected.isEmpty ? 0.55 : 1)
            }
        }
    }

    private var devices: some View {
        VStack(spacing: 12) {
            Text("Choose your phone").font(.largeTitle.bold())
            Text("Open Receive files on your paired phone and select this Mac.")
                .foregroundStyle(.secondary).multilineTextAlignment(.center)
            ScrollView {
                VStack(spacing: 8) {
                    ForEach(sender.phones) { phone in
                        Button { sender.phoneID = phone.id } label: {
                            HStack {
                                Label(phone.name, systemImage: "iphone")
                                Spacer()
                                if sender.phoneID == phone.id { Image(systemName: "checkmark.circle.fill").foregroundColor(.cyan) }
                            }.padding(12).background(glass, in: RoundedRectangle(cornerRadius: 12))
                        }.buttonStyle(.plain)
                    }
                }
            }.frame(maxHeight: 120)
            HStack(spacing: 10) {
                control("Back", icon: "arrow.left") { sender.back() }
                control("Send files", icon: "paperplane.fill", primary: true) { sender.offer() }
                    .disabled(sender.phoneID == nil).opacity(sender.phoneID == nil ? 0.55 : 1)
            }
        }
    }

    @ViewBuilder private func control(_ title: String, icon: String, primary: Bool = false,
                         action: @escaping () -> Void) -> some View {
        if primary {
            Button(action: action) { Label(title, systemImage: icon) }.buttonStyle(.borderedProminent).controlSize(.large)
        } else {
            Button(action: action) { Label(title, systemImage: icon) }.buttonStyle(.bordered).controlSize(.large)
        }
    }
}
