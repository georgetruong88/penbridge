# Sends a scripted pen stroke through PenBridge's input WebSocket —
# the exact path the iPad client uses — to verify Windows Ink injection.
$ws = [System.Net.WebSockets.ClientWebSocket]::new()
$ct = [System.Threading.CancellationToken]::None
$ws.ConnectAsync([Uri]"ws://127.0.0.1:8787/ws/input", $ct).Wait()

function Send-Pen($phase, $x, $y, $p, $tx, $ty) {
    $json = '{"phase":"' + $phase + '","x":' + $x + ',"y":' + $y + ',"p":' + $p + ',"tx":' + $tx + ',"ty":' + $ty + '}'
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
    $seg = [ArraySegment[byte]]::new($bytes)
    $ws.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $true, $ct).Wait()
}

# sine wave across the middle of the screen, pressure swelling 0.15 -> 1.0 -> 0.15
$steps = 120
Send-Pen "down" 0.25 0.55 0.2 0 0
for ($i = 0; $i -le $steps; $i++) {
    $t = $i / $steps
    $x = 0.25 + 0.5 * $t
    $y = 0.55 + 0.12 * [math]::Sin($t * 4 * [math]::PI)
    $p = 0.15 + 0.85 * [math]::Sin($t * [math]::PI)   # swell in the middle
    Send-Pen "move" ([math]::Round($x,4)) ([math]::Round($y,4)) ([math]::Round($p,3)) 20 5
    Start-Sleep -Milliseconds 8
}
Send-Pen "up" 0.75 0.55 0 0 0
$ws.CloseAsync([System.Net.WebSockets.WebSocketCloseStatus]::NormalClosure, "done", $ct).Wait()
"stroke sent"
