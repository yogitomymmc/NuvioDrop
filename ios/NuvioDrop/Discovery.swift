import SwiftUI
import CoreBluetooth
import Network

final class Discovery: NSObject, ObservableObject, CBPeripheralManagerDelegate {
    @Published var wifi = "Checking Wi-Fi…"
    @Published var bluetooth = "Check Bluetooth"
    @Published var computers: [String] = []
    @Published var issue: String?
    private let monitor = NWPathMonitor(requiredInterfaceType: .wifi)
    private var radio: CBPeripheralManager?
    private var browser: NWBrowser?

    @Published var peer: Peer?
    @Published var endpoints: [String:Peer] = [:]
    private var radioError: Error?

    func peripheralManagerDidStartAdvertising(_ peripheral: CBPeripheralManager, error: Error?) {
        radioError = error
    }
    @MainActor func advertise(_ id: UUID) async throws {
        checkRadio()
        for _ in 0..<50 {
            if radio?.state == .poweredOn { break }
            try await Task.sleep(nanoseconds: 100_000_000)
        }
        guard let radio, radio.state == .poweredOn else {
            throw NSError(domain: "NuvioDrop", code: 10, userInfo: [NSLocalizedDescriptionKey:"Bluetooth is unavailable. Try Wi-Fi only."])
        }
        radioError = nil
        radio.startAdvertising([CBAdvertisementDataServiceUUIDsKey: [CBUUID(nsuuid: id)]])
        for _ in 0..<30 {
            if let error = radioError { throw error }
            if radio.isAdvertising { return }
            try await Task.sleep(nanoseconds: 100_000_000)
        }
        throw NSError(domain: "NuvioDrop", code: 11, userInfo: [NSLocalizedDescriptionKey:"Bluetooth discovery failed. Try Wi-Fi only."])
    }
    func stopAdvertising() { if radio?.isAdvertising == true { radio?.stopAdvertising() } }
    override init() {
        super.init()
        monitor.pathUpdateHandler = { [weak self] path in
            DispatchQueue.main.async {
                self?.wifi = path.status == .satisfied ? "Wi-Fi connected" : "Wi-Fi unavailable"
            }
        }
        monitor.start(queue: DispatchQueue(label: "NuvioDrop.WiFi"))
    }
    func checkRadio() {
        if radio == nil { radio = CBPeripheralManager(delegate: self, queue: .main) }
    }
    func peripheralManagerDidUpdateState(_ peripheral: CBPeripheralManager) {
        switch peripheral.state {
        case .poweredOn: bluetooth = "Bluetooth is on"
        case .poweredOff: bluetooth = "Bluetooth is off"
        case .unauthorized: bluetooth = "Bluetooth access denied"
        case .unsupported: bluetooth = "Bluetooth unavailable"
        default: bluetooth = "Checking Bluetooth…"
        }
    }
    func start() {
        if browser != nil && issue == nil { return }
        stop()
        let parameters = NWParameters.tcp
        parameters.requiredInterfaceType = .wifi
        let search = NWBrowser(for: .bonjourWithTXTRecord(type: "_nuviodrop._tcp", domain: "local."), using: parameters)
        browser = search
        search.browseResultsChangedHandler = { [weak self, weak search] results, _ in
            guard let self, let search, self.browser === search else { return }
            var endpoints: [String:Peer] = [:]
            for result in results {
                guard case let .service(name,_,_,_) = result.endpoint,
                      case let .bonjour(record) = result.metadata else { continue }
                let fields = record.dictionary
                guard let ip = fields["ip"], let port = fields["port"], let pin = fields["pin"] else { continue }
                let nearby: Bool?
                switch fields["nearby"] {
                case "0": nearby = false
                case "1": nearby = true
                default: nearby = nil
                }
                let candidate = Peer(name:name, url:"https://\(ip):\(port)", key:String(repeating:"0",count:64), pin:pin,
                                     nearby: nearby)
                guard let json = try? JSONEncoder().encode(candidate),
                      Peer.parse(String(decoding:json,as:UTF8.self)) != nil else { continue }
                endpoints[name] = candidate
            }
            self.endpoints = endpoints
            self.computers = endpoints.keys.sorted()
            if let stored = KnownPC.read(), let service = endpoints[stored.name], stored.pin == service.pin {
                self.peer = Peer(name:stored.name,url:service.url,key:stored.key,pin:stored.pin,
                                 nearby: service.nearby ?? stored.nearby)
            } else if let current = self.peer, let service = endpoints[current.name], current.pin != service.pin {
                self.peer = nil
            }
        }
        search.stateUpdateHandler = { [weak self, weak search] state in
            guard let self, let search, self.browser === search else { return }
            switch state {
            case .failed(_), .waiting(_): self.issue = "Check Wi-Fi and Local Network access in Settings."
            case .ready: self.issue = nil
            default: break
            }
        }
        search.start(queue: .main)
    }
    func stop() {
        browser?.cancel()
        browser = nil
        endpoints = [:]
        computers = []
        issue = nil
    }
    deinit { monitor.cancel(); browser?.cancel() }
}
