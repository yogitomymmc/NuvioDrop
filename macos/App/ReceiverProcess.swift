import Foundation

struct ReceiverEvent: Decodable {
    let type: String
    let id: String?
    let code: String?
    let ip: String?
    let port: Int?
    let pin: String?
    let key: String?
    let count: Int?
    let total: Int64?
    let saved: Int?
    let received: Int64?
    let speed: Double?
    let sender: String?
    let result: String?
    let message: String?
    let phones: [AvailablePhone]?
    let path: String?
}

private struct ReceiverCommand: Encodable {
    let type: String
    let id: String?
    let accept: Bool?
    let paths: [String]?
}

// Each helper has a private command pipe. Approval and cancellation are never
// exposed through the HTTPS server.
final class ReceiverProcess {
    private let process = Process()
    private let input = Pipe()
    private let output = Pipe()
    private var buffer = Data()
    private var stopping = false

    init(executable: URL, ip: String, folder: URL, state: URL,
         onEvent: @escaping (ReceiverEvent) -> Void, onExit: @escaping () -> Void) throws {
        process.executableURL = executable
        process.arguments = ["-ip", ip, "-folder", folder.path, "-state", state.path]
        process.standardInput = input
        process.standardOutput = output
        process.standardError = FileHandle.nullDevice
        process.terminationHandler = { _ in DispatchQueue.main.async(execute: onExit) }
        output.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let data = handle.availableData
            if data.isEmpty {
                handle.readabilityHandler = nil
                return
            }
            DispatchQueue.main.async {
                guard let self, !self.stopping else { return }
                self.buffer.append(data)
                while let newline = self.buffer.firstIndex(of: 10) {
                    if let event = try? JSONDecoder().decode(ReceiverEvent.self, from: self.buffer[..<newline]) {
                        onEvent(event)
                    }
                    self.buffer.removeSubrange(...newline)
                }
            }
        }
        do {
            try process.run()
        } catch {
            output.fileHandleForReading.readabilityHandler = nil
            throw error
        }
    }

    deinit { stop() }

    func send(_ type: String, id: String? = nil, accept: Bool? = nil, paths: [String]? = nil) -> Bool {
        guard !stopping, process.isRunning,
              var data = try? JSONEncoder().encode(ReceiverCommand(type: type, id: id, accept: accept, paths: paths)) else { return false }
        data.append(10)
        do {
            try input.fileHandleForWriting.write(contentsOf: data)
            return true
        } catch {
            return false
        }
    }

    func stop() {
        guard !stopping else { return }
        stopping = true
        output.fileHandleForReading.readabilityHandler = nil
        try? input.fileHandleForWriting.close()
    }
}
