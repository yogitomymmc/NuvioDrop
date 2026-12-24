import SwiftUI

struct Nearby: View {
    @ObservedObject var network: Discovery
    @Binding var files: [Media]
    var receiveOnly = false
    @Environment(\.dismiss) var dismiss
    @Environment(\.scenePhase) private var scenePhase
    @StateObject private var sender = Sender()
    @StateObject private var inbox = Inbox()
    @State private var selected: String?
    @State private var scan = false
    @State private var pairing: LinkRequest?
    @State private var accepted = false
    @State private var matches = false
    @State private var issue = ""
    @State private var manual = false
    @State private var backupPeer: Peer?
    @State private var transferBatch: [Media] = []

    var body: some View {
        ZStack {
            LinearGradient(colors: [Color(white: 0.14), .black], startPoint: .top, endPoint: .bottom)
                .ignoresSafeArea()
            if sender.phase == .animating || inbox.phase == .animating {
                let incoming = inbox.phase == .animating
                let began = incoming ? inbox.began : sender.began
                TimelineView(.animation) { tick in
                    OutgoingFiles(seconds: max(0, tick.date.timeIntervalSince(began)), incoming: incoming)
                }.ignoresSafeArea()
            }
            VStack(spacing: 18) {
                if inbox.phase != .ready { inboxContent }
                else {
                switch sender.phase {
                case .ready:
                    if let link = pairing {
                        Spacer()
                        Text("Compare codes").font(.title.bold())
                        Text(link.code).font(.title.monospaced().bold()).minimumScaleFactor(0.7).lineLimit(1)
                        Text("Check the code on \(link.peer.name). Confirm on both screens only if the codes match.")
                            .foregroundStyle(.secondary)
                        Button(matches ? "Waiting for PC…" : "Codes match") {
                            matches = true
                            finishPair(link)
                        }.buttonStyle(NuvioGlass(blue: true)).disabled(matches)
                        Button("Different code") { pairing = nil }.buttonStyle(NuvioGlass())
                        Spacer()
                        Color.clear.frame(height: 1).task(id: link.code) {
                            do {
                                try await link.approve()
                                try Task.checkCancellation()
                                accepted = true
                                finishPair(link)
                            } catch {
                                if !Task.isCancelled { issue = error.localizedDescription; pairing = nil }
                            }
                        }
                    } else { selection }
                case .preparing, .waiting:
                    ScrollView {
                        VStack(alignment: .leading, spacing: 14) {
                            ApproachScene().frame(maxWidth: .infinity)
                            Text(manual ? "Send over Wi-Fi" : "Hold your iPhone\nnear your PC")
                                .font(.largeTitle.bold()).padding(.top, -42).enter(0.58)
                            if !manual {
                                Text("Hold your iPhone as close as possible to your laptop or desktop case.")
                                    .foregroundStyle(.secondary).enter(0.69)
                                Text(network.bluetooth).enter(0.76)
                            }
                            if sender.phase == .preparing {
                                Text("Preparing files…").foregroundStyle(.secondary)
                            } else {
                                Text(manual ? "Approve this transfer on \(selected ?? "your PC")." : "Keep your iPhone by the Bluetooth antenna. If you used a QR code, approve on the PC.")
                                    .font(.headline).enter(0)
                            }
                        }.frame(maxWidth: .infinity, alignment: .leading)
                    }
                case .animating: Spacer()
                case .sending, .done:
                    Spacer()
                    SendingStatus(fraction: sender.fraction, complete: sender.phase == .done).enter()
                    Text("\(sender.saved) of \(transferBatch.count) saved on your PC").foregroundStyle(.secondary)
                    Spacer()
                case .failed:
                    Spacer()
                    Text("Transfer stopped").font(.title.bold())
                    Text(sender.message)
                    Text("Confirmed files: \(sender.saved). Check the PC before retrying.").foregroundStyle(.secondary)
                    if !files.isEmpty {
                        Button("Back to connection options") { sender.phase = .ready }
                            .buttonStyle(NuvioGlass())
                    }
                    Spacer()
                }
                }
                if inbox.phase != .animating {
                Button {
                    removeConfirmedFiles()
                    sender.cancel()
                    inbox.cancel()
                    network.stopAdvertising()
                    dismiss()
                } label: {
                    Text(sender.phase == .done || sender.phase == .failed ||
                         inbox.phase == .done || inbox.phase == .failed ? "Done" : "Cancel")
                        .frame(maxWidth: .infinity, minHeight: 38)
                }.buttonStyle(NuvioGlass(blue: true))
                }
            }.padding(24)
        }
        .sheet(isPresented: $scan) {
            Scan { raw in
                scan = false
                guard let peer = Peer.parse(raw), selected == nil || selected == peer.name else {
                    issue = "This code does not match the selected PC."
                    return
                }
                backupPeer = peer
                selected = peer.name
                issue = ""
            }
        }
        .onAppear { network.start(); UIApplication.shared.isIdleTimerDisabled = true }
        .onChange(of: sender.phase) { phase in
            if phase == .done || phase == .failed { removeConfirmedFiles() }
        }
        .onChange(of: scenePhase) { value in
            if value == .background { inbox.cancel() }
        }
        .onDisappear {
            removeConfirmedFiles()
            UIApplication.shared.isIdleTimerDisabled = false
            network.stopAdvertising()
            network.stop()
            sender.cancel()
            inbox.cancel()
        }
    }

    @ViewBuilder private var inboxContent: some View {
        Spacer()
        switch inbox.phase {
        case .waiting:
            Text("Waiting for files…").font(.largeTitle.bold())
            Text("Choose this phone on \(selected ?? "your computer").").foregroundStyle(.secondary)
        case .confirm:
            if let batch = inbox.offer {
                Text(batch.files.count == 1 ? "Receive 1 file?" : "Receive \(batch.files.count) files?")
                    .font(.largeTitle.bold())
                Text("From \(selected ?? "your computer")").foregroundStyle(.secondary)
                ForEach(Array(batch.files.prefix(4).enumerated()), id: \.offset) { entry in
                    Label(entry.element.name, systemImage: "doc").lineLimit(1)
                }
                Text(ByteCountFormatter.string(fromByteCount: batch.total, countStyle: .file)).foregroundStyle(.secondary)
                Button { inbox.decide(true) } label: {
                    Label("Accept", systemImage: "arrow.down.circle.fill").frame(maxWidth: .infinity, minHeight: 32)
                }.buttonStyle(NuvioGlass(blue: true))
                Button("Decline") { inbox.decide(false) }.buttonStyle(NuvioGlass())
            }
        case .receiving:
            Text("Receiving files…").font(.largeTitle.bold())
            ProgressView(value: inbox.fraction, total: 1).tint(.cyan)
            Text(inbox.fraction, format: .percent.precision(.fractionLength(0)))
                .font(.title2.monospacedDigit()).foregroundStyle(.secondary)
        case .done:
            Image(systemName: "checkmark.circle.fill").font(.largeTitle).foregroundColor(.cyan)
            Text(inbox.saved == 1 ? "Received 1 file" : "Received \(inbox.saved) files").font(.largeTitle.bold())
            Text("Saved to Files → NuvioDrop → Received").foregroundStyle(.secondary)
        case .failed:
            Text("Transfer stopped").font(.title.bold())
            Text(inbox.message).foregroundStyle(.secondary)
            if inbox.saved > 0 { Text("Files saved: \(inbox.saved)").foregroundStyle(.secondary) }
            Button("Back to connection options") { inbox.reset() }.buttonStyle(NuvioGlass())
        case .ready, .animating:
            EmptyView()
        }
        Spacer()
    }

    private func receivePeer(_ name: String) -> Peer? {
        guard let known = network.peer, known.name == name else { return nil }
        guard let endpoint = backupPeer ?? network.endpoints[name] else { return known }
        guard known.pin == endpoint.pin else { return nil }
        return Peer(name: name, url: endpoint.url, key: known.key, pin: known.pin, nearby: endpoint.nearby)
    }

    private func finishPair(_ link: LinkRequest) {
        guard accepted && matches else { return }
        do {
            try KnownPC.save(link.peer)
            network.peer = link.peer
            backupPeer = nil
            issue = ""
        } catch { issue = error.localizedDescription }
        pairing = nil
    }

    private func startTransfer(to peer: Peer, manual: Bool) {
        guard !files.isEmpty else { return }
        self.manual = manual
        transferBatch = files
        sender.send(transferBatch, to: peer, manual: manual, network: network)
    }

    private func removeConfirmedFiles() {
        let confirmed = Set(transferBatch.prefix(sender.saved).map(\.id))
        guard !confirmed.isEmpty else { return }
        for file in files where confirmed.contains(file.id) {
            try? FileManager.default.removeItem(at: file.url)
        }
        files.removeAll { confirmed.contains($0.id) }
    }

    private var selection: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                if let name = selected {
                    Text("Is this your PC?").font(.largeTitle.bold()).enter()
                    VStack(spacing: 16) {
                        Image(systemName: "desktopcomputer").font(.system(size: 48))
                        Text(name).font(.title2.bold())
                        if !receiveOnly { Text("\(files.count) selected").foregroundStyle(.secondary) }
                    }.frame(maxWidth: .infinity).padding(.vertical, 30)
                    .overlay(RoundedRectangle(cornerRadius: 30).stroke(.white.opacity(0.23), lineWidth: 2)).enter(0.1)
                    if receiveOnly {
                        if let peer = receivePeer(name) {
                            Button("Ready to receive") { inbox.start(peer) }.buttonStyle(NuvioGlass(blue: true))
                        } else if let endpoint = backupPeer ?? network.endpoints[name] {
                            Button("Pair with code") {
                                accepted = false; matches = false; issue = ""
                                pairing = LinkRequest(endpoint)
                            }.buttonStyle(NuvioGlass(blue: true))
                        } else {
                            Text("PC unavailable. Check your Wi-Fi connection.")
                        }
                    } else if backupPeer == nil, let peer = network.peer, peer.name == name {
                        let nearby = network.endpoints[name].flatMap { service in
                            service.pin == peer.pin ? service.nearby : nil
                        }
                        let supportsNearby = nearby ?? peer.supportsNearby
                        if supportsNearby {
                            Button("Send when nearby") {
                                startTransfer(to: peer, manual: false)
                            }.buttonStyle(NuvioGlass(blue: true))
                        } else {
                            wifiOnlyNotice
                        }
                        Button("Use Wi-Fi only") {
                            startTransfer(to: peer, manual: true)
                        }.buttonStyle(NuvioGlass(blue: !supportsNearby))
                    } else if let endpoint = backupPeer ?? network.endpoints[name] {
                        if endpoint.supportsNearby {
                            Text("Once paired, hold your iPhone near the PC to send without another prompt. Wi-Fi only always asks on the PC.")
                                .font(.footnote).foregroundStyle(.secondary)
                        } else {
                            wifiOnlyNotice
                        }
                        if let qr = backupPeer {
                            Button("Use Wi-Fi only") { startTransfer(to: qr, manual: true) }
                                .buttonStyle(NuvioGlass(blue: true))
                        }
                        Button("Pair with code") {
                            accepted = false; matches = false; issue = ""
                            pairing = LinkRequest(endpoint)
                        }.buttonStyle(NuvioGlass(blue:true))
                    } else {
                        Text("PC unavailable. Check your Wi-Fi connection.")
                    }
                    Button("Choose another PC") { selected = nil; backupPeer = nil; issue = "" }
                        .buttonStyle(NuvioGlass())
                } else {
                    Text("Choose your PC").font(.largeTitle.bold()).enter()
                    Text(receiveOnly ? "Open Send files on your Mac or Windows PC, then choose that computer here."
                         : "Enable receiving in the NuvioDrop menu on your Mac or Windows PC. Connect both devices to the same local network.")
                        .foregroundStyle(.secondary).enter(0.1)
                    if let problem = network.issue { Text(problem).foregroundColor(.orange) }
                    if network.computers.isEmpty && network.peer == nil {
                        HStack { ProgressView(); Text("Looking for PCs on Wi-Fi…") }
                    }
                    ForEach(Array(Set(network.computers + [network.peer?.name].compactMap { $0 })).sorted(), id: \.self) { name in
                        Button { selected = name } label: { Label(name, systemImage: "desktopcomputer") }
                            .buttonStyle(NuvioGlass()).enter(0.23)
                    }
                }
                if !issue.isEmpty { Text(issue).foregroundColor(.orange) }
                Button { scan = true } label: { Label("Use backup QR", systemImage: "qrcode.viewfinder") }
                    .buttonStyle(NuvioGlass())
            }.frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private var wifiOnlyNotice: some View {
        VStack(alignment: .leading, spacing: 8) {
            Label("Receive over Wi-Fi", systemImage: "wifi")
                .font(.subheadline.weight(.semibold))
            Text("Nearby is unavailable for this receiver. Use Wi-Fi only and approve the transfer on the computer.")
                .font(.footnote).foregroundStyle(.secondary)
            BluetoothCompatibility()
        }
    }
}

struct BluetoothCompatibility: View {
    var body: some View {
        DisclosureGroup("Bluetooth compatibility") {
            VStack(alignment: .leading, spacing: 8) {
                Text("Send when nearby requires Bluetooth Low Energy (BLE) on both devices and support in the receiver app.")
                Text("MacBook Pro (Early 2011 and Late 2011) shipped with Bluetooth 2.1 + EDR, which lacks BLE. Use Wi-Fi only to send files to these models.")
                if let specs = URL(string: "https://support.apple.com/en-gb/111341") {
                    Link("Apple technical specifications", destination: specs)
                }
            }
            .font(.footnote)
            .foregroundStyle(.secondary)
            .padding(.top, 8)
        }
        .font(.subheadline)
    }
}

private enum SceneArt {
    static func image(_ name: String, fallback: String) -> Image {
        if let source = UIImage(named: name) { return Image(uiImage: source) }
        return Image(systemName: fallback)
    }

    // Decode each tile once, without relying on clipping a transformed Canvas.
    static let tiles: [UIImage?] = {
        guard let strip = UIImage(named: "TransferIcons")?.cgImage,
              strip.width == 4 * strip.height else { return Array(repeating: nil, count: 4) }
        let edge = CGFloat(strip.height)
        return (0..<4).map { index -> UIImage? in
            let rect = CGRect(x: CGFloat(index) * edge, y: 0, width: edge, height: edge)
            guard let icon = strip.cropping(to: rect) else { return nil }
            return UIImage(cgImage: icon)
        }
    }()
}

private struct ApproachScene: View {
    @Environment(\.accessibilityReduceMotion) private var reduced
    @State private var arrived = false

    var body: some View {
        GeometryReader { area in
            let w = min(area.size.width, 360)
            ZStack(alignment: .top) {
                SceneArt.image("Laptop", fallback: "laptopcomputer").resizable().scaledToFit()
                    .frame(width: w * 0.94)
                    .offset(y: arrived || reduced ? w * 0.09 : -w * 0.56)
                    .opacity(arrived ? 1 : 0)
                    .animation(reduced ? .easeOut(duration: 0.2) :
                        .timingCurve(0.2, 0.78, 0.16, 1, duration: 1.16), value: arrived)

                // The handset is a separate transparent image. The original
                // composite contains laptop pixels around its upper corners.
                Group {
                    if let phone = UIImage(named: "Nearby") {
                        Image(uiImage: phone).resizable()
                            .scaledToFit()
                            .frame(width: w * 0.45, height: w * 0.884)
                            .offset(y: w * 0.405)
                    } else {
                        Image(systemName: "iphone").resizable().scaledToFit()
                            .frame(width: w * 0.44, height: w * 0.92)
                            .offset(y: w * 0.405)
                    }
                }
                    .offset(y: arrived || reduced ? -w * 0.05 : w * 0.76)
                    .opacity(arrived ? 1 : 0)
                    .animation(reduced ? .easeOut(duration: 0.2) :
                        .timingCurve(0.19, 0.74, 0.18, 1, duration: 1.28).delay(0.12), value: arrived)
            }
            .frame(width: area.size.width, height: area.size.height, alignment: .top)
            .clipped()
            .mask(LinearGradient(stops: [.init(color: .clear, location: 0), .init(color: .black, location: 0.08),
                                         .init(color: .black, location: 0.64),
                                         .init(color: .clear, location: 1)], startPoint: .top, endPoint: .bottom))
        }
        .aspectRatio(1, contentMode: .fit)
        .frame(maxWidth: 360)
        .accessibilityHidden(true)
        .task {
            do { try await Task.sleep(nanoseconds: 32_000_000) } catch { return }
            arrived = true
        }
    }
}

private struct Entrance: ViewModifier {
    let delay: Double
    @Environment(\.accessibilityReduceMotion) private var reduced
    @State private var shown = false
    func body(content: Content) -> some View {
        content.opacity(shown ? 1 : 0)
            .offset(y: reduced || shown ? 0 : 12)
            .animation(reduced ? .easeOut(duration: 0.16) :
                .timingCurve(0.21, 0.72, 0.23, 1, duration: 0.55).delay(delay), value: shown)
            .onAppear { shown = true }
    }
}

extension View {
    func enter(_ delay: Double = 0) -> some View {
        modifier(Entrance(delay: delay))
    }
}
struct SendingStatus: View {
    let fraction: Double
    let complete: Bool
    var body: some View {
        VStack(spacing: 18) {

            Text(complete ? "Transfer complete" : "Sending files…")
                .font(.largeTitle.bold()).multilineTextAlignment(.center)
            ProgressView(value: fraction, total: 1)
                .tint(.cyan).scaleEffect(x: 1, y: 1.6)
            Text(fraction, format: .percent.precision(.fractionLength(0)))
                .font(.title2.monospacedDigit()).foregroundStyle(.secondary)
        }.padding(30)
    }
}

struct TransferPreview: View {
    @Environment(\.dismiss) private var dismiss
    @State private var start = Date()
    @State private var finished = false
    var body: some View {
        ZStack {
            LinearGradient(colors: [Color(white: 0.13), .black], startPoint: .top, endPoint: .bottom)
                .ignoresSafeArea()
            TimelineView(.animation(minimumInterval: 1.0 / 60.0, paused: finished)) { tick in
                let t = max(0, tick.date.timeIntervalSince(start)) - 2.4
                ZStack(alignment: .top) {
                    if t < 0 {
                        ApproachScene().padding(.horizontal, 24).padding(.top, 36)
                    } else if t < 4.8 {
                        OutgoingFiles(seconds: t).ignoresSafeArea(edges: .top)
                    }
                    VStack {
                    Spacer()
                    if t >= 4.8 {
                        SendingStatus(fraction: min(1, max(0, (t - 5.1) / 5.5)), complete: t >= 10.6)
                            .enter()
                    }
                    Spacer()
                    Text("DEMO · No files are sent").font(.footnote).foregroundStyle(.secondary)
                    Button { dismiss() } label: {
                        Text(t >= 10.6 ? "Done" : "Cancel").frame(maxWidth: .infinity)
                    }.buttonStyle(NuvioGlass(blue: true))
                    }.padding(24)
                }
                .onChange(of: t >= 10.6) { done in finished = done }
            }
        }
        .onAppear { start = Date(); finished = false }
        .enter()
    }
}
private struct OutgoingFiles: View {
    let seconds: Double
    var incoming = false
    @Environment(\.accessibilityReduceMotion) private var reduced

    private func unit(_ x: Double) -> Double { min(1, max(0, x)) }
    private func smooth(_ x: Double) -> Double {
        let v = unit(x)
        return v * v * (3 - 2 * v)
    }

    private var time: Double { incoming ? 0.9 + seconds * 1.12 : 6.4 - seconds - max(0, seconds - 3.2) }

    var body: some View {
        GeometryReader { area in
            let width = min(area.size.width, area.size.height * 0.54)
            ZStack(alignment: .topLeading) {
                glow
                ForEach(0..<4, id: \.self) { i in
                    icon(i, scale: width / 390, center: area.size.width / 2)
                }
            }.frame(width: area.size.width, height: area.size.height)
        }.accessibilityHidden(true).allowsHitTesting(false)
    }

    private func icon(_ i: Int, scale: CGFloat, center: CGFloat) -> some View {
        let delay = Double([2, 0, 1, 3][i]) * 0.66
        let p = unit((time - 3.24 - delay) / 0.84)
        let q = reduced ? 1.0 : 1 - pow(1 - p, 2.5)
        let side = Double(i) - 1.5
        let length = CGFloat(12 + q * 55) * scale
        return Group {
            if let image = SceneArt.tiles[i] {
                Image(uiImage: image).renderingMode(.original).resizable()
            } else {
                RoundedRectangle(cornerRadius: length * 0.22)
                    .fill([Color.blue, .orange, .purple, .teal][i].gradient)
                    .overlay(Image(systemName: i == 2 ? "play.fill" : "photo.fill")
                        .font(.system(size: length * 0.5)).foregroundColor(.white))
            }
        }
        .frame(width: length, height: length)
        .shadow(color: .black.opacity(0.35), radius: 6, y: 3)
        .rotationEffect(.radians(side * 0.24 * (1 - q)))
        .opacity(smooth(p * 4) * (1 - smooth((time - 6.04) / 0.35)))
        .position(x: center + CGFloat(side * 82 * smooth(q)) * scale,
                  y: CGFloat(14 + q * 365) * scale)
    }

    private var glow: some View {
        Canvas { context, size in
            let width = min(size.width, size.height * 0.54)
            context.translateBy(x: (size.width - width) / 2, y: 0)
            context.scaleBy(x: width / 390, y: width / 390)
            let t = time
            let light = smooth((t - 0.85) / 1.1) * (1 - smooth((t - 5.48) / 0.7))
            var pulse = 0.0
            for index in 0..<4 {
                let delta = (t - 3.32 - Double(index) * 0.66) / 0.15
                pulse += reduced ? 0 : exp(-delta * delta)
            }
            var halo = context
            halo.opacity = light
            let top = CGPoint(x: 195, y: 0)
            for radius in [305.0, 174.0 + 46 * pulse, 84.0 + 42 * pulse] {
                let color: Color = radius > 255 ? .red.opacity(0.42) :
                    (radius > 140 ? .orange : .white)
                let fill = GraphicsContext.Shading.radialGradient(
                    Gradient(colors: [color, color.opacity(0)]), center: top,
                    startRadius: 0, endRadius: radius)
                halo.fill(Path(CGRect(x: -200, y: 0, width: 790, height: 360)), with: fill)
            }
            for side in [-1.0, 1.0] {
                let bounds = CGRect(x: 195 + side * 337 - 355, y: -465, width: 710, height: 710)
                halo.stroke(Path(ellipseIn: bounds), with: .color(.orange.opacity(0.8)), lineWidth: 1.5)
            }
            if !reduced {
                for j in 0..<38 {
                    let k = Double(j)
                    let p = (k * 0.618 + t * (0.24 + Double(j % 4) * 0.03)).truncatingRemainder(dividingBy: 1)
                    let x = 195 + sin(k * 79) * p * p * 170
                    let rect = CGRect(x: x, y: p * 296, width: 1.8, height: 2 + p * 2)
                    halo.fill(Path(ellipseIn: rect), with: .color(.yellow.opacity(sin(p * .pi) * 0.74)))
                }
            }
        }
    }
}
