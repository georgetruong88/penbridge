import Foundation

/// Owns the two WebSocket connections to the Windows server and the remote
/// display geometry. Frames are delivered raw (JPEG Data) to whoever renders.
final class BridgeClient: NSObject, ObservableObject {
    @Published var connected = false
    @Published var connecting = false
    @Published var lastError: String?

    private(set) var remoteSize = CGSize(width: 1920, height: 1080)
    var onFrame: ((Data) -> Void)?

    private var videoTask: URLSessionWebSocketTask?
    private var inputTask: URLSessionWebSocketTask?
    private lazy var session = URLSession(configuration: .default)

    func connect(host: String) {
        guard let infoURL = URL(string: "http://\(host)/api/info"),
              let videoURL = URL(string: "ws://\(host)/ws/video"),
              let inputURL = URL(string: "ws://\(host)/ws/input") else {
            lastError = "Invalid address"
            return
        }
        connecting = true
        lastError = nil

        session.dataTask(with: infoURL) { [weak self] data, _, error in
            guard let self else { return }
            DispatchQueue.main.async {
                if let error {
                    self.connecting = false
                    self.lastError = "PC not reachable: \(error.localizedDescription)"
                    return
                }
                if let data,
                   let info = try? JSONDecoder().decode(ScreenInfo.self, from: data) {
                    self.remoteSize = CGSize(width: info.w, height: info.h)
                }
                self.openSockets(videoURL: videoURL, inputURL: inputURL)
            }
        }.resume()
    }

    private func openSockets(videoURL: URL, inputURL: URL) {
        videoTask = session.webSocketTask(with: videoURL)
        inputTask = session.webSocketTask(with: inputURL)
        videoTask?.resume()
        inputTask?.resume()
        connecting = false
        connected = true
        receiveNextFrame()
    }

    private func receiveNextFrame() {
        videoTask?.receive { [weak self] result in
            guard let self else { return }
            switch result {
            case .success(let message):
                if case .data(let data) = message { self.onFrame?(data) }
                self.receiveNextFrame()
            case .failure(let error):
                DispatchQueue.main.async {
                    self.connected = false
                    self.lastError = "Disconnected: \(error.localizedDescription)"
                }
            }
        }
    }

    /// phase: down | move | hover | up ; x,y normalized 0..1 ; p 0..1 ; tilt degrees
    func sendPen(phase: String, x: Double, y: Double, p: Double, tx: Int, ty: Int) {
        let json = """
        {"phase":"\(phase)","x":\(x),"y":\(y),"p":\(p),"tx":\(tx),"ty":\(ty)}
        """
        inputTask?.send(.string(json)) { _ in }
    }

    private struct ScreenInfo: Decodable { let w: Int; let h: Int }
}
