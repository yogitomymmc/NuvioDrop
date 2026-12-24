import SwiftUI
import CryptoKit

struct IncomingBatch: Decodable, Sendable {
    struct Entry: Decodable, Sendable {
        let name: String
        let size: Int64
        let hash: String

        var valid: Bool {
            !name.isEmpty && name.utf8.count <= 1020 && size >= 0 && size <= 64 * 1024 * 1024 * 1024 &&
            hash.utf8.count == 64 && hash.allSatisfy(\.isHexDigit)
        }
    }

    let id: String
    let files: [Entry]
    var valid: Bool {
        id.utf8.count == 32 && id.allSatisfy(\.isHexDigit) &&
        (1...500).contains(files.count) && files.allSatisfy(\.valid)
    }
    var total: Int64 { files.reduce(0) { $0 + $1.size } }
    var path: String { "/pull/" + id }
}

private struct InboxError: LocalizedError {
    let errorDescription: String?
    init(_ text: String) { errorDescription = text }
}

private struct PullClient: Sendable {
    let peer: Peer

    func configuration() -> URLSessionConfiguration {
        let config = URLSessionConfiguration.ephemeral
        config.allowsCellularAccess = false
        config.timeoutIntervalForRequest = 25
        config.timeoutIntervalForResource = 6 * 60 * 60
        config.urlCache = nil
        return config
    }

    func request(_ method: String, _ path: String, body: Data? = nil) -> URLRequest {
        var request = URLRequest(url: URL(string: peer.url + path)!)
        request.httpMethod = method
        request.setValue("Bearer " + peer.key, forHTTPHeaderField: "Authorization")
        if let body {
            request.setValue("application/json", forHTTPHeaderField: "Content-Type")
            request.httpBody = body
        }
        return request
    }

    func send(_ client: URLSession, _ method: String, _ path: String, body: Data? = nil) async throws -> Data {
        let (data, reply) = try await client.data(for: request(method, path, body: body))
        try check(reply, path: path)
        return data
    }

    func check(_ reply: URLResponse, path: String) throws {
        switch (reply as? HTTPURLResponse)?.statusCode {
        case 200: return
        case 401: throw InboxError("Pair with this computer again.")
        case 404 where path == "/pull/open": throw InboxError("Update NuvioDrop on your computer to send files to this phone.")
        case 404, 409: throw InboxError("The computer stopped the transfer.")
        default: throw InboxError("The computer could not send the files.")
        }
    }

    func close(_ offerPath: String?) {
        Task.detached(priority: .utility) {
            let config = configuration()
            config.timeoutIntervalForRequest = 5
            config.timeoutIntervalForResource = 10
            let client = URLSession(configuration: config, delegate: PinnedTransport(peer) { _,_ in }, delegateQueue: nil)
            defer { client.invalidateAndCancel() }
            if let offerPath { _ = try? await send(client, "DELETE", offerPath) }
            _ = try? await send(client, "DELETE", "/pull/open")
        }
    }
}

@MainActor
final class Inbox: ObservableObject {
    enum Phase: Equatable { case ready, waiting, confirm, animating, receiving, done, failed }

    @Published private(set) var phase: Phase = .ready
    @Published private(set) var offer: IncomingBatch?
    @Published private(set) var fraction = 0.0
    @Published private(set) var saved = 0
    @Published private(set) var message = ""
    private(set) var began = Date()
    private var decision: Bool?
    private var task: Task<Void, Never>?

    func start(_ peer: Peer) {
        guard task == nil else { return }
        saved = 0
        fraction = 0
        offer = nil
        decision = nil
        phase = .waiting
        task = Task { await receive(peer) }
    }

    func decide(_ accept: Bool) { decision = accept }
    func cancel() { task?.cancel() }
    func reset() { if task == nil { phase = .ready } }

    private func receive(_ peer: Peer) async {
        let api = PullClient(peer: peer)
        let session = URLSession(configuration: api.configuration(), delegate: PinnedTransport(peer) { _,_ in },
                                 delegateQueue: nil)
        var active: IncomingBatch?
        defer { session.invalidateAndCancel(); api.close(active?.path); task = nil }
        do {
            let phone = try JSONEncoder().encode(["name": UIDevice.current.model, "platform": "ios"])
            let batch = try await waitForOffer(api, session: session, phone: phone)
            active = batch
            offer = batch
            phase = .confirm
            let expires = ProcessInfo.processInfo.systemUptime + 110
            while decision == nil {
                if ProcessInfo.processInfo.systemUptime >= expires { throw InboxError("This offer expired.") }
                try await Task.sleep(nanoseconds: 150_000_000)
            }
            guard decision == true else { phase = .ready; return }
            _ = try await api.send(session, "POST", batch.path + "/accept")
            began = Date()
            phase = .animating
            try await Task.sleep(nanoseconds: 4_800_000_000)
            phase = .receiving
            try await download(batch, via: api)
            active = nil
            fraction = 1
            phase = .done
        } catch {
            message = Task.isCancelled ? "Transfer cancelled." : error.localizedDescription
            phase = .failed
        }
    }

    private struct Announcement: Decodable { let offer: IncomingBatch? }
    private func waitForOffer(_ api: PullClient, session: URLSession, phone: Data) async throws -> IncomingBatch {
        while true {
            let data = try await api.send(session, "POST", "/pull/open", body: phone)
            guard data.count <= 1_048_576 else { throw InboxError("The file list is too large.") }
            if let batch = try JSONDecoder().decode(Announcement.self, from: data).offer {
                guard batch.valid else { throw InboxError("The computer sent an invalid file list.") }
                return batch
            }
            try await Task.sleep(nanoseconds: 1_200_000_000)
        }
    }

    private func download(_ batch: IncomingBatch, via api: PullClient) async throws {
        let sizes = batch.files.map(\.size)
        let base = sizes.reduce(into: [Int64(0)]) { $0.append($0.last! + $1) }
        let total = batch.total
        let callback: @Sendable (Int, Int64) -> Bool = { [model = self] index, bytes in
            guard sizes.indices.contains(index), bytes <= sizes[index] else { return false }
            Task { @MainActor in
                if model.phase == .receiving && model.saved == index {
                    model.fraction = min(0.999, Double(base[index] + bytes) / Double(max(1, total)))
                }
            }
            return true
        }
        let transport = PinnedTransport(api.peer, download: callback) { _,_ in }
        let session = URLSession(configuration: api.configuration(), delegate: transport, delegateQueue: nil)
        defer { session.invalidateAndCancel() }
        for (index, entry) in batch.files.enumerated() {
            try Task.checkCancellation()
            let path = batch.path + "/\(index)"
            let (temporary, reply) = try await session.download(for: api.request("GET", path))
            defer { try? FileManager.default.removeItem(at: temporary) }
            try api.check(reply, path: path)
            guard reply.expectedContentLength == entry.size else { throw InboxError("The file size changed.") }
            let check = Task.detached(priority: .userInitiated) { try InboxFile.save(temporary, entry: entry) }
            try await withTaskCancellationHandler(operation: { try await check.value }, onCancel: { check.cancel() })
            saved += 1
            do { _ = try await api.send(session, "POST", path + "/saved") }
            catch { _ = try await api.send(session, "POST", path + "/saved") }
        }
    }
}

private enum InboxFile {
    static func save(_ source: URL, entry: IncomingBatch.Entry) throws {
        let reader = try FileHandle(forReadingFrom: source)
        defer { try? reader.close() }
        var hash = SHA256()
        var count: Int64 = 0
        while let block = try autoreleasepool(invoking: { try reader.read(upToCount: 1024 * 1024) }), !block.isEmpty {
            try Task.checkCancellation()
            count += Int64(block.count)
            hash.update(data: block)
        }
        let fingerprint = hash.finalize().map { String(format: "%02X", $0) }.joined()
        guard count == entry.size, fingerprint == entry.hash.uppercased() else {
            throw InboxError("The file checksum did not match.")
        }
        try reader.close()
        try Task.checkCancellation()
        let files = FileManager.default
        let folder = try files.url(for: .documentDirectory, in: .userDomainMask, appropriateFor: nil, create: true)
            .appendingPathComponent("Received", isDirectory: true)
        try files.createDirectory(at: folder, withIntermediateDirectories: true)
        let forbidden = CharacterSet.controlCharacters.union(CharacterSet(charactersIn: "/\\:"))
        var name = entry.name.components(separatedBy: forbidden).joined(separator: "_")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        if name.isEmpty || name == "." || name == ".." || name.utf8.count > 240 {
            name = "NuvioDrop-" + UUID().uuidString
        }
        if name.hasPrefix(".") { name = "_" + name }
        var output = folder.appendingPathComponent(name, isDirectory: false)
        if files.fileExists(atPath: output.path) {
            let suffix = output.pathExtension
            let stem = String(output.deletingPathExtension().lastPathComponent.prefix(80))
            let unique = stem + "-" + UUID().uuidString
            output = folder.appendingPathComponent(suffix.isEmpty ? unique : unique + "." + suffix, isDirectory: false)
        }
        try files.moveItem(at: source, to: output)
    }
}
