import Foundation

/// Owns the WebSocket connections, pairing token, and remote geometry.
/// Auto-reconnects: a frame watchdog declares the link dead after 4s of
/// silence (iOS kills sockets without a close when the iPad locks).
final class BridgeClient: NSObject, ObservableObject {
    @Published var connected = false
    @Published var connecting = false
    @Published var needsPin = false
    @Published var lastError: String?

    private(set) var remoteSize = CGSize(width: 1920, height: 1080)
    var onFrame: ((Data) -> Void)?            // MJPEG path
    var onH264: ((Data, Bool) -> Void)?       // (access unit, isKey)
    private(set) var useH264 = false

    private var videoTask: URLSessionWebSocketTask?
    private var inputTask: URLSessionWebSocketTask?
    private lazy var session = URLSession(configuration: .default)

    private var lastHost: String?
    private var lastFrameAt = Date.distantPast
    private var watchdog: Timer?
    private var generation = 0
    private var h264Disabled = false
    private var token: String { UserDefaults.standard.string(forKey: "pbtoken") ?? "" }

    func connect(host: String) { lastHost = host; dial() }

    func reconnectIfStale() {
        guard lastHost != nil, !needsPin else { return }
        if !connected || Date().timeIntervalSince(lastFrameAt) > 1.5 { dial() }
    }

    func pair(pin: String) {
        guard let host = lastHost, let url = URL(string: "http://\(host)/api/pair") else { return }
        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.httpBody = try? JSONSerialization.data(withJSONObject: ["pin": pin, "name": "iPad native"])
        session.dataTask(with: req) { [weak self] data, resp, _ in
            DispatchQueue.main.async {
                guard let self else { return }
                if (resp as? HTTPURLResponse)?.statusCode == 200, let data,
                   let obj = try? JSONSerialization.jsonObject(with: data) as? [String: String],
                   let tok = obj["token"] {
                    UserDefaults.standard.set(tok, forKey: "pbtoken")
                    self.needsPin = false
                    self.dial()
                } else {
                    self.lastError = "Wrong PIN"
                }
            }
        }.resume()
    }

    /// Called by the renderer when hardware decode fails — drop to MJPEG.
    func disableH264() {
        guard !h264Disabled else { return }
        h264Disabled = true
        dial()
    }

    private func dial() {
        guard let host = lastHost,
              let infoURL = URL(string: "http://\(host)/api/info?t=\(token)") else {
            lastError = "Invalid address"; return
        }
        teardown()
        connecting = true
        lastError = nil

        session.dataTask(with: infoURL) { [weak self] data, resp, error in
            guard let self else { return }
            DispatchQueue.main.async {
                if (resp as? HTTPURLResponse)?.statusCode == 401 {
                    self.connecting = false
                    self.needsPin = true
                    return
                }
                if let error {
                    self.connecting = false
                    self.lastError = "PC not reachable: \(error.localizedDescription)"
                    self.scheduleRedial()
                    return
                }
                var h264Server = false
                if let data, let info = try? JSONDecoder().decode(ScreenInfo.self, from: data) {
                    self.remoteSize = CGSize(width: info.w, height: info.h)
                    h264Server = info.h264 ?? false
                }
                self.useH264 = h264Server && !self.h264Disabled
                let path = self.useH264 ? "h264" : "video"
                guard let videoURL = URL(string: "ws://\(host)/ws/\(path)?t=\(self.token)"),
                      let inputURL = URL(string: "ws://\(host)/ws/input?t=\(self.token)") else { return }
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
                    if self.useH264 {
                        if data.count > 1 { self.onH264?(data.dropFirst(), data[data.startIndex] == 1) }
                    } else {
                        self.onFrame?(data)
                    }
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
            if Date().timeIntervalSince(self.lastFrameAt) > 4 { self.linkLost("connection stalled") }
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
            guard let self, !self.connected, !self.needsPin, self.lastHost != nil else { return }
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

    private struct ScreenInfo: Decodable { let w: Int; let h: Int; let h264: Bool? }
}
