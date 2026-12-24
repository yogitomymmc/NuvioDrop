import SwiftUI
import CryptoKit
import UserNotifications
import Security
import Network

struct Peer: Codable, Equatable, Sendable {
    let name: String
    let url: String
    let key: String
    let pin: String
    let nearby: Bool?
    var supportsNearby: Bool { nearby != false }

    init(name: String, url: String, key: String, pin: String, nearby: Bool? = nil) {
        self.name = name
        self.url = url
        self.key = key
        self.pin = pin
        self.nearby = nearby
    }

    static func parse(_ raw: String) -> Peer? {
        guard raw.utf8.count < 1500,
              let value = try? JSONDecoder().decode(Peer.self, from: Data(raw.utf8)),
              let parts = URLComponents(string: value.url), let host = parts.host,
              let port = parts.port, (1...65535).contains(port),
              value.url == "https://\(host):\(port)", let ip = IPv4Address(host),
              value.name.count <= 63, !value.name.isEmpty,
              [value.pin, value.key].allSatisfy({ $0.count == 64 && $0.allSatisfy(\.isHexDigit) })
        else { return nil }
        let octets = Array(ip.rawValue)
        guard octets[0] == 10 || (octets[0] == 192 && octets[1] == 168) ||
              (octets[0] == 172 && (16...31).contains(octets[1])) else { return nil }
        return value
    }
}

private struct FileInfo: Codable {
    let ext: String
    let size: Int64
    let hash: String
    let name: String?
    static func read(_ file: Media) throws -> FileInfo {
        let url = file.url
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        var digest = SHA256()
        var bytes: Int64 = 0
        while let chunk = try autoreleasepool(invoking: { try handle.read(upToCount: 1024 * 1024) }), !chunk.isEmpty {
            try Task.checkCancellation()
            digest.update(data: chunk)
            bytes += Int64(chunk.count)
        }
        let hex = digest.finalize().map { String(format: "%02X", $0) }.joined()
        return FileInfo(ext: file.fileExtension, size: bytes, hash: hex, name: file.name.utf16.count <= 255 ? file.name : nil)
    }
}
private struct Manifest: Encodable {
    let beacon: UUID
    let manual: Bool
    let files: [FileInfo]
    let platform = "ios"
}
private struct Ticket: Decodable { let token: String }
private struct Receipt: Decodable { let saved: Int }
private struct SendError: LocalizedError {
    let message: String
    init(_ text: String) { message = text }
    var errorDescription: String? { message }
}

final class PinnedTransport: NSObject, URLSessionDownloadDelegate, @unchecked Sendable {
    let peer: Peer
    let update: @Sendable (Int, Int64) -> Void
    private let download: (@Sendable (Int, Int64) -> Bool)?
    init(_ peer: Peer, download: (@Sendable (Int, Int64) -> Bool)? = nil,
         update: @escaping @Sendable (Int,Int64) -> Void) {
        self.peer = peer
        self.update = update
        self.download = download
    }

    func urlSession(_ session: URLSession, didReceive challenge: URLAuthenticationChallenge,
                    completionHandler: @escaping (URLSession.AuthChallengeDisposition, URLCredential?) -> Void) {
        let space = challenge.protectionSpace
        guard space.authenticationMethod == NSURLAuthenticationMethodServerTrust,
              space.host == URL(string: peer.url)?.host,
              let trust = space.serverTrust,
              let chain = SecTrustCopyCertificateChain(trust) as? [SecCertificate],
              let leaf = chain.first else {
            completionHandler(.cancelAuthenticationChallenge, nil); return
        }
        let pin = SHA256.hash(data: SecCertificateCopyData(leaf) as Data).map { String(format: "%02X", $0) }.joined()
        guard pin == peer.pin,
              SecTrustSetAnchorCertificates(trust, [leaf] as CFArray) == errSecSuccess,
              SecTrustSetAnchorCertificatesOnly(trust, true) == errSecSuccess,
              SecTrustEvaluateWithError(trust, nil) else {
            completionHandler(.cancelAuthenticationChallenge, nil); return
        }
        completionHandler(.useCredential, URLCredential(trust: trust))
    }

    func urlSession(_ session: URLSession, task: URLSessionTask,
                    willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest,
                    completionHandler: @escaping (URLRequest?) -> Void) { completionHandler(nil) }

    func urlSession(_ session: URLSession, task: URLSessionTask, didSendBodyData bytesSent: Int64,
                    totalBytesSent: Int64, totalBytesExpectedToSend: Int64) {
        guard let path = task.originalRequest?.url?.lastPathComponent, let index = Int(path) else { return }
        update(index, totalBytesSent)
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didWriteData bytesWritten: Int64,
                    totalBytesWritten: Int64, totalBytesExpectedToWrite: Int64) {
        guard let download, let value = downloadTask.originalRequest?.url?.lastPathComponent,
              let index = Int(value) else { return }
        if !download(index, max(totalBytesWritten, totalBytesExpectedToWrite)) { downloadTask.cancel() }
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask, didFinishDownloadingTo location: URL) {
        // The async URLSession API hands the temporary file to Inbox.
    }
}

@MainActor
final class Sender: ObservableObject {
    enum Phase: Equatable { case ready, preparing, waiting, animating, sending, done, failed }
    @Published var phase: Phase = .ready
    @Published var message = ""
    @Published var fraction = 0.0
    @Published var saved = 0
    @Published var began = Date()
    private var running: Task<Void,Never>?
    private var session: URLSession?
    private var cancelRequest: URLRequest?
    private var generation = UUID()

    func cancel() {
        generation = UUID()
        running?.cancel()
        if let request = cancelRequest, let session {
            session.dataTask(with: request).resume()
            session.finishTasksAndInvalidate()
        } else { session?.invalidateAndCancel() }
        cancelRequest = nil
        session = nil
    }

    func send(_ selection: [Media], to peer: Peer, manual: Bool, network: Discovery) {
        cancel()
        let id = generation
        fraction = 0
        saved = 0
        let introEnd = ContinuousClock().now.advanced(by: .milliseconds(1650))
        phase = .preparing
        running = Task {
            do {
                guard !selection.isEmpty && selection.count <= 500 else { throw SendError("Select 1–500 files.") }
                let reader = Task.detached(priority: .userInitiated) { try selection.map { try FileInfo.read($0) } }
                let items = try await withTaskCancellationHandler(operation: { try await reader.value }, onCancel: { reader.cancel() })
                try Task.checkCancellation()
                let total = items.reduce(Int64(0)) { $0 + $1.size }
                guard total > 0 else { throw SendError("Empty selection.") }
                let beacon = UUID()
                if !manual { try await network.advertise(beacon) }
                try Task.checkCancellation()
                try await ContinuousClock().sleep(until: introEnd)
                try Task.checkCancellation()
                phase = .waiting
                let transport = PinnedTransport(peer) { [weak self] index, bytes in
                    Task { @MainActor [weak self] in
                        guard let self, self.generation == id, self.phase == .sending, index == self.saved else { return }
                        let prior = items.prefix(index).reduce(Int64(0)) { $0 + $1.size }
                        self.fraction = min(0.99, Double(prior + bytes) / Double(total))
                    }
                }
                let config = URLSessionConfiguration.ephemeral
                config.allowsCellularAccess = false
                config.timeoutIntervalForRequest = 100
                config.timeoutIntervalForResource = 21600
                config.urlCache = nil
                let client = URLSession(configuration: config, delegate: transport, delegateQueue: nil)
                session = client
                func request(_ path: String, _ method: String, _ key: String) -> URLRequest {
                    var r = URLRequest(url: URL(string: peer.url + path)!)
                    r.httpMethod = method
                    r.setValue("Bearer " + key, forHTTPHeaderField: "Authorization")
                    return r
                }
                var offer = request("/offer", "POST", peer.key)
                offer.setValue("application/json", forHTTPHeaderField: "Content-Type")
                offer.httpBody = try JSONEncoder().encode(Manifest(beacon: beacon, manual: manual, files: items))
                let (data, response) = try await client.data(for: offer)
                try Task.checkCancellation()
                network.stopAdvertising()
                try check(response)
                let token = try JSONDecoder().decode(Ticket.self, from: data).token
                cancelRequest = request("/session", "DELETE", token)
                began = Date()
                phase = .animating
                try await Task.sleep(nanoseconds: 4_800_000_000)
                phase = .sending
                for (i, file) in selection.enumerated() {
                    try Task.checkCancellation()
                    var put = request("/files/\(i)", "PUT", token)
                    put.setValue("application/octet-stream", forHTTPHeaderField: "Content-Type")
                    put.setValue(String(items[i].size), forHTTPHeaderField: "Content-Length")
                    do {
                        let (result, reply) = try await client.upload(for: put, fromFile: file.url)
                        try Task.checkCancellation()
                        try check(reply)
                        let receipt = try JSONDecoder().decode(Receipt.self, from: result)
                        guard receipt.saved == i + 1 else { throw SendError("Missing confirmation from the PC.") }
                        saved = receipt.saved
                    } catch let lost as URLError {
                        try Task.checkCancellation()
                        // The file may have been committed before the final response was lost.
                        let status = request("/status", "GET", token)
                        guard let (body, response) = try? await client.data(for: status),
                              (response as? HTTPURLResponse)?.statusCode == 200,
                              let receipt = try? JSONDecoder().decode(Receipt.self, from: body),
                              receipt.saved == i + 1 else { throw lost }
                        try Task.checkCancellation()
                        saved = receipt.saved
                    }
                }
                fraction = 1
                phase = .done
                if UserDefaults.standard.bool(forKey: "notify") {
                    let content = UNMutableNotificationContent()
                    content.title = "NuvioDrop"
                    content.body = "Files saved on your PC: \(saved)"
                    content.sound = .default
                    let notice = UNNotificationRequest(identifier: id.uuidString, content: content, trigger: nil)
                    UNUserNotificationCenter.current().add(notice, withCompletionHandler: nil)
                }
                cancelRequest = nil
                client.finishTasksAndInvalidate()
                session = nil
            } catch {
                guard generation == id else { return }
                network.stopAdvertising()
                message = error.localizedDescription
                phase = .failed
                cancel()
            }
        }
    }

    private func check(_ response: URLResponse) throws {
        switch (response as? HTTPURLResponse)?.statusCode {
        case 200: return
        case 400: throw SendError("Check the selected files and update NuvioDrop on the computer.")
        case 401: throw SendError("Forget the paired PC in Settings and pair again.")
        case 403: throw SendError("The PC declined or could not detect proximity. You can try Wi-Fi only.")
        case 409: throw SendError("The PC is busy or the transfer was cancelled.")
        case 412: throw SendError("Pair with the computer before sending nearby.")
        case 503: throw SendError("Bluetooth scanning is unavailable on the computer. Choose Wi-Fi only.")
        case 422: throw SendError("The PC rejected the file format or checksum.")
        case 507: throw SendError("Check free space and folder permissions on the PC.")
        default: throw SendError("The PC could not accept this transfer.")
        }
    }
}

enum KnownPC {
    static var query: [String:Any] {
        [kSecClass as String: kSecClassGenericPassword,
         kSecAttrService as String: "NuvioDrop", kSecAttrAccount as String: "paired-pc"]
    }
    static func read() -> Peer? {
        var request = query
        request[kSecReturnData as String] = true
        var item: CFTypeRef?
        guard SecItemCopyMatching(request as CFDictionary, &item) == errSecSuccess,
              let data = item as? Data else { return nil }
        return try? JSONDecoder().decode(Peer.self, from: data)
    }
    static func forget() { SecItemDelete(query as CFDictionary) }
    static func save(_ peer: Peer) throws {
        let data = try JSONEncoder().encode(peer)
        var record = query
        record[kSecAttrAccessible as String] = kSecAttrAccessibleWhenUnlockedThisDeviceOnly
        record[kSecValueData as String] = data
        var result = SecItemAdd(record as CFDictionary, nil)
        if result == errSecDuplicateItem {
            result = SecItemUpdate(query as CFDictionary, [kSecValueData as String:data] as CFDictionary)
        }
        guard result == errSecSuccess else { throw SendError("Could not save this pairing.") }
    }
}

struct LinkRequest {
    let peer: Peer
    let verifier: String
    let code: String
    private static func digest(_ text: String) -> String {
        SHA256.hash(data: Data(text.utf8)).map { String(format:"%02X",$0) }.joined()
    }
    init(_ endpoint: Peer) {
        let key = SymmetricKey(size: .bits256).withUnsafeBytes { bytes in
            bytes.map { String(format:"%02X",$0) }.joined()
        }
        let proof = Self.digest(key)
        let digits = Self.digest("NuvioDrop/1|" + endpoint.pin + "|" + proof)
        peer = Peer(name: endpoint.name, url: endpoint.url, key: key, pin: endpoint.pin, nearby: endpoint.nearby)
        verifier = proof
        code = [0,4,8].map { String(digits.dropFirst($0).prefix(4)) }.joined(separator:" ")
    }
    func approve() async throws {
        let config = URLSessionConfiguration.ephemeral
        config.allowsCellularAccess = false
        config.timeoutIntervalForRequest = 70
        let client = URLSession(configuration: config, delegate: PinnedTransport(peer) { _,_ in }, delegateQueue: nil)
        defer { client.invalidateAndCancel() }
        var request = URLRequest(url: URL(string: peer.url + "/pair")!)
        request.httpMethod = "POST"
        request.setValue("application/json",forHTTPHeaderField:"Content-Type")
        request.httpBody = try JSONEncoder().encode(["verifier":verifier])
        let (_,reply) = try await client.data(for:request)
        guard (reply as? HTTPURLResponse)?.statusCode == 200 else {
            throw SendError("Pairing not confirmed. Wait a few seconds and try again.")
        }
    }
}
