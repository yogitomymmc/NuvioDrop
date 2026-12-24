import AppKit
import Combine
import Foundation
import SwiftUI
import Quartz

enum LibrarySection: String, CaseIterable, Identifiable {
    case recent, shared, send, images, downloads, settings
    var id: String { rawValue }
    var title: String {
        switch self {
        case .recent: return "Recent Files"
        case .shared: return "Shared from Phones"
        case .send: return "Send to Phone"
        case .images: return "Images"
        case .downloads: return "Downloads"
        case .settings: return "Settings"
        }
    }
    var symbol: String {
        switch self {
        case .recent: return "clock"
        case .shared: return "folder.badge.person.crop"
        case .send: return "iphone"
        case .images: return "photo.on.rectangle"
        case .downloads: return "arrow.down.circle"
        case .settings: return "gearshape"
        }
    }
}

enum LibraryAction { case receiving, folder, openFolder, qr, forget, demo, compatibility }

struct MacReceivedFile: Codable, Equatable, Identifiable, Sendable {
    let path: String
    let sender: String
    let size: Int64
    let receivedAt: Int64
    var id: String { path }
    var url: URL { URL(fileURLWithPath: path) }
    var name: String { url.lastPathComponent }
    var date: Date { Date(timeIntervalSince1970: Double(receivedAt) / 1000) }
    var isImage: Bool { ["jpg", "jpeg", "png", "heic", "heif", "gif", "webp", "tif", "tiff", "bmp", "avif"].contains(url.pathExtension.lowercased()) }
    var formattedSize: String { ByteCountFormatter.string(fromByteCount: size, countStyle: .file) }
}

@MainActor
final class MacLibraryModel: ObservableObject {
    @Published var selection: LibrarySection? = .recent
    @Published var records: [MacReceivedFile] = []
    @Published var folder = FileManager.default.homeDirectoryForCurrentUser
    @Published var status = "Starting…"
    @Published var enabled = true
    @Published var busy = false
    @Published var notice = ""
    @Published var selectedFile: String?
    var action: ((LibraryAction) -> Void)?
    private let historyURL: URL
    private var reload: Task<Void, Never>?
    private var previewWindow: NSWindow?
    var section: LibrarySection { selection ?? .recent }
    var visibleFiles: [MacReceivedFile] { section == .images ? records.filter(\.isImage) : records }

    init(state: URL) { historyURL = state.appendingPathComponent("recent.json") }

    func refresh() {
        reload?.cancel()
        let url = historyURL
        reload = Task { @MainActor [weak self] in
            do {
                try await Task.sleep(nanoseconds: 120_000_000)
                let files = try await Task.detached(priority: .utility) { try Self.readHistory(url) }.value
                try Task.checkCancellation()
                guard let self else { return }
                if self.records != files { self.records = files }
            } catch is CancellationError { }
            catch { self?.notice = "Could not read recent files. \(error.localizedDescription)" }
        }
    }

    nonisolated private static func readHistory(_ url: URL) throws -> [MacReceivedFile] {
        guard FileManager.default.fileExists(atPath: url.path) else { return [] }
        let data = try Data(contentsOf: url)
        let entries = try JSONDecoder().decode([MacReceivedFile].self, from: data)
        return Array(entries.sorted { $0.receivedAt > $1.receivedAt }.filter { entry in
            guard entry.path.hasPrefix("/") else { return false }
            var directory: ObjCBool = false
            return FileManager.default.fileExists(atPath: entry.path, isDirectory: &directory) && !directory.boolValue
        }.prefix(500))
    }

    func open(_ file: MacReceivedFile) {
        if !NSWorkspace.shared.open(file.url) { notice = "macOS could not open this file." }
    }
    func reveal(_ file: MacReceivedFile) { NSWorkspace.shared.activateFileViewerSelecting([file.url]) }
    func preview(_ file: MacReceivedFile) {
        guard let preview = QLPreviewView(frame: NSRect(x: 0, y: 0, width: 720, height: 560), style: .normal) else { return }
        preview.previewItem = file.url as NSURL
        preview.shouldCloseWithWindow = true
        previewWindow?.close()
        let window = NSWindow(contentRect: preview.bounds, styleMask: [.titled, .closable, .resizable], backing: .buffered, defer: false)
        window.title = file.name
        window.isReleasedWhenClosed = false
        window.contentView = preview
        window.center()
        previewWindow = window
        window.makeKeyAndOrderFront(nil)
    }
    func closePreview() { previewWindow?.close(); previewWindow = nil }
}

@MainActor
final class MacLibraryController: NSObject, NSWindowDelegate, NSToolbarDelegate {
    let model: MacLibraryModel
    let sender: MacSender
    private var window: NSWindow?
    private var split: NSSplitViewController?
    private var selectionWatch: AnyCancellable?

    init(sender: MacSender, state: URL, action: @escaping (LibraryAction) -> Void) {
        self.sender = sender
        model = MacLibraryModel(state: state)
        super.init()
        model.action = action
        selectionWatch = model.$selection.removeDuplicates().sink { [weak self] section in
            self?.window?.title = (section ?? .recent).title
            self?.model.refresh()
        }
    }

    func show(_ section: LibrarySection = .recent) {
        if window == nil { makeWindow() }
        model.selection = section
        model.refresh()
        NSApplication.shared.setActivationPolicy(.regular)
        NSApplication.shared.activate(ignoringOtherApps: true)
        window?.makeKeyAndOrderFront(nil)
    }

    private func makeWindow() {
        let sidebar = NSHostingController(rootView: MacLibrarySidebar(model: model))
        let detail = NSHostingController(rootView: MacLibraryContent(model: model, sender: sender))
        let split = NSSplitViewController()
        split.splitView.isVertical = true
        split.splitView.dividerStyle = .thin
        let side = NSSplitViewItem(sidebarWithViewController: sidebar)
        side.minimumThickness = 205
        side.maximumThickness = 285
        side.preferredThicknessFraction = 0.22
        side.canCollapse = true
        split.addSplitViewItem(side)
        split.addSplitViewItem(NSSplitViewItem(viewController: detail))
        self.split = split

        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 1120, height: 680),
                              styleMask: [.titled, .closable, .miniaturizable, .resizable], backing: .buffered, defer: false)
        window.contentViewController = split
        window.title = model.section.title
        window.contentMinSize = NSSize(width: 830, height: 500)
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.tabbingMode = .disallowed
        window.toolbarStyle = .unified
        window.titlebarAppearsTransparent = true
        window.titlebarSeparatorStyle = .automatic
        let toolbar = NSToolbar(identifier: "NuvioDrop.LibraryToolbar")
        toolbar.delegate = self
        toolbar.displayMode = .iconOnly
        toolbar.allowsUserCustomization = false
        window.toolbar = toolbar
        if !window.setFrameUsingName("NuvioDrop.Library") { window.center() }
        window.setFrameAutosaveName("NuvioDrop.Library")
        self.window = window
    }

    func hide() {
        model.closePreview()
        window?.orderOut(nil)
        NSApplication.shared.setActivationPolicy(.accessory)
    }
    func windowShouldClose(_ sender: NSWindow) -> Bool { hide(); return false }
    func windowDidBecomeKey(_ notification: Notification) { model.refresh() }

    func update(folder: URL, status: String, enabled: Bool, busy: Bool, notice: String?) {
        if model.folder != folder { model.folder = folder }
        if model.status != status { model.status = status }
        if model.enabled != enabled { model.enabled = enabled }
        if model.busy != busy { model.busy = busy }
        let message = notice ?? ""
        if model.notice != message { model.notice = message }
    }

    private static let sidebar = NSToolbarItem.Identifier("NuvioDrop.Sidebar")
    private static let refresh = NSToolbarItem.Identifier("NuvioDrop.Refresh")
    private static let send = NSToolbarItem.Identifier("NuvioDrop.Send")
    private static let folder = NSToolbarItem.Identifier("NuvioDrop.Folder")

    func toolbarAllowedItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        [Self.sidebar, .flexibleSpace, Self.refresh, Self.folder, Self.send]
    }
    func toolbarDefaultItemIdentifiers(_ toolbar: NSToolbar) -> [NSToolbarItem.Identifier] {
        [Self.sidebar, .flexibleSpace, Self.refresh, Self.folder, Self.send]
    }
    func toolbar(_ toolbar: NSToolbar, itemForItemIdentifier id: NSToolbarItem.Identifier,
                 willBeInsertedIntoToolbar flag: Bool) -> NSToolbarItem? {
        let item = NSToolbarItem(itemIdentifier: id)
        switch id {
        case Self.sidebar:
            item.label = "Toggle Sidebar"; item.image = NSImage(systemSymbolName: "sidebar.left", accessibilityDescription: item.label)
            item.action = #selector(toggleSidebar)
        case Self.refresh:
            item.label = "Refresh"; item.image = NSImage(systemSymbolName: "arrow.clockwise", accessibilityDescription: item.label)
            item.action = #selector(refreshHistory)
        case Self.folder:
            item.label = "Open Receive Folder"; item.image = NSImage(systemSymbolName: "folder", accessibilityDescription: item.label)
            item.action = #selector(openFolder)
        case Self.send:
            item.label = "Send Files to Phone"; item.image = NSImage(systemSymbolName: "square.and.arrow.up", accessibilityDescription: item.label)
            item.action = #selector(showSending)
        default: return nil
        }
        item.toolTip = item.label
        item.target = self
        return item
    }

    @objc func toggleSidebar() { split?.toggleSidebar(nil) }
    @objc func refreshHistory() { model.refresh() }
    @objc private func openFolder() { model.action?(.openFolder) }
    @objc private func showSending() { show(.send) }
}
