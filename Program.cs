// PenBridge — use an iPad + Apple Pencil (or any browser with pen input) as a
// pressure-sensitive drawing tablet for this Windows PC.
//
// Windows app: WinForms status window + tray icon hosting a Kestrel server.
// iPad app:    installable PWA served from wwwroot (Add to Home Screen).
//
// Original implementation on public Windows APIs:
//   - screen capture: GDI BitBlt via System.Drawing (MVP; DXGI duplication later)
//   - video out:      MJPEG frames over WebSocket
//   - pen in:         CreateSyntheticPointerDevice / InjectSyntheticPointerInput

using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using QRCoder;

namespace PenBridge;

static class Shared
{
    public static int VideoClients;
    public static int InputClients;
    public static long Quality = 55;        // JPEG quality, UI-adjustable 30..80
    public static string Url = "";
    public static int ScreenW, ScreenH;

    // pairing
    public static string Pin = "";
    public static readonly HashSet<string> Tokens = new();
    static readonly string TokenFile = Path.Combine(AppContext.BaseDirectory, "paired.json");

    public static void LoadTokens()
    {
        Pin = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000, 999999).ToString();
        try
        {
            if (File.Exists(TokenFile))
                foreach (var t in System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(TokenFile)) ?? [])
                    Tokens.Add(t);
        }
        catch { }
    }

    public static void SaveTokens()
    {
        try { File.WriteAllText(TokenFile, System.Text.Json.JsonSerializer.Serialize(Tokens.ToArray())); } catch { }
    }
}

internal static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length >= 2 && args[0] == "--export-icon")
        {
            int sz = args.Length >= 3 ? int.Parse(args[2]) : 1024;
            using var icon = AppIcon.Draw(sz);
            icon.Save(args[1], ImageFormat.Png);
            return;
        }

        Native.SetProcessDPIAware();
        PenInjector.Init();
        Shared.ScreenW = Native.GetSystemMetrics(0);
        Shared.ScreenH = Native.GetSystemMetrics(1);
        Shared.Url = $"http://{LocalIp()}:8787";
        Shared.LoadTokens();
        // pick hardware encoder by GPU vendor; runtime falls back to libx264
        var gpu = Native.GpuName().ToUpperInvariant();
        H264Streamer.Encoder = gpu.Contains("NVIDIA") ? "h264_nvenc"
                             : gpu.Contains("RADEON") || gpu.Contains("AMD") ? "h264_amf"
                             : gpu.Contains("INTEL") ? "h264_qsv"
                             : "libx264";

        var web = BuildWebApp();
        _ = web.RunAsync();

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new MainForm());
        Environment.Exit(0); // takes the web host down with it
    }

    static string LocalIp()
    {
        try
        {
            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, 0);
            s.Connect("8.8.8.8", 65530);
            return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
        }
        catch { return "localhost"; }
    }

    static WebApplication BuildWebApp()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
        });
        builder.WebHost.UseUrls("http://0.0.0.0:8787");
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        var app = builder.Build();

        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.UseWebSockets();

        // pairing gate: streams and info need a paired token (loopback exempt)
        app.Use(async (ctx, next) =>
        {
            var p = ctx.Request.Path.Value ?? "";
            bool guarded = p.StartsWith("/ws/") || p == "/api/info";
            if (guarded && !System.Net.IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress ?? System.Net.IPAddress.None))
            {
                var tok = ctx.Request.Query["t"].FirstOrDefault() ?? ctx.Request.Headers["X-PB-Token"].FirstOrDefault();
                if (tok is null || !Shared.Tokens.Contains(tok)) { ctx.Response.StatusCode = 401; return; }
            }
            await next();
        });

        app.MapPost("/api/pair", async (HttpContext ctx) =>
        {
            var body = await System.Text.Json.JsonSerializer.DeserializeAsync<PairReq>(ctx.Request.Body);
            if (body?.pin != Shared.Pin) return Results.StatusCode(403);
            var token = Guid.NewGuid().ToString("N");
            Shared.Tokens.Add(token);
            Shared.SaveTokens();
            return Results.Json(new { token });
        });

        app.MapGet("/api/info", () => Results.Json(new
        { w = Shared.ScreenW, h = Shared.ScreenH, h264 = H264Streamer.Available }));

        app.Map("/ws/h264", async ctx =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
            using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
            var reader = H264Streamer.Subscribe(out var unsub);
            try
            {
                await foreach (var (key, au) in reader.ReadAllAsync(ctx.RequestAborted))
                {
                    var msg = new byte[au.Length + 1];
                    msg[0] = key ? (byte)1 : (byte)0;
                    au.CopyTo(msg, 1);
                    await ws.SendAsync(msg, WebSocketMessageType.Binary, true, ctx.RequestAborted);
                }
            }
            catch (Exception) { }
            finally { unsub(); }
        });

        // PWA icons, drawn on demand (one design, any size)
        app.MapGet("/icon-{size:int}.png", (int size) =>
        {
            size = Math.Clamp(size, 16, 1024);
            using var bmp = AppIcon.Draw(size);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return Results.Bytes(ms.ToArray(), "image/png");
        });

        app.Map("/ws/video", VideoSocket);
        app.Map("/ws/input", InputSocket);
        return app;
    }

    static async Task VideoSocket(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        Interlocked.Increment(ref Shared.VideoClients);

        var jpegEncoder = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        long lastQ = -1;
        EncoderParameters encParams = null!;

        int w = Shared.ScreenW, h = Shared.ScreenH;
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(bmp);
        using var ms = new MemoryStream();

        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var t0 = Environment.TickCount64;
                if (lastQ != Shared.Quality)
                {
                    lastQ = Shared.Quality;
                    encParams?.Dispose();
                    encParams = new EncoderParameters(1);
                    encParams.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, lastQ);
                }
                g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
                ms.SetLength(0);
                bmp.Save(ms, jpegEncoder, encParams);
                await ws.SendAsync(ms.GetBuffer().AsMemory(0, (int)ms.Length),
                                   WebSocketMessageType.Binary, true, ctx.RequestAborted);
                var elapsed = Environment.TickCount64 - t0;   // ~20 fps cap
                if (elapsed < 50) await Task.Delay((int)(50 - elapsed), ctx.RequestAborted);
            }
        }
        catch (Exception) { /* client went away */ }
        finally { Interlocked.Decrement(ref Shared.VideoClients); encParams?.Dispose(); }
    }

    static async Task InputSocket(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest) { ctx.Response.StatusCode = 400; return; }
        using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        Interlocked.Increment(ref Shared.InputClients);

        var buf = new byte[1024];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                var r = await ws.ReceiveAsync(buf, ctx.RequestAborted);
                if (r.MessageType == WebSocketMessageType.Close) break;
                var ev = JsonSerializer.Deserialize<PenEvent>(buf.AsSpan(0, r.Count));
                if (ev is null) continue;
                int px = (int)Math.Clamp(ev.x * Shared.ScreenW, 0, Shared.ScreenW - 1);
                int py = (int)Math.Clamp(ev.y * Shared.ScreenH, 0, Shared.ScreenH - 1);
                PenInjector.Inject(ev.phase, px, py, ev.p, ev.tx, ev.ty);
            }
        }
        catch (Exception) { }
        finally
        {
            PenInjector.Inject("up", 0, 0, 0, 0, 0); // never leave the pen stuck down
            Interlocked.Decrement(ref Shared.InputClients);
        }
    }
}

record PenEvent(string phase, double x, double y, double p, int tx, int ty);
record PairReq(string pin, string? name);

// ---- the Windows GUI ---------------------------------------------------------
sealed class MainForm : Form
{
    static readonly Color Bg = Color.FromArgb(14, 17, 23);
    static readonly Color Panel = Color.FromArgb(22, 27, 36);
    static readonly Color Fg = Color.FromArgb(205, 214, 228);
    static readonly Color Accent = Color.FromArgb(79, 140, 255);
    static readonly Color Ok = Color.FromArgb(76, 217, 100);

    readonly Label _status = new();
    readonly NotifyIcon _tray = new();
    bool _reallyClose;

    public MainForm()
    {
        Text = $"PenBridge — pairing PIN: {Shared.Pin}";
        ClientSize = new Size(400, 540);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        BackColor = Bg;
        var icon = Icon.FromHandle(AppIcon.Draw(64).GetHicon());
        Icon = icon;
        Native.UseDarkTitleBar(Handle);

        var title = new Label
        {
            Text = "PenBridge",
            Font = new Font("Segoe UI", 20, FontStyle.Bold),
            ForeColor = Color.White,
            AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(0, 18, 400, 40),
        };

        _status.Font = new Font("Segoe UI", 10);
        _status.ForeColor = Fg;
        _status.AutoSize = false;
        _status.TextAlign = ContentAlignment.MiddleCenter;
        _status.Bounds = new Rectangle(0, 62, 400, 24);

        var qr = new PictureBox
        {
            Bounds = new Rectangle(80, 100, 240, 240),
            SizeMode = PictureBoxSizeMode.Zoom,
            BackColor = Bg,
            Image = MakeQr(Shared.Url),
        };

        var url = new Label
        {
            Text = Shared.Url,
            Font = new Font("Consolas", 13, FontStyle.Bold),
            ForeColor = Accent,
            AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(0, 348, 400, 28),
        };

        var hint = new Label
        {
            Text = "Scan the code or open this address in Safari\non the iPad, then “Add to Home Screen”.",
            Font = new Font("Segoe UI", 9),
            ForeColor = Color.FromArgb(130, 140, 155),
            AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(0, 380, 400, 36),
        };

        var qLabel = new Label
        {
            Text = $"Stream quality: {Shared.Quality}",
            Font = new Font("Segoe UI", 9),
            ForeColor = Fg,
            AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(0, 428, 400, 20),
        };

        var slider = new TrackBar
        {
            Minimum = 30, Maximum = 80, Value = (int)Shared.Quality,
            TickFrequency = 10, SmallChange = 5, LargeChange = 10,
            Bounds = new Rectangle(60, 450, 280, 45),
            BackColor = Bg,
        };
        slider.ValueChanged += (_, _) =>
        {
            Shared.Quality = slider.Value;
            qLabel.Text = $"Stream quality: {slider.Value}";
        };

        var mirror = new Label
        {
            Text = $"Mirroring primary display  •  {Shared.ScreenW}×{Shared.ScreenH}  •  ~20 fps",
            Font = new Font("Segoe UI", 8),
            ForeColor = Color.FromArgb(100, 110, 125),
            AutoSize = false, TextAlign = ContentAlignment.MiddleCenter,
            Bounds = new Rectangle(0, 505, 400, 20),
        };

        Controls.AddRange(new Control[] { title, _status, qr, url, hint, qLabel, slider, mirror });

        // tray
        _tray.Icon = icon;
        _tray.Text = "PenBridge";
        _tray.Visible = true;
        _tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        menu.Items.Add("Exit", null, (_, _) => { _reallyClose = true; Close(); });
        _tray.ContextMenuStrip = menu;

        var timer = new System.Windows.Forms.Timer { Interval = 800 };
        timer.Tick += (_, _) => UpdateStatus();
        timer.Start();
        UpdateStatus();

        FormClosing += (_, e) =>
        {
            if (!_reallyClose) { e.Cancel = true; Hide(); } // minimize to tray
            else _tray.Visible = false;
        };
    }

    void UpdateStatus()
    {
        bool on = Shared.VideoClients > 0;
        _status.Text = on ? "●  iPad connected" : $"○  waiting for iPad…   (PIN {Shared.Pin})";
        _status.ForeColor = on ? Ok : Fg;
    }

    static Image MakeQr(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(10,
            new byte[] { 205, 214, 228 }, new byte[] { 14, 17, 23 });
        return Image.FromStream(new MemoryStream(png));
    }
}

// ---- shared icon artwork (window, tray, PWA) ---------------------------------
// Primary: wwwroot/logo-1024.png (Bootstrap Icons "vector-pen" glyph, MIT,
// composited on the brand gradient). Fallback: drawn at runtime.
static class AppIcon
{
    static Bitmap? _master;
    static bool _tried;

    public static Bitmap Draw(int size)
    {
        if (!_tried)
        {
            _tried = true;
            var path = Path.Combine(AppContext.BaseDirectory, "wwwroot", "logo-1024.png");
            try { if (File.Exists(path)) _master = new Bitmap(path); } catch { }
        }
        if (_master is not null)
        {
            var scaled = new Bitmap(size, size);
            using var sg = Graphics.FromImage(scaled);
            sg.InterpolationMode = InterpolationMode.HighQualityBicubic;
            sg.DrawImage(_master, 0, 0, size, size);
            return scaled;
        }
        return DrawFallback(size);
    }

    static Bitmap DrawFallback(int size)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float r = size * 0.22f;
        using var path = Rounded(new RectangleF(0, 0, size, size), r);
        using var bg = new LinearGradientBrush(new Point(0, 0), new Point(size, size),
            Color.FromArgb(79, 140, 255), Color.FromArgb(46, 84, 160));
        g.FillPath(bg, path);
        // pen nib glyph
        using var pen = new Pen(Color.White, size * 0.09f)
        { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawLine(pen, size * 0.30f, size * 0.70f, size * 0.62f, size * 0.38f);
        g.DrawLine(pen, size * 0.62f, size * 0.38f, size * 0.72f, size * 0.28f);
        using var dot = new SolidBrush(Color.White);
        g.FillEllipse(dot, size * 0.26f, size * 0.66f, size * 0.09f, size * 0.09f);
        return bmp;
    }

    static GraphicsPath Rounded(RectangleF b, float r)
    {
        var p = new GraphicsPath();
        p.AddArc(b.X, b.Y, r * 2, r * 2, 180, 90);
        p.AddArc(b.Right - r * 2, b.Y, r * 2, r * 2, 270, 90);
        p.AddArc(b.Right - r * 2, b.Bottom - r * 2, r * 2, r * 2, 0, 90);
        p.AddArc(b.X, b.Bottom - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// ---- Windows Ink synthetic pen device -----------------------------------------
static class PenInjector
{
    static IntPtr _device;

    public static void Init()
    {
        _device = Native.CreateSyntheticPointerDevice(Native.PT_PEN, 1, Native.POINTER_FEEDBACK_NONE);
        if (_device == IntPtr.Zero)
            throw new InvalidOperationException($"CreateSyntheticPointerDevice failed: {Marshal.GetLastWin32Error()}");
    }

    public static void Inject(string phase, int x, int y, double pressure, int tiltX, int tiltY)
    {
        var info = new Native.POINTER_TYPE_INFO { type = Native.PT_PEN };
        info.penInfo.pointerInfo.pointerType = Native.PT_PEN;
        info.penInfo.pointerInfo.ptPixelLocation.x = x;
        info.penInfo.pointerInfo.ptPixelLocation.y = y;
        info.penInfo.pressure = (uint)Math.Clamp(pressure * 1024, 0, 1024);
        info.penInfo.tiltX = Math.Clamp(tiltX, -90, 90);
        info.penInfo.tiltY = Math.Clamp(tiltY, -90, 90);
        info.penInfo.penMask = Native.PEN_MASK_PRESSURE | Native.PEN_MASK_TILT_X | Native.PEN_MASK_TILT_Y;

        info.penInfo.pointerInfo.pointerFlags = phase switch
        {
            "down" => Native.POINTER_FLAG_DOWN | Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT,
            "move" => Native.POINTER_FLAG_UPDATE | Native.POINTER_FLAG_INRANGE | Native.POINTER_FLAG_INCONTACT,
            "hover" => Native.POINTER_FLAG_UPDATE | Native.POINTER_FLAG_INRANGE,
            _ => Native.POINTER_FLAG_UP,
        };

        // The synthetic device goes stale after session changes (lock screen,
        // UAC secure desktop). Recreate it once on failure instead of failing
        // silently forever.
        if (!Native.InjectSyntheticPointerInput(_device, new[] { info }, 1))
        {
            Native.DestroySyntheticPointerDevice(_device);
            _device = Native.CreateSyntheticPointerDevice(Native.PT_PEN, 1, Native.POINTER_FEEDBACK_NONE);
            Native.InjectSyntheticPointerInput(_device, new[] { info }, 1);
        }
    }
}

static class Native
{
    public const uint PT_PEN = 3;
    public const uint POINTER_FEEDBACK_NONE = 3;
    public const uint POINTER_FLAG_INRANGE = 0x00000002;
    public const uint POINTER_FLAG_INCONTACT = 0x00000004;
    public const uint POINTER_FLAG_DOWN = 0x00010000;
    public const uint POINTER_FLAG_UPDATE = 0x00020000;
    public const uint POINTER_FLAG_UP = 0x00040000;
    public const uint PEN_MASK_PRESSURE = 0x00000001;
    public const uint PEN_MASK_TILT_X = 0x00000004;
    public const uint PEN_MASK_TILT_Y = 0x00000008;

    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_INFO
    {
        public uint pointerType;
        public uint pointerId;
        public uint frameId;
        public uint pointerFlags;
        public IntPtr sourceDevice;
        public IntPtr hwndTarget;
        public POINT ptPixelLocation;
        public POINT ptHimetricLocation;
        public POINT ptPixelLocationRaw;
        public POINT ptHimetricLocationRaw;
        public uint dwTime;
        public uint historyCount;
        public int inputData;
        public uint dwKeyStates;
        public ulong PerformanceCount;
        public int ButtonChangeType;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_PEN_INFO
    {
        public POINTER_INFO pointerInfo;
        public uint penFlags;
        public uint penMask;
        public uint pressure;
        public uint rotation;
        public int tiltX;
        public int tiltY;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINTER_TYPE_INFO
    {
        public uint type;
        public POINTER_PEN_INFO penInfo; // pen is the member we use
        // pad to cover the union's POINTER_TOUCH_INFO size difference
        public uint _pad0, _pad1, _pad2, _pad3;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr CreateSyntheticPointerDevice(uint pointerType, uint maxCount, uint mode);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool InjectSyntheticPointerInput(IntPtr device, POINTER_TYPE_INFO[] pointerInfo, uint count);

    [DllImport("user32.dll")]
    public static extern void DestroySyntheticPointerDevice(IntPtr device);

    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevices(string? device, uint devNum, ref DISPLAY_DEVICE dd, uint flags);
    public static string GpuName()
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        return EnumDisplayDevices(null, 0, ref dd, 0) ? dd.DeviceString : "";
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    public static void UseDarkTitleBar(IntPtr hwnd)
    {
        int on = 1;
        _ = DwmSetWindowAttribute(hwnd, 20 /*DWMWA_USE_IMMERSIVE_DARK_MODE*/, ref on, sizeof(int));
    }
}
