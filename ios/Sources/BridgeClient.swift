import Foundation

/// Owns the two WebSocket connections to the Windows server and the remote
/// display geometry. Frames are delivered raw (JPEG Data) to whoever renders.
///
/// iOS suspends the app (and silently kills the sockets) whenever the iPad
/// locks or PenBridge goes to the background — TCP never sends a close. So:
/// a frame watchdog declares the link dead after 4s of silence, and the
/// client re-dials automatically until the server is reachable again.
final class BridgeClient: NSObject, ObservableObject {
    @Published var connected = false
    @Published var connecting = false
    @Published var lastError: String?

    private(set) var remoteSize = CGSize(width: 1920, height: 1080)
    var onFrame: ((Data) -> Void)?

    private var videoTask: URLSessionWebSocketTask?
    private var inputTask: URLSessionWebSocketTask?
    private lazy var session = URLSession(configuration: .default)

    private var lastHost: String?
    private var lastFrameAt = Date.distantPast
    private var watchdog: Timer?
    private var generation = 0   // invalidates stale receive loops after a reconnect

    func connect(host: String) {
        lastHost = host
        dial()
    }

    /// Called from the UI when the app returns to the foreground.
    func reconnectIfStale() {
        guard lastHost != nil else { return }
        if !connected || Date().timeIntervalSince(lastFrameAt) > 1.5 { dial() }
    }

    private func dial() {
        guard let host = lastHost,
              let infoURL = URL(string: "http://\(host)/api/info"),
              let videoURL = URL(string: "ws://\(host)/ws/video"),
              let inputURL = URL(string: "ws://\(host)/ws/input") else {
            lastError = "Invalid address"
            return
        }
        teardown()
        connecting = true
        lastError = nil

        session.dataTask(with: infoURL) { [weak self] data, _, error in
            guard let self else { return }
            DispatchQueue.main.async {
                if let error {
                    self.connecting = false
                    self.lastError = "PC not reachable: \(error.localizedDescription)"
                    self.scheduleRedial()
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
        generation += 1
        let gen = generation
        videoTask = session.webSocketTask(with: videoURL)
        inputTask = session.webSocketTask(with: inputURL)
        videoTask?.resume()
        inputTask?.resume()
        connecting = false
        connected = true
        lastFrameAt = Date()
        receiveNextFrame(gen)
        startWatchdog()
    }

    private func receiveNextFrame(_ gen: Int) {
        videoTask?.receive { [weak self] result in
            guard let self, gen == self.generation else { return }
            switch result {
            case .success(let message):
                if case .data(let data) = message {
                    self.lastFrameAt = Date()
                    self.onFrame?(data)
                }
                self.receiveNextFrame(gen)
            case .failure:
                DispatchQueue.main.async { self.linkLost("stream dropped") }
            }
        }
    }

    private func startWatchdog() {
        watchdog?.invalidate()
        watchdog = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] _ in
            guard let self, self.connected else { return }
            if Date().timeIntervalSince(self.lastFrameAt) > 4 {
                self.linkLost("connection stalled")
            }
        }
    }

    private func linkLost(_ reason: String) {
        guard connected || connecting else { return }
        connected = false
        lastError = "\(reason) — reconnecting…"
        teardown()
        scheduleRedial()
    }

    private func scheduleRedial() {
        DispatchQueue.main.asyncAfter(deadline: .now() + 2) { [weak self] in
            guard let self, !self.connected, self.lastHost != nil else { return }
            self.dial()
        }
    }

    private func teardown() {
        generation += 1
        watchdog?.invalidate(); watchdog = nil
        videoTask?.cancel(with: .goingAway, reason: nil); videoTask = nil
        inputTask?.cancel(with: .goingAway, reason: nil); inputTask = nil
    }

    /// phase: down | move | hover | up ; x,y normalized 0..1 ; p 0..1 ; tilt degrees
    func sendPen(phase: String, x: Double, y: Double, p: Double, tx: Int, ty: Int) {
        let json = """
        {"phase":"\(phase)","x":\(x),"y":\(y),"p":\(p),"tx":\(tx),"ty":\(ty)}
        """
        inputTask?.send(.string(json)) { [weak self] error in
            if error != nil { DispatchQueue.main.async { self?.linkLost("pen channel dropped") } }
        }
    }

    private struct ScreenInfo: Decodable { let w: Int; let h: Int }
}
