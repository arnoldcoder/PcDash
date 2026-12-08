using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PcDash;

public sealed class CameraChannel
{
    public int Channel { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
}

public sealed class DvrConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 554;
    public string User { get; set; } = "admin";
    /// <summary>Encrypted with Windows DPAPI: only this Windows user on this PC can read it.</summary>
    public string? PasswordProtected { get; set; }
    public List<CameraChannel> Cameras { get; set; } = [];
}

public sealed record DvrLogin(string? Host, int Port, string? User, string? Password);
public sealed record CameraFrame(long Seq, byte[] Jpeg);

/// <summary>
/// Live pictures from a Dahua-compatible DVR/NVR. FFmpeg turns each RTSP stream into JPEGs, and runs only while a phone is watching.
/// Settings live in %APPDATA%\PcDash\dvr.json. Nothing is recorded.
/// </summary>
public sealed class CameraService : IDisposable
{
    static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PcDash", "dvr.json");
    const int MaxChannels = 32;
    const string LoginRefused = "The DVR refused the login. Open setup on the PC and connect again.";

    readonly object _lock = new();
    readonly SemaphoreSlim _connectGate = new(1, 1);
    readonly Dictionary<(int channel, bool hd), CameraStream> _streams = [];
    DvrConfig _cfg = Load();
    // Set when the DVR refuses the login. Dahua locks the account after a few bad tries, so nothing retries until setup is redone.
    string? _loginError;
    DateTime _loginCheckedUtc;
    bool _loginOk;

    static DvrConfig Load()
    {
        try
        {
            if (File.Exists(FilePath) && JsonSerializer.Deserialize<DvrConfig>(File.ReadAllText(FilePath), ConfigStore.Json) is { } c)
            {
                c.Cameras ??= [];
                return c;
            }
        }
        catch { }
        return new();
    }

    static void Save(DvrConfig cfg)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(cfg, ConfigStore.Json));
    }

    public object PhoneView()
    {
        lock (_lock)
            return new
            {
                configured = _cfg.PasswordProtected != null && _cfg.Cameras.Any(c => c.Enabled),
                error = _loginError ?? (FFmpeg.ExePath == null ? "FFmpeg isn't installed on the PC." : null),
                cameras = _cfg.Cameras.Where(c => c.Enabled).Select(c => new { channel = c.Channel, name = c.Name }).ToArray(),
            };
    }

    /// <summary>For the setup page. The password never leaves the app.</summary>
    public object SetupView()
    {
        lock (_lock)
            return new
            {
                host = _cfg.Host, port = _cfg.Port, user = _cfg.User,
                hasPassword = _cfg.PasswordProtected != null,
                ffmpeg = FFmpeg.ExePath != null,
                error = _loginError,
                cameras = _cfg.Cameras.ToArray(),
            };
    }

    /// <summary>Logs in, finds the channels and saves. Throws with a readable message; a failed login changes nothing.</summary>
    public async Task ConnectAsync(DvrLogin login)
    {
        var host = login.Host?.Trim() ?? "";
        var user = login.User?.Trim() ?? "";
        if (Uri.CheckHostName(host) is not (UriHostNameType.IPv4 or UriHostNameType.Dns)) throw new InvalidOperationException("Enter the DVR's IP address.");
        if (login.Port is < 1 or > 65535) throw new InvalidOperationException("The port must be between 1 and 65535.");
        if (user == "") throw new InvalidOperationException("Enter the DVR user name.");

        await _connectGate.WaitAsync();
        try
        {
            DvrConfig old;
            lock (_lock) old = _cfg;
            var password = login.Password;
            if (string.IsNullOrEmpty(password))
            {
                // A saved password is only reused for the DVR and user it was entered for.
                if (old.PasswordProtected == null || old.Host != host || old.Port != login.Port || old.User != user)
                    throw new InvalidOperationException("Enter the DVR password.");
                password = Unprotect(old.PasswordProtected);
            }

            var found = new List<int>();
            for (int ch = 1, misses = 0; ch <= MaxChannels && misses < 3; ch++)
            {
                int status;
                try { status = await RtspProbe.DescribeAsync(host, login.Port, user, password, ch); }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
                {
                    if (ch == 1) throw new InvalidOperationException($"Can't reach a DVR at {host}:{login.Port}.");
                    status = 0;
                }
                if (status is 401 or 403)
                {
                    // Before any success the login itself is wrong. Later, the user just may not be allowed to see that channel.
                    if (found.Count == 0) throw new InvalidOperationException("The DVR refused this user name or password. It may lock the account after a few wrong tries.");
                    break;
                }
                if (status == 200) { found.Add(ch); misses = 0; } else misses++;
            }
            if (found.Count == 0) throw new InvalidOperationException("The DVR answered, but no camera channels were found.");

            var sameDvr = old.Host == host && old.Port == login.Port;
            Apply(new DvrConfig
            {
                Host = host, Port = login.Port, User = user,
                PasswordProtected = Protect(password),
                Cameras = [.. found.Select(ch => (sameDvr ? old.Cameras.FirstOrDefault(c => c.Channel == ch) : null)
                    ?? new CameraChannel { Channel = ch, Name = "Camera " + ch })],
            });
        }
        finally { _connectGate.Release(); }
    }

    public void UpdateCameras(List<CameraChannel> cameras)
    {
        lock (_lock)
        {
            foreach (var c in _cfg.Cameras)
                if (cameras.FirstOrDefault(x => x.Channel == c.Channel) is { } n)
                {
                    c.Enabled = n.Enabled;
                    c.Name = string.IsNullOrWhiteSpace(n.Name) ? "Camera " + c.Channel : n.Name.Trim();
                }
            Save(_cfg);
        }
    }

    public void Forget() => Apply(new DvrConfig());

    void Apply(DvrConfig cfg)
    {
        lock (_lock)
        {
            Save(cfg);
            _cfg = cfg;
            _loginError = null;
            _loginCheckedUtc = default;
            StopAll();
        }
    }

    /// <summary>
    /// One login try before streams start. Without it, a changed DVR password would make every camera
    /// send a bad login at the same moment, which is enough to lock the account.
    /// </summary>
    async Task<bool> LoginWorksAsync()
    {
        await _connectGate.WaitAsync();
        try
        {
            DvrConfig cfg;
            lock (_lock)
            {
                if (_loginError != null || _cfg.PasswordProtected == null || _cfg.Cameras.Count == 0) return false;
                if (DateTime.UtcNow - _loginCheckedUtc < TimeSpan.FromSeconds(_loginOk ? 15 : 5)) return _loginOk;
                cfg = _cfg;
            }
            int status = 0;
            string? error = null;
            try { status = await RtspProbe.DescribeAsync(cfg.Host, cfg.Port, cfg.User, Unprotect(cfg.PasswordProtected), cfg.Cameras[0].Channel); }
            catch (CryptographicException) { error = "The saved DVR password can't be read. Enter it again in setup."; }
            catch { } // DVR off or unreachable: try again later
            if (status is 401 or 403) error = LoginRefused;
            lock (_lock)
            {
                if (cfg != _cfg) return false; // settings changed meanwhile
                _loginCheckedUtc = DateTime.UtcNow;
                _loginOk = status == 200;
                if (error != null) { _loginError = error; StopAll(); }
                return _loginOk;
            }
        }
        finally { _connectGate.Release(); }
    }

    /// <summary>The next picture newer than <paramref name="after"/>, or null if none arrives within a second.</summary>
    public async Task<CameraFrame?> GetFrameAsync(int channel, bool hd, long after, CancellationToken ct)
    {
        CameraStream? stream;
        bool running;
        lock (_lock)
        {
            if (!_cfg.Cameras.Any(c => c.Channel == channel && c.Enabled)) return null;
            running = _streams.TryGetValue((channel, hd), out stream) && !stream.Ended;
        }
        if (!running && !await LoginWorksAsync()) return null;
        lock (_lock)
        {
            if (_loginError != null || FFmpeg.ExePath is not { } exe || _cfg.PasswordProtected == null) return null;
            if (!_cfg.Cameras.Any(c => c.Channel == channel && c.Enabled)) return null;
            if (!_streams.TryGetValue((channel, hd), out stream) || stream.Ended)
            {
                // After a failure, wait a little before trying the camera again.
                if (stream != null && DateTime.UtcNow - stream.StartedUtc < TimeSpan.FromSeconds(5)) return null;
                var password = Unprotect(_cfg.PasswordProtected);
                var url = $"rtsp://{Uri.EscapeDataString(_cfg.User)}:{Uri.EscapeDataString(password)}@{_cfg.Host}:{_cfg.Port}{RtspProbe.PathFor(channel, hd ? 0 : 1)}";
                stream = new CameraStream(exe, url, hd, OnLoginRefused);
                _streams[(channel, hd)] = stream;
                stream.Start();
            }
        }
        return await stream.NextAsync(after, ct);
    }

    void OnLoginRefused(CameraStream source)
    {
        lock (_lock)
        {
            if (!_streams.ContainsValue(source)) return; // from before the settings changed
            _loginError = LoginRefused;
            StopAll();
        }
    }

    void StopAll()
    {
        foreach (var s in _streams.Values) s.Dispose();
        _streams.Clear();
    }

    public void Dispose() { lock (_lock) StopAll(); }

    static string Protect(string s) => Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(s), null, DataProtectionScope.CurrentUser));
    static string Unprotect(string s)
    {
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(s), null, DataProtectionScope.CurrentUser)); }
        catch (FormatException ex) { throw new CryptographicException(ex.Message, ex); }
    }
}

/// <summary>One FFmpeg process for one camera. Stops by itself when nobody has asked for a picture for a while.</summary>
sealed class CameraStream(string ffmpeg, string url, bool hd, Action<CameraStream> loginRefused) : IDisposable
{
    static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(10);
    static readonly TimeSpan StalledAfter = TimeSpan.FromSeconds(20);

    readonly CancellationTokenSource _stop = new();
    readonly object _lock = new();
    TaskCompletionSource _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
    CameraFrame? _latest;
    volatile bool _ended;
    long _lastAskedTicks = DateTime.UtcNow.Ticks;
    long _lastFrameTicks = DateTime.UtcNow.Ticks;

    public DateTime StartedUtc { get; } = DateTime.UtcNow;
    public bool Ended => _ended;

    public void Start() => _ = Task.Run(RunAsync);
    public void Dispose() => _stop.Cancel();

    public async Task<CameraFrame?> NextAsync(long after, CancellationToken ct)
    {
        Interlocked.Exchange(ref _lastAskedTicks, DateTime.UtcNow.Ticks);
        Task arrived;
        lock (_lock)
        {
            if (_ended) return null;
            if (_latest != null && _latest.Seq != after) return _latest;
            arrived = _arrived.Task;
        }
        try { await arrived.WaitAsync(TimeSpan.FromSeconds(1), ct); }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException) { return null; }
        lock (_lock) return _latest;
    }

    async Task RunAsync()
    {
        Process? p = null;
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            string filter = hd ? "fps=10,scale='min(1280,iw)':-2" : "fps=5,scale='min(704,iw)':-2";
            foreach (var a in new[] {
                "-hide_banner", "-loglevel", "error", "-threads", "2",
                "-protocol_whitelist", "pipe,rtsp,rtp,udp,tcp", "-f", "concat", "-safe", "0", "-i", "pipe:0",
                "-map", "0:v:0", "-an", "-vf", filter, "-c:v", "mjpeg", "-pix_fmt", "yuvj420p", "-q:v", "5", "-f", "image2pipe", "pipe:1" })
                psi.ArgumentList.Add(a);

            _stop.Token.ThrowIfCancellationRequested();
            p = Process.Start(psi)!;
            p.ErrorDataReceived += (_, e) =>
            {
                if (e.Data != null && e.Data.Contains("401 Unauthorized", StringComparison.OrdinalIgnoreCase)) loginRefused(this);
            };
            p.BeginErrorReadLine();
            // The address holds the password, so it goes in through stdin: command lines are visible to other programs and get logged.
            await p.StandardInput.WriteAsync($"ffconcat version 1.0\nfile '{url}'\noption rtsp_transport tcp\noption timeout 8000000\n");
            p.StandardInput.Close();

            _ = WatchAsync();
            await ReadFramesAsync(p.StandardOutput.BaseStream, _stop.Token);
            if (!_stop.IsCancellationRequested) p.WaitForExit(2000); // lets the last error lines arrive
        }
        catch { }
        finally
        {
            _stop.Cancel();
            if (p != null)
            {
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
                p.Dispose();
            }
            lock (_lock) { _ended = true; _latest = null; _arrived.TrySetResult(); }
        }
    }

    async Task WatchAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(1000, _stop.Token);
                var now = DateTime.UtcNow.Ticks;
                if (now - Interlocked.Read(ref _lastAskedTicks) > IdleAfter.Ticks || now - Interlocked.Read(ref _lastFrameTicks) > StalledAfter.Ticks)
                    _stop.Cancel();
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Splits FFmpeg's output into JPEGs. FF D9 can't occur inside compressed data, so it marks the end of a picture.</summary>
    async Task ReadFramesAsync(Stream s, CancellationToken ct)
    {
        var buf = new byte[64 * 1024];
        using var pic = new MemoryStream();
        byte prev = 0;
        int n;
        while ((n = await s.ReadAsync(buf, ct)) > 0)
        {
            int start = 0;
            for (int i = 0; i < n; i++)
            {
                if (prev == 0xFF && buf[i] == 0xD9)
                {
                    pic.Write(buf, start, i + 1 - start);
                    Publish(pic.ToArray());
                    pic.SetLength(0);
                    start = i + 1;
                }
                prev = buf[i];
            }
            pic.Write(buf, start, n - start);
        }
    }

    void Publish(byte[] jpeg)
    {
        Interlocked.Exchange(ref _lastFrameTicks, DateTime.UtcNow.Ticks);
        lock (_lock)
        {
            // Time-based numbers don't repeat after a restart.
            _latest = new CameraFrame(Math.Max((_latest?.Seq ?? 0) + 1, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), jpeg);
            _arrived.TrySetResult();
            _arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }
}

/// <summary>Asks the DVR about one channel: checks the login and whether the channel exists, without starting video.</summary>
static class RtspProbe
{
    public static string PathFor(int channel, int subtype) => $"/cam/realmonitor?channel={channel}&subtype={subtype}";

    public static async Task<int> DescribeAsync(string host, int port, string user, string password, int channel)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(host, port, cts.Token);
        var s = tcp.GetStream();
        var uri = $"rtsp://{host}:{port}{PathFor(channel, 1)}";

        var (status, headers) = await SendAsync(s, uri, 1, null, cts.Token);
        if (status != 401) return status;

        var digest = Regex.Match(headers, @"^WWW-Authenticate:\s*Digest\s+(.*)$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        if (!digest.Success) throw new InvalidOperationException("The DVR uses a login method PC Dash doesn't support.");
        string Field(string name) => Regex.Match(digest.Groups[1].Value, $@"(?:^|[,\s]){name}=""([^""]*)""", RegexOptions.IgnoreCase).Groups[1].Value;
        string realm = Field("realm"), nonce = Field("nonce");
        var response = Md5($"{Md5($"{user}:{realm}:{password}")}:{nonce}:{Md5($"DESCRIBE:{uri}")}");
        var quoted = user.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var auth = $"Digest username=\"{quoted}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{uri}\", response=\"{response}\"";
        return (await SendAsync(s, uri, 2, auth, cts.Token)).status;
    }

    // MD5 is what RTSP digest login uses; the DVR doesn't offer anything else.
    static string Md5(string s) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(s)));

    static async Task<(int status, string headers)> SendAsync(NetworkStream s, string uri, int seq, string? auth, CancellationToken ct)
    {
        var req = $"DESCRIBE {uri} RTSP/1.0\r\nCSeq: {seq}\r\nUser-Agent: PcDash\r\nAccept: application/sdp\r\n{(auth == null ? "" : $"Authorization: {auth}\r\n")}\r\n";
        await s.WriteAsync(Encoding.UTF8.GetBytes(req), ct);
        var all = "";
        var buf = new byte[4096];
        int end;
        while ((end = all.IndexOf("\r\n\r\n", StringComparison.Ordinal)) < 0)
        {
            int n = await s.ReadAsync(buf, ct);
            if (n == 0 || all.Length > 65536) throw new IOException("The DVR closed the connection.");
            all += Encoding.Latin1.GetString(buf, 0, n);
        }
        var headers = all[..end].Replace("\r", "");
        // Read past the body so the next answer on this connection starts cleanly.
        _ = int.TryParse(Regex.Match(headers, @"^Content-Length:\s*(\d+)", RegexOptions.IgnoreCase | RegexOptions.Multiline).Groups[1].Value, out int length);
        for (int have = all.Length - end - 4; have < Math.Min(length, 65536);)
        {
            int n = await s.ReadAsync(buf, ct);
            if (n == 0) break;
            have += n;
        }
        var m = Regex.Match(headers, @"^RTSP/1\.\d (\d{3})");
        return (m.Success ? int.Parse(m.Groups[1].Value) : 0, headers);
    }
}

static class FFmpeg
{
    static string? _path;

    /// <summary>Looks next to PcDash.exe first, then on PATH. Keeps looking until found, so installing it later works.</summary>
    public static string? ExePath => _path ??= Find();

    static string? Find()
    {
        var dirs = new List<string?>
        {
            Path.GetDirectoryName(Environment.ProcessPath),
            // Chocolatey's ffmpeg.exe on PATH is only a launcher; prefer the real program.
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"chocolatey\lib\ffmpeg\tools\ffmpeg\bin"),
        };
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
            dirs.AddRange((Environment.GetEnvironmentVariable("PATH", target) ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        foreach (var d in dirs)
        {
            if (string.IsNullOrEmpty(d) || !Path.IsPathFullyQualified(d)) continue;
            var exe = Path.Combine(d, "ffmpeg.exe");
            if (File.Exists(exe)) return exe;
        }
        return null;
    }
}
