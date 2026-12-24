import SwiftUI
import VisionKit
import AVFoundation

struct Scan: View {
    @Environment(\.dismiss) var dismiss
    var found: (String) -> Void
    @State private var allowed = false
    @State private var error = ""

    var body: some View {
        VStack {
            Text("Scan the QR code on your PC").font(.title2.bold())
            Text("Open the NuvioDrop menu on Windows or Mac and choose «Запасной QR-код».")
                .foregroundStyle(.secondary)
            if allowed {
                Scanner(found: found) { error = $0; allowed = false }
                    .clipShape(RoundedRectangle(cornerRadius: 24))
            } else {
                Spacer()
                Text(error)
                Spacer()
            }
            Button("Cancel") { dismiss() }.buttonStyle(NuvioGlass())
        }.padding(24).task {
            guard await AVCaptureDevice.requestAccess(for: .video),
                  DataScannerViewController.isSupported, DataScannerViewController.isAvailable else {
                error = "Allow camera access. Scanning requires an iPhone with A12 or newer."
                return
            }
            allowed = true
        }
    }
}

private struct Scanner: UIViewControllerRepresentable {
    let found: (String) -> Void
    let failure: (String) -> Void
    func makeCoordinator() -> Coordinator { Coordinator(found) }
    func makeUIViewController(context: Context) -> DataScannerViewController {
        let scanner = DataScannerViewController(recognizedDataTypes: [.barcode(symbologies: [.qr])],
            recognizesMultipleItems: false, isGuidanceEnabled: true, isHighlightingEnabled: true)
        scanner.delegate = context.coordinator
        DispatchQueue.main.async {
            do { try scanner.startScanning() } catch { failure(error.localizedDescription) }
        }
        return scanner
    }
    func updateUIViewController(_ controller: DataScannerViewController, context: Context) {}
    static func dismantleUIViewController(_ controller: DataScannerViewController, coordinator: Coordinator) {
        controller.stopScanning()
    }
    final class Coordinator: NSObject, DataScannerViewControllerDelegate {
        let found: (String) -> Void
        var finished = false
        init(_ found: @escaping (String) -> Void) { self.found = found }
        func dataScanner(_ dataScanner: DataScannerViewController, didAdd addedItems: [RecognizedItem],
                         allItems: [RecognizedItem]) {
            for item in addedItems where !finished {
                if case .barcode(let barcode) = item, let payload = barcode.payloadStringValue,
                   Peer.parse(payload) != nil {
                    finished = true
                    dataScanner.stopScanning()
                    found(payload)
                }
            }
        }
    }
}
