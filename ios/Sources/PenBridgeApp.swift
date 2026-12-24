// PenBridge iPad client — native counterpart of the wwwroot PWA.
// Speaks the same protocol as the Windows server:
//   ws://<host>/ws/video  : binary JPEG frames in
//   ws://<host>/ws/input  : JSON pen events out {phase,x,y,p,tx,ty}
//   GET /api/info         : {"w":<px>,"h":<px>} remote screen size

import SwiftUI

@main
struct PenBridgeApp: App {
    var body: some Scene {
        WindowGroup { ContentView() }
    }
}

struct ContentView: View {
    @AppStorage("host") private var host = "192.168.1.90:8787"
    @StateObject private var client = BridgeClient()
    @State private var pin = ""
    @Environment(\.scenePhase) private var scenePhase

    var body: some View {
        ZStack {
            Color(red: 14/255, green: 17/255, blue: 23/255).ignoresSafeArea()
            if client.connected {
                CanvasScreen(client: client)
                    .ignoresSafeArea()
                    .statusBarHidden()
                    .persistentSystemOverlays(.hidden)
            } else {
                connectForm
            }
        }
        .onChange(of: scenePhase) { _, phase in
            if phase == .active { client.reconnectIfStale() }
        }
    }

    private var connectForm: some View {
        VStack(spacing: 24) {
            Image(systemName: "pencil.and.outline")
                .font(.system(size: 56))
                .foregroundStyle(Color(red: 79/255, green: 140/255, blue: 1))
            Text("PenBridge").font(.largeTitle.bold()).foregroundStyle(.white)
            Text("Enter the address shown in the PenBridge window on your PC")
                .font(.subheadline).foregroundStyle(.secondary)
                .multilineTextAlignment(.center)

            TextField("192.168.1.90:8787", text: $host)
                .textFieldStyle(.roundedBorder)
                .keyboardType(.URL)
                .autocorrectionDisabled()
                .textInputAutocapitalization(.never)
                .frame(maxWidth: 360)

            if client.needsPin {
                TextField("Pairing PIN (shown on the PC)", text: $pin)
                    .textFieldStyle(.roundedBorder)
                    .keyboardType(.numberPad)
                    .frame(maxWidth: 360)
                Button {
                    client.pair(pin: pin.trimmingCharacters(in: .whitespaces))
                } label: {
                    Label("Pair", systemImage: "lock.open").frame(maxWidth: 360)
                }
                .buttonStyle(.borderedProminent)
                .disabled(pin.count < 6)
            } else {
                Button {
                    client.connect(host: host.replacingOccurrences(of: "http://", with: ""))
                } label: {
                    Label(client.connecting ? "Connecting…" : "Connect",
                          systemImage: "link")
                        .frame(maxWidth: 360)
                }
                .buttonStyle(.borderedProminent)
                .disabled(client.connecting)
            }

            if let err = client.lastError {
                Text(err).font(.footnote).foregroundStyle(.red)
            }
        }
        .padding(40)
    }
}
