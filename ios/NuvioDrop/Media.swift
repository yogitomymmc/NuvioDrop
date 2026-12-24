import SwiftUI
import PhotosUI
import UniformTypeIdentifiers
import QuickLook

struct Media: Identifiable, Transferable {
    let url: URL
    var id: URL { url }
    static let directory = FileManager.default.temporaryDirectory.appendingPathComponent("NuvioDrop")
    let name: String
    var fileExtension: String { Self.fileExtension(of: name) }

    private static func fileExtension(of name: String) -> String {
        guard let dot = name.lastIndex(of: "."), dot > name.startIndex else { return "" }
        let ext = name[name.index(after: dot)...].lowercased()
        guard ext.utf8.count <= 32, ext.utf8.allSatisfy({
            (97...122).contains($0) || (48...57).contains($0) || $0 == 45 || $0 == 95
        }) else { return "bin" }
        return ext
    }
    var symbol: String {
        switch fileExtension {
        case "mov", "mp4", "mkv", "webm", "avi": return "film"
        case "jpg", "jpeg", "png", "heic", "gif", "webp": return "photo"
        case "wav", "flac": return "waveform"
        case "iso": return "opticaldisc"
        case "pdf": return "doc.richtext"
        case "zip", "7z", "rar", "tar", "gz", "tgz", "xip", "xz", "bz2": return "doc.zipper"
        default: return "doc"
        }
    }

    private static func stage(_ source: URL, name: String) throws -> Media {
        let ext = fileExtension(of: name)
        let info = try source.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey, .fileSizeKey])
        guard info.isRegularFile == true, info.isSymbolicLink != true,
              let size = info.fileSize, size > 0, size <= 68_719_476_736 else {
            throw CocoaError(.fileReadCorruptFile)
        }
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: true)
        let url = directory.appendingPathComponent(UUID().uuidString + (ext.isEmpty ? "" : "." + ext))
        do { try FileManager.default.copyItem(at: source, to: url) }
        catch { try? FileManager.default.removeItem(at: url); throw error }
        return Media(url: url, name: name)
    }

    static func document(_ url: URL) throws -> Media {
        let scoped = url.startAccessingSecurityScopedResource()
        defer { if scoped { url.stopAccessingSecurityScopedResource() } }
        var error: NSError?
        var staged: Result<Media, Error>?
        NSFileCoordinator(filePresenter: nil).coordinate(readingItemAt: url, options: [], error: &error) { local in
            staged = Result { try stage(local, name: url.lastPathComponent) }
        }
        if let error = error { throw error }
        guard let staged = staged else { throw CocoaError(.fileReadUnknown) }
        return try staged.get()
    }

    static func copy(_ file: ReceivedTransferredFile) throws -> Media {
        try stage(file.file, name: file.file.lastPathComponent)
    }
    static var transferRepresentation: some TransferRepresentation {
        FileRepresentation(importedContentType: .image) { try copy($0) }
        FileRepresentation(importedContentType: .movie) { try copy($0) }
    }
}

struct SelectionList: View {
    @Binding var files: [Media]
    @Environment(\.dismiss) var dismiss
    @State private var preview: URL?
    var body: some View {
        NavigationStack {
            List {
                ForEach(files) { file in
                    Button { preview = file.url } label: {
                        Label(file.name, systemImage: file.symbol).lineLimit(2)
                    }
                }.onDelete { offsets in
                    for i in offsets { try? FileManager.default.removeItem(at: files[i].url) }
                    files.remove(atOffsets: offsets)
                    if files.isEmpty { dismiss() }
                }
            }
            .quickLookPreview($preview)
            .navigationTitle("Selected files")
            .toolbar { Button("Done") { dismiss() }.buttonStyle(NuvioGlass()) }
        }
    }
}
