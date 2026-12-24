// Shared H.264 pipeline: one GDI capture loop feeds one ffmpeg process;
// Annex-B output is split into access units and fanned out to subscribers.
// New subscribers start at the next keyframe (SPS/PPS prepended).
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Threading.Channels;

namespace PenBridge;

static class H264Streamer
{
    record Sub(Channel<(bool key, byte[] au)> Ch) { public bool Started; }

    static readonly object _lock = new();
    static readonly List<Sub> _subs = new();
    static Process? _ff;
    static CancellationTokenSource? _cts;
    static byte[]? _paramSets; // last SPS+PPS annex-b

    public static string FfmpegPath = @"C:\tools\ffmpeg\ffmpeg.exe";
    public static string Encoder = "libx264";

    public static bool Available => File.Exists(FfmpegPath);

    public static ChannelReader<(bool key, byte[] au)> Subscribe(out Action unsub)
    {
        var sub = new Sub(Channel.CreateBounded<(bool, byte[])>(
            new BoundedChannelOptions(8) { FullMode = BoundedChannelFullMode.DropOldest }));
        lock (_lock) { _subs.Add(sub); if (_ff is null) Start(); }
        unsub = () => { lock (_lock) { _subs.Remove(sub); if (_subs.Count == 0) Stop(); } };
        return sub.Ch.Reader;
    }

    static void Start()
    {
        _cts = new CancellationTokenSource();
        int w = Shared.ScreenW & ~1, h = Shared.ScreenH & ~1;
        string encArgs = Encoder switch
        {
            "h264_nvenc" => "-c:v h264_nvenc -preset p1 -tune ll -profile:v baseline",
            "h264_amf"   => "-c:v h264_amf -usage ultralowlatency -profile:v baseline",
            "h264_qsv"   => "-c:v h264_qsv -preset veryfast -profile:v baseline",
            _            => "-c:v libx264 -preset ultrafast -tune zerolatency -profile:v baseline",
        };
        _ff = Process.Start(new ProcessStartInfo
        {
            FileName = FfmpegPath,
            Arguments = $"-hide_banner -loglevel error -f rawvideo -pix_fmt bgra -s {w}x{h} -r 30 -i pipe:0 " +
                        $"-an {encArgs} -g 30 -bf 0 -b:v 8M -maxrate 10M -bufsize 2M -f h264 pipe:1",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        _ff.EnableRaisingEvents = true;
        _ff.Exited += (_, _) =>
        {
            // hardware encoder refused? one retry on software
            lock (_lock)
                if (_subs.Count > 0 && Encoder != "libx264") { Encoder = "libx264"; Start(); }
        };
        var token = _cts.Token;
        Task.Run(() => CaptureLoop(w, h, token), token);
        Task.Run(() => ReadLoop(token), token);
    }

    static void Stop()
    {
        _cts?.Cancel();
        try { _ff?.Kill(); } catch { }
        _ff = null;
    }

    static void CaptureLoop(int w, int h, CancellationToken ct)
    {
        using var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        var buf = new byte[w * h * 4];
        var stdin = _ff!.StandardInput.BaseStream;
        while (!ct.IsCancellationRequested)
        {
            long t0 = Environment.TickCount64;
            try
            {
                g.CopyFromScreen(0, 0, 0, 0, bmp.Size);
                var d = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                System.Runtime.InteropServices.Marshal.Copy(d.Scan0, buf, 0, buf.Length);
                bmp.UnlockBits(d);
                stdin.Write(buf, 0, buf.Length);
            }
            catch { return; }
            long el = Environment.TickCount64 - t0;
            if (el < 33) Thread.Sleep((int)(33 - el));
        }
    }

    // split Annex-B stream into access units; new AU starts at a slice NAL
    // (type 1/5) whose first_mb_in_slice == 0 (MSB of payload byte set)
    static void ReadLoop(CancellationToken ct)
    {
        var stdout = _ff!.StandardOutput.BaseStream;
        var pending = new List<byte[]>();  // NALs of current AU
        bool pendingKey = false;
        var acc = new MemoryStream();
        var read = new byte[65536];
        int searchFrom = 0;

        void EmitAu()
        {
            if (pending.Count == 0) return;
            int len = pending.Sum(n => n.Length + 4);
            var au = new byte[len]; int o = 0;
            foreach (var n in pending)
            { au[o] = 0; au[o+1] = 0; au[o+2] = 0; au[o+3] = 1; o += 4; n.CopyTo(au, o); o += n.Length; }
            Broadcast(pendingKey, au);
            pending.Clear(); pendingKey = false;
        }

        void HandleNal(byte[] nal)
        {
            if (nal.Length < 2) return;
            int type = nal[0] & 0x1F;
            bool newSlice = (type is 1 or 5) && (nal[1] & 0x80) != 0;
            if (newSlice && pending.Any(p => (p[0] & 0x1F) is 1 or 5)) EmitAu();
            if (type == 7) // cache SPS(+PPS follows)
            {
                _spsTmp = nal;
            }
            else if (type == 8 && _spsTmp is not null)
            {
                var ps = new byte[_spsTmp.Length + nal.Length + 8]; int o = 0;
                ps[3] = 1; o = 4; _spsTmp.CopyTo(ps, o); o += _spsTmp.Length;
                ps[o+3] = 1; o += 4; nal.CopyTo(ps, o);
                _paramSets = ps; _spsTmp = null;
            }
            if (type == 5) pendingKey = true;
            pending.Add(nal);
        }

        static int FindSc(byte[] b, int from, int len, out int scLen)
        {
            for (int i = from; i + 3 < len; i++)
                if (b[i] == 0 && b[i + 1] == 0)
                {
                    if (b[i + 2] == 1) { scLen = 3; return i; }
                    if (b[i + 2] == 0 && b[i + 3] == 1) { scLen = 4; return i; }
                }
            scLen = 0; return -1;
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                int n = stdout.Read(read, 0, read.Length);
                if (n <= 0) break;
                acc.Write(read, 0, n);
                var b = acc.GetBuffer(); int len = (int)acc.Length;
                int pos = 0;
                while (true)
                {
                    int sc1 = FindSc(b, pos, len, out int l1);
                    if (sc1 < 0) break;
                    int payload = sc1 + l1;
                    int sc2 = FindSc(b, payload, len, out _);
                    if (sc2 < 0) { pos = sc1; break; }   // NAL incomplete, keep from here
                    HandleNal(b[payload..sc2]);
                    pos = sc2;
                }
                if (pos > 0)
                {
                    var tail = b[pos..len];
                    acc.SetLength(0);
                    acc.Write(tail, 0, tail.Length);
                }
                _ = searchFrom;
            }
        }
        catch { }
    }
    static byte[]? _spsTmp;

    static void Broadcast(bool key, byte[] au)
    {
        lock (_lock)
        {
            foreach (var s in _subs)
            {
                if (!s.Started)
                {
                    if (!key || _paramSets is null) continue;
                    s.Started = true;
                    var joined = new byte[_paramSets.Length + au.Length];
                    _paramSets.CopyTo(joined, 0); au.CopyTo(joined, _paramSets.Length);
                    s.Ch.Writer.TryWrite((true, joined));
                }
                else s.Ch.Writer.TryWrite((key, au));
            }
        }
    }
}
