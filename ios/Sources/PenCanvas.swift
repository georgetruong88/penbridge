import SwiftUI
import UIKit

/// Full-screen canvas: renders incoming JPEG frames and forwards Apple Pencil
/// input. Fingers are ignored for drawing (palm rejection), same as the PWA.
struct CanvasScreen: UIViewRepresentable {
    let client: BridgeClient

    func makeUIView(context: Context) -> PenView {
        let view = PenView()
        view.client = client
        client.onFrame = { [weak view] data in
            DispatchQueue.main.async { view?.show(frameData: data) }
        }
        client.onH264 = { [weak view] au, key in
            DispatchQueue.main.async { view?.renderer.feed(au, isKey: key) }
        }
        view.renderer.onError = { [weak client] in client?.disableH264() }
        return view
    }

    func updateUIView(_ uiView: PenView, context: Context) {}
}

final class PenView: UIView {
    weak var client: BridgeClient?
    let renderer = H264Renderer()

    private let imageLayer = CALayer()
    private var latestFrame: Data?
    private var decoding = false

    override init(frame: CGRect) {
        super.init(frame: frame)
        backgroundColor = UIColor(red: 14/255, green: 17/255, blue: 23/255, alpha: 1)
        isMultipleTouchEnabled = true
        imageLayer.contentsGravity = .resizeAspect
        layer.addSublayer(imageLayer)
        layer.addSublayer(renderer.layer)
    }
    required init?(coder: NSCoder) { fatalError() }

    override func layoutSubviews() {
        super.layoutSubviews()
        CATransaction.begin()
        CATransaction.setDisableActions(true)
        imageLayer.frame = bounds
        renderer.layer.frame = bounds
        CATransaction.commit()
    }

    // decode off the main thread, always skipping to the newest frame
    func show(frameData: Data) {
        latestFrame = frameData
        guard !decoding else { return }
        decoding = true
        let data = latestFrame!; latestFrame = nil
        DispatchQueue.global(qos: .userInteractive).async { [weak self] in
            let image = UIImage(data: data)?.cgImage
            DispatchQueue.main.async {
                guard let self else { return }
                if let image {
                    CATransaction.begin()
                    CATransaction.setDisableActions(true)
                    self.imageLayer.contents = image
                    CATransaction.commit()
                }
                self.decoding = false
                if let next = self.latestFrame { self.latestFrame = nil; self.show(frameData: next) }
            }
        }
    }

    // ---- Pencil input --------------------------------------------------------

    override func touchesBegan(_ touches: Set<UITouch>, with event: UIEvent?) {
        forward(touches, event: event, phase: "down")
    }
    override func touchesMoved(_ touches: Set<UITouch>, with event: UIEvent?) {
        forward(touches, event: event, phase: "move")
    }
    override func touchesEnded(_ touches: Set<UITouch>, with event: UIEvent?) {
        forward(touches, event: event, phase: "up")
    }
    override func touchesCancelled(_ touches: Set<UITouch>, with event: UIEvent?) {
        forward(touches, event: event, phase: "up")
    }

    private func forward(_ touches: Set<UITouch>, event: UIEvent?, phase: String) {
        guard let client else { return }
        for touch in touches where touch.type == .pencil {
            let samples = (phase == "move")
                ? (event?.coalescedTouches(for: touch) ?? [touch])
                : [touch]
            for sample in samples {
                guard let norm = normalize(sample.location(in: self)) else { continue }
                let pressure = sample.maximumPossibleForce > 0
                    ? Double(sample.force / sample.maximumPossibleForce)
                    : 0.5
                let zenith = Double.pi / 2 - Double(sample.altitudeAngle)
                let azimuth = Double(sample.azimuthAngle(in: self))
                let tiltX = Int((zenith * 180 / .pi) * cos(azimuth))
                let tiltY = Int((zenith * 180 / .pi) * sin(azimuth))
                client.sendPen(phase: phase, x: norm.x, y: norm.y,
                               p: min(max(pressure, 0), 1), tx: tiltX, ty: tiltY)
            }
        }
    }

    /// Map a point in view coordinates onto the aspect-fit image rect -> 0..1
    private func normalize(_ pt: CGPoint) -> (x: Double, y: Double)? {
        guard let client, bounds.width > 0, bounds.height > 0 else { return nil }
        let remote = client.remoteSize
        let scale = min(bounds.width / remote.width, bounds.height / remote.height)
        let w = remote.width * scale, h = remote.height * scale
        let ox = (bounds.width - w) / 2, oy = (bounds.height - h) / 2
        let x = (pt.x - ox) / w, y = (pt.y - oy) / h
        guard (0...1).contains(x), (0...1).contains(y) else { return nil }
        return (Double(x), Double(y))
    }
}
