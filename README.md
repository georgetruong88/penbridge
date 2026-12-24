# PenBridge

Use an iPad + Apple Pencil as a pressure-sensitive pen display for a Windows PC.
Original implementation — user-mode only, no kernel drivers.

## Components

| Path | What |
|---|---|
| `Program.cs`, `penbridge.csproj` | Windows app: WinForms status window + tray icon hosting a Kestrel server (port 8787). Screen mirror out as MJPEG over WebSocket; pen in via `InjectSyntheticPointerInput` (real Windows Ink pressure + tilt). |
| `wwwroot/` | iPad PWA client (Safari → Add to Home Screen). Apple Pencil pressure/tilt via PointerEvents. |
| `ios/` | Native iPadOS client (SwiftUI + UIKit pen layer). Same wire protocol as the PWA. |
| `.github/workflows/ios.yml` | Builds the native app as an **unsigned IPA** on a free macOS runner. |

## Wire protocol

- `GET /api/info` → `{"w":<px>,"h":<px>}` remote screen size
- `ws://host:8787/ws/video` → binary JPEG frames (newest-wins on the client)
- `ws://host:8787/ws/input` ← JSON `{"phase":"down|move|hover|up","x":0..1,"y":0..1,"p":0..1,"tx":deg,"ty":deg}`

## Windows build

```powershell
dotnet build -c Release
.\bin\Release\net8.0-windows\penbridge.exe
```

## Native iPad app

1. Push to GitHub → the `iOS build` workflow produces the `PenBridge-unsigned-ipa` artifact
   (or run it manually from the Actions tab).
2. Download the artifact on the PC, unzip to get `PenBridge-unsigned.ipa`.
3. Install with [Sideloadly](https://sideloadly.io) over USB — it signs with your Apple ID
   (free account: app must be re-signed every 7 days).

The PWA in `wwwroot/` needs none of that: open `http://<pc>:8787` in Safari and
Add to Home Screen.

## Credits

App icon glyph: [`vector-pen`](https://icons.getbootstrap.com/icons/vector-pen/)
from Bootstrap Icons, © The Bootstrap Authors, [MIT license](https://github.com/twbs/icons/blob/main/LICENSE);
composited on an original gradient (`icon.html` is the build source).
