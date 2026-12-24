import AppKit
import CoreImage
import Darwin
import Network
import SystemConfiguration

@main
struct NuvioDrop {
    @MainActor
    static func main() {
        signal(SIGPIPE, SIG_IGN)
        let app = NSApplication.shared
        let menu = DropMenu()
        app.setActivationPolicy(.accessory)
        app.delegate = menu
        app.run()
        withExtendedLifetime(menu) {}
    }
}

@MainActor
final class DropMenu: NSObject, NSApplicationDelegate, NetServiceDelegate, NSMenuDelegate {
    private let statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
    private let menu = NSMenu()
    private let network = NWPathMonitor()
    private let overlay = TransferOverlay()
    private lazy var sender = MacSender { [weak self] type, id, paths in
        self?.helper?.send(type, id: id, paths: paths) == true
    }
    private lazy var library = MacLibraryController(sender: sender, state: state) { [weak self] action in
        guard let self else { return }
        switch action {
        case .receiving: self.toggleReceiving()
        case .folder: self.chooseFolder()
        case .openFolder: self.openFolder()
        case .qr: self.requestQR()
        case .forget: self.forget()
        case .demo: self.demo()
        case .compatibility: self.showCompatibility()
        }
    }
    private let defaults = UserDefaults.standard
    private let state = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent("Library/Application Support/NuvioDrop", isDirectory: true)
    private var folder: URL {
        if let path = defaults.string(forKey: "receiveFolder") { return URL(fileURLWithPath: path, isDirectory: true) }
        let downloads = FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first
            ?? FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Downloads", isDirectory: true)
        return downloads.appendingPathComponent("NuvioDrop", isDirectory: true)
    }
    private var enabled: Bool { defaults.object(forKey: "receiveEnabled") as? Bool ?? true }
    private var helper: ReceiverProcess?
    private var epoch = UUID()
    private var ip: String?
    private var service: NetService?
    private var endpoint: Endpoint?
    private var active = false
    private var outboundActive = false
    private var promptID: String?
    private var prompt: NSPanel?
    private var qrWindow: NSWindow?
    private var qrTimer: Timer?
    private var listening = "Запуск…"
    private var notice: String?
    private var busy: Bool { active || outboundActive || promptID != nil || sender.page == .waiting }

    private struct Endpoint {
        let ip: String
        let port: Int
        let pin: String
    }

    private struct QRPayload: Encodable {
        let name: String
        let url: String
        let key: String
        let pin: String
        let nearby: Bool
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        if let button = statusItem.button {
            button.image = NSImage(systemSymbolName: "arrow.down.circle", accessibilityDescription: "NuvioDrop")
            if button.image == nil { button.title = "N" }
            button.toolTip = "NuvioDrop"
        }
        menu.delegate = self
        statusItem.menu = menu
        installApplicationMenu()
        network.pathUpdateHandler = { [weak self] _ in
            DispatchQueue.main.async { [weak self] in self?.refreshNetwork() }
        }
        network.start(queue: .main)
        refreshNetwork()
        overlay.prepare()
        updateLibrary()
        if CommandLine.arguments.contains("--show") { library.show() }
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        library.show()
        return true
    }

    func applicationWillTerminate(_ notification: Notification) {
        network.cancel()
        stopListening()
        overlay.close()
    }

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        menu.autoenablesItems = false
        row(listening, action: nil)
        if let notice { row(notice, action: nil) }
        menu.addItem(.separator())
        row("Открыть NuvioDrop", action: #selector(showLibrary))
        row(enabled ? "Выключить приём" : "Включить приём", action: #selector(toggleReceiving))
        if enabled && helper == nil && ip != nil { row("Перезапустить приёмник", action: #selector(restart)) }
        row("Открыть папку полученных файлов", action: #selector(openFolder))
        row("Отправить файлы на телефон…", action: #selector(showSender), enabled: endpoint != nil && !active && !outboundActive && promptID == nil)
        row("Выбрать папку сохранения…", action: #selector(chooseFolder), enabled: !busy)
        row("Запасной QR-код…", action: #selector(requestQR), enabled: endpoint != nil && !active && promptID == nil)
        row("Забыть сопряжённые телефоны", action: #selector(forget), enabled: endpoint != nil && !active && promptID == nil)
        if active || outboundActive { row("Отменить передачу", action: #selector(cancelTransfer)) }
        menu.addItem(.separator())
        row("Демо анимации", action: #selector(demo), enabled: !active && promptID == nil)
        row("Настройки…", action: #selector(showSettings))
        row("Bluetooth и совместимость…", action: #selector(showCompatibility))
        row("Закрыть NuvioDrop", action: #selector(quit), key: "q")
    }

    private func row(_ title: String, action: Selector?, enabled: Bool = true, key: String = "") {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
        item.target = self
        item.isEnabled = action != nil && enabled
        menu.addItem(item)
    }

    private func refreshNetwork() {
        defer { updateLibrary() }
        let address = localIPv4()
        if address == ip, helper != nil { return }
        ip = address
        if active {
            overlay.finish(saved: overlay.saved, result: "interrupted")
        }
        stopListening()
        guard enabled else { listening = "Приём выключен"; return }
        guard let address else {
            listening = "Подключите Mac к локальной сети"
            return
        }
        startListening(address)
    }

    private func startListening(_ address: String) {
        listening = "Запуск приёмника…"
        notice = nil
        let id = epoch
        guard let executable = Bundle.main.executableURL?.deletingLastPathComponent()
            .appendingPathComponent("nuviodrop-receiver"),
              FileManager.default.isExecutableFile(atPath: executable.path) else {
            listening = "Ошибка сборки приёмника"
            notice = "Запусти Build.command из распакованной папки."
            return
        }
        do {
            helper = try ReceiverProcess(executable: executable, ip: address, folder: folder, state: state) {
                [weak self] event in
                guard let self, self.epoch == id else { return }
                self.handle(event)
            } onExit: { [weak self] in
                guard let self, self.epoch == id else { return }
                if self.active { self.overlay.finish(saved: self.overlay.saved, result: "interrupted") }
                self.stopListening()
                self.listening = "Приёмник остановился"
                self.updateLibrary()
            }
        } catch {
            listening = "Приёмник не запустился"
            notice = error.localizedDescription
        }
    }

    private func stopListening() {
        epoch = UUID()
        service?.stop()
        service = nil
        endpoint = nil
        helper?.stop()
        helper = nil
        active = false
        if outboundActive { overlay.close() }
        outboundActive = false
        sender.resetConnection()
        closePrompt()
        closeQR()
    }

    private func handle(_ event: ReceiverEvent) {
        defer { updateLibrary() }
        switch event.type {
        case "ready":
            guard let ip = event.ip, let port = event.port, let pin = event.pin else { return }
            publish(Endpoint(ip: ip, port: port, pin: pin))
        case "pair":
            guard let id = event.id, let code = event.code else { return }
            showPrompt(id: id, title: "Сопряжение с телефоном", detail: "Подтверди, если на Android или iPhone показан тот же код.",
                       code: code, accept: "Код совпадает")
        case "offer":
            guard let id = event.id, let count = event.count, let bytes = event.total else { return }
            let size = ByteCountFormatter.string(fromByteCount: bytes, countStyle: .file)
            let sender = event.sender ?? "телефона"
            showPrompt(id: id, title: "Приём с \(sender)",
                       detail: "Файлов: \(count)  ·  \(size)\nПапка: \(folder.lastPathComponent)",
                       code: nil, accept: "Принять")
        case "promptEnded":
            if event.id == promptID { closePrompt() }
        case "started":
            guard let count = event.count, let total = event.total else { return }
            closePrompt()
            closeQR()
            active = true
            notice = nil
            library.hide()
            playTransferSound()
            overlay.start(count: count, total: total)
        case "fileSaved":
            library.model.refresh()
        case "progress":
            if active { overlay.update(saved: event.saved ?? 0, bytes: event.received ?? 0, speed: event.speed ?? 0) }
        case "finished":
            if active {
                let result = event.result ?? "failed"
                overlay.finish(saved: event.saved ?? 0, result: result)
                notice = result == "complete" ? "Сохранено файлов: \(event.saved ?? 0)" : "Передача остановлена"
            }
            active = false
        case "outgoingPhones":
            sender.updatePhones(event.phones ?? [])
        case "outgoingWaiting":
            sender.waiting(on: event.sender ?? "your phone")
        case "outgoingStarted":
            guard let count = event.count, let total = event.total else { return }
            outboundActive = true
            notice = nil
            library.hide()
            playTransferSound()
            overlay.start(count: count, total: total, outgoing: true)
        case "outgoingProgress":
            if outboundActive { overlay.update(saved: event.saved ?? 0, bytes: event.received ?? 0, speed: event.speed ?? 0) }
        case "outgoingFinished":
            let count = event.saved ?? 0
            let outcome = event.result ?? "failed"
            if outboundActive { overlay.finish(saved: count, result: outcome) }
            outboundActive = false
            sender.finish(saved: count, complete: outcome == "complete")
        case "outgoingError":
            sender.fail(event.message ?? "Could not send the files.")
        case "qr":
            if let key = event.key, let endpoint { showQR(endpoint, key: key) }
        case "notice", "error":
            notice = event.message
        default:
            break
        }
    }

    private var serviceName: String {
        let device = (SCDynamicStoreCopyComputerName(nil, nil) as String?) ?? "NuvioDrop"
        // A DNS-SD instance label can contain at most 63 UTF-8 bytes.
        var short = ""
        for character in device where short.utf8.count + String(character).utf8.count <= 55 {
            short.append(character)
        }
        return (short.isEmpty ? "NuvioDrop" : short) + " (Mac)"
    }

    private func publish(_ endpoint: Endpoint) {
        self.endpoint = endpoint
        let service = NetService(domain: "local.", type: "_nuviodrop._tcp.", name: serviceName, port: Int32(endpoint.port))
        self.service = service
        service.delegate = self
        let record = [
            "ip": endpoint.ip, "port": String(endpoint.port), "pin": endpoint.pin,
            "platform": "macos", "nearby": "0"
        ].mapValues { Data($0.utf8) }
        guard service.setTXTRecord(NetService.data(fromTXTRecord: record)) else {
            listening = "Поиск Bonjour недоступен. Используй QR-код."
            return
        }
        service.publish()
    }

    nonisolated func netServiceDidPublish(_ sender: NetService) {
        let id = ObjectIdentifier(sender)
        DispatchQueue.main.async { [weak self] in
            guard let self, let service = self.service, ObjectIdentifier(service) == id else { return }
            self.listening = "Приём включён · \(service.name)"
            self.updateLibrary()
        }
    }

    nonisolated func netService(_ sender: NetService, didNotPublish errorDict: [String: NSNumber]) {
        let id = ObjectIdentifier(sender)
        DispatchQueue.main.async { [weak self] in
            guard let self, let service = self.service, ObjectIdentifier(service) == id else { return }
            self.listening = "Поиск Bonjour недоступен. Используй QR-код."
            self.updateLibrary()
        }
    }

    @objc private func toggleReceiving() {
        guard !busy else { return }
        defer { updateLibrary() }
        let next = !enabled
        defaults.set(next, forKey: "receiveEnabled")
        if next { refreshNetwork() }
        else {
            stopListening()
            overlay.close()
            notice = nil
            listening = "Приём выключен"
        }
    }

    @objc private func restart() { refreshNetwork() }
    @objc private func requestQR() { send("qr") }
    @objc private func forget() { send("forget") }
    @objc private func cancelTransfer() { send(outboundActive ? "outgoingCancel" : "cancel") }
    @objc private func showSender() { library.show(.send); updateLibrary() }
    @objc private func showLibrary() { library.show(); updateLibrary() }
    @objc private func showSettings() { library.show(.settings); updateLibrary() }
    @objc private func quit() { NSApplication.shared.terminate(nil) }
    @objc private func demo() {
        guard !busy else { return }
        library.hide()
        overlay.start(count: 4, total: 0, demo: true)
    }
    private func playTransferSound() {
        if defaults.object(forKey: "playTransferSound") as? Bool ?? true { NSSound(named: NSSound.Name("Glass"))?.play() }
    }
    private func updateLibrary() {
        library.update(folder: folder, status: listening, enabled: enabled, busy: busy, notice: notice)
    }

    @objc private func chooseSendingFiles() { showSender(); sender.chooseFiles() }
    @objc private func toggleLibrarySidebar() { library.toggleSidebar() }
    @objc private func refreshLibrary() { library.model.refresh() }

    private func installApplicationMenu() {
        let bar = NSMenu()
        func top(_ title: String) -> NSMenu {
            let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
            let submenu = NSMenu(title: title)
            item.submenu = submenu
            bar.addItem(item)
            return submenu
        }
        @discardableResult
        func add(_ menu: NSMenu, _ title: String, _ action: Selector, _ key: String = "", target: AnyObject? = nil) -> NSMenuItem {
            let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
            item.target = target
            menu.addItem(item)
            return item
        }
        let app = top("NuvioDrop")
        add(app, "About NuvioDrop", #selector(NSApplication.orderFrontStandardAboutPanel(_:)), target: NSApplication.shared)
        app.addItem(.separator())
        add(app, "Settings…", #selector(showSettings), ",", target: self)
        app.addItem(.separator())
        add(app, "Hide NuvioDrop", #selector(NSApplication.hide(_:)), "h", target: NSApplication.shared)
        let hideOthers = add(app, "Hide Others", #selector(NSApplication.hideOtherApplications(_:)), "h", target: NSApplication.shared)
        hideOthers.keyEquivalentModifierMask = [.command, .option]
        add(app, "Show All", #selector(NSApplication.unhideAllApplications(_:)), target: NSApplication.shared)
        app.addItem(.separator())
        add(app, "Quit NuvioDrop", #selector(quit), "q", target: self)

        let file = top("File")
        add(file, "Open NuvioDrop", #selector(showLibrary), "0", target: self)
        add(file, "Send Files…", #selector(chooseSendingFiles), "o", target: self)
        let folderItem = add(file, "Open Receive Folder", #selector(openFolder), "o", target: self)
        folderItem.keyEquivalentModifierMask = [.command, .shift]
        file.addItem(.separator())
        add(file, "Close Window", #selector(NSWindow.performClose(_:)), "w")

        let view = top("View")
        let sidebar = add(view, "Toggle Sidebar", #selector(toggleLibrarySidebar), "s", target: self)
        sidebar.keyEquivalentModifierMask = [.command, .control]
        add(view, "Refresh", #selector(refreshLibrary), "r", target: self)

        let windows = top("Window")
        add(windows, "Minimize", #selector(NSWindow.performMiniaturize(_:)), "m")
        add(windows, "Zoom", #selector(NSWindow.performZoom(_:)))
        windows.addItem(.separator())
        add(windows, "Bring All to Front", #selector(NSApplication.arrangeInFront(_:)), target: NSApplication.shared)
        NSApplication.shared.windowsMenu = windows
        let help = top("Help")
        add(help, "Bluetooth Compatibility…", #selector(showCompatibility), target: self)
        NSApplication.shared.helpMenu = help
        NSApplication.shared.mainMenu = bar
    }

    @objc private func showCompatibility() {
        let alert = NSAlert()
        alert.messageText = "Bluetooth и совместимость"
        alert.informativeText = """
        MacBook Pro начала и конца 2011 года выпускались со штатным Bluetooth 2.1 + EDR без Bluetooth Low Energy (BLE).

        Этот выпуск NuvioDrop для Mac принимает по локальной сети. На iPhone выбери Use Wi-Fi only, затем нажми «Принять» на Mac.
        """
        alert.addButton(withTitle: "Готово")
        NSApplication.shared.activate(ignoringOtherApps: true)
        alert.runModal()
    }

    private func send(_ type: String, id: String? = nil, accept: Bool? = nil) {
        if helper?.send(type, id: id, accept: accept) != true {
            notice = "Приёмник недоступен. Перезапусти его из меню."
        }
    }

    @objc private func openFolder() {
        do {
            try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
            NSWorkspace.shared.open(folder)
        } catch {
            notice = "Папка недоступна. Выбери другую папку сохранения."
        }
    }

    @objc private func chooseFolder() {
        guard !busy else { return }
        let picker = NSOpenPanel()
        picker.title = "Куда сохранять файлы NuvioDrop"
        picker.canChooseFiles = false
        picker.canChooseDirectories = true
        picker.canCreateDirectories = true
        picker.directoryURL = folder
        NSApplication.shared.activate(ignoringOtherApps: true)
        picker.begin { [weak self] result in
            guard let self, result == .OK, let url = picker.url, !self.busy else { return }
            self.defaults.set(url.path, forKey: "receiveFolder")
            self.stopListening()
            self.refreshNetwork()
        }
    }

    private func showPrompt(id: String, title: String, detail: String, code: String?, accept: String) {
        closePrompt()
        promptID = id
        let panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 372, height: 190),
                            styleMask: [.titled, .nonactivatingPanel], backing: .buffered, defer: false)
        panel.title = "NuvioDrop"
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        panel.level = .floating
        panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]
        let heading = NSTextField(labelWithString: title)
        heading.font = .systemFont(ofSize: 20, weight: .semibold)
        let explanation = NSTextField(wrappingLabelWithString: detail)
        explanation.textColor = .secondaryLabelColor

        let decline = NSButton(title: "Отклонить", target: self, action: #selector(declinePending))
        let confirm = NSButton(title: accept, target: self, action: #selector(approvePending))
        confirm.bezelColor = .controlAccentColor
        let buttons = NSStackView(views: [decline, confirm])
        buttons.spacing = 10
        var elements: [NSView] = [heading, explanation]
        if let code {
            let label = NSTextField(labelWithString: code)
            label.font = .monospacedSystemFont(ofSize: 23, weight: .semibold)
            elements.append(label)
        }
        elements.append(buttons)
        let stack = NSStackView(views: elements)
        stack.orientation = .vertical
        stack.alignment = .leading
        stack.spacing = 12
        install(stack, in: panel)
        prompt = panel
        panel.center()
        panel.orderFrontRegardless()
    }

    @objc private func approvePending() { decide(true) }
    @objc private func declinePending() { decide(false) }

    private func decide(_ accept: Bool) {
        if let id = promptID { send("decision", id: id, accept: accept) }
        prompt?.orderOut(nil)
        prompt = nil
    }

    private func closePrompt() {
        prompt?.orderOut(nil)
        prompt = nil
        promptID = nil
    }

    private func showQR(_ endpoint: Endpoint, key: String) {
        closeQR()
        let payload = QRPayload(name: service?.name ?? serviceName,
                                url: "https://\(endpoint.ip):\(endpoint.port)", key: key, pin: endpoint.pin, nearby: false)
        guard let data = try? JSONEncoder().encode(payload),
              let filter = CIFilter(name: "CIQRCodeGenerator") else { return }
        filter.setValue(data, forKey: "inputMessage")
        filter.setValue("M", forKey: "inputCorrectionLevel")
        guard let raw = filter.outputImage else { return }
        let scale = max(1, floor(242 / raw.extent.width))
        let code = raw.transformed(by: CGAffineTransform(scaleX: scale, y: scale))
        guard
              let cg = CIContext(options: [.useSoftwareRenderer: true]).createCGImage(code, from: code.extent) else { return }
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: 330, height: 350),
                              styleMask: [.titled, .closable], backing: .buffered, defer: false)
        window.title = "Запасной QR-код NuvioDrop"
        window.isReleasedWhenClosed = false
        let image = NSImageView(image: NSImage(cgImage: cg, size: NSSize(width: CGFloat(cg.width), height: CGFloat(cg.height))))
        image.imageScaling = .scaleNone
        image.wantsLayer = true
        image.layer?.backgroundColor = NSColor.white.cgColor
        let text = NSTextField(wrappingLabelWithString: "На Android или iPhone выбери Use backup QR, затем Use Wi-Fi only. Код действует до двух минут.")
        let stack = NSStackView(views: [image, text])
        stack.orientation = .vertical
        stack.alignment = .centerX
        stack.spacing = 14
        image.widthAnchor.constraint(equalToConstant: CGFloat(cg.width) + 36).isActive = true
        image.heightAnchor.constraint(equalToConstant: CGFloat(cg.height) + 36).isActive = true
        install(stack, in: window)
        qrWindow = window
        window.center()
        NSApplication.shared.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
        qrTimer = Timer.scheduledTimer(withTimeInterval: 120, repeats: false) { [weak self] _ in
            DispatchQueue.main.async { [weak self] in self?.closeQR() }
        }
    }

    private func closeQR() {
        qrTimer?.invalidate()
        qrTimer = nil
        qrWindow?.orderOut(nil)
        qrWindow = nil
    }

    private func install(_ stack: NSStackView, in window: NSWindow) {
        let container = NSView()
        window.contentView = container
        container.addSubview(stack)
        stack.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            stack.topAnchor.constraint(equalTo: container.topAnchor, constant: 20),
            stack.bottomAnchor.constraint(lessThanOrEqualTo: container.bottomAnchor, constant: -20),
            stack.leadingAnchor.constraint(equalTo: container.leadingAnchor, constant: 20),
            stack.trailingAnchor.constraint(equalTo: container.trailingAnchor, constant: -20)
        ])
    }
}

private func localIPv4() -> String? {
    var interfaces: UnsafeMutablePointer<ifaddrs>?
    guard getifaddrs(&interfaces) == 0, let interfaces else { return nil }
    defer { freeifaddrs(interfaces) }
    let global = SCDynamicStoreCopyValue(nil, "State:/Network/Global/IPv4" as CFString) as? [String: Any]
    let primary = global?["PrimaryInterface"] as? String
    var candidates: [(name: String, ip: String)] = []
    var current: UnsafeMutablePointer<ifaddrs>? = interfaces
    while let pointer = current {
        let entry = pointer.pointee
        current = entry.ifa_next
        guard let address = entry.ifa_addr, address.pointee.sa_family == sa_family_t(AF_INET),
              entry.ifa_flags & UInt32(IFF_UP | IFF_RUNNING) == UInt32(IFF_UP | IFF_RUNNING) else { continue }
        let name = String(cString: entry.ifa_name)
        guard name.hasPrefix("en") || name == primary else { continue }
        var ipv4 = address.withMemoryRebound(to: sockaddr_in.self, capacity: 1) { $0.pointee.sin_addr }
        var text = [CChar](repeating: 0, count: Int(INET_ADDRSTRLEN))
        guard inet_ntop(AF_INET, &ipv4, &text, socklen_t(text.count)) != nil else { continue }
        let ip = String(cString: text)
        let parts = ip.split(separator: ".").compactMap { Int($0) }
        guard parts.count == 4, parts[0] == 10 || (parts[0] == 192 && parts[1] == 168)
                || (parts[0] == 172 && (16...31).contains(parts[1])) else { continue }
        // Do not publish a tunnel or a virtual peer as the home network.
        if name.hasPrefix("en") { candidates.append((name, ip)) }
    }
    return candidates.first(where: { $0.name == primary })?.ip ?? candidates.sorted(by: { $0.name < $1.name }).first?.ip
}
