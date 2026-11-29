using System.Net;
using System.Net.Sockets;
using System.Text;
using MGRemote.Core.Models;

namespace MGRemote.Core.Net;

/// <summary>代理握手失败（服务器拒绝 CONNECT/SOCKS5 请求，或响应格式/状态码不对）。</summary>
public sealed class ProxyHandshakeException : Exception
{
    public ProxyHandshakeException(string message) : base(message) { }
}

/// <summary>
/// 本地代理转发桥（方案见 docs/architecture.md 的代理桥段落）：RDP 客户端连 127.0.0.1:&lt;LocalPort&gt;，
/// 桥经 HTTP CONNECT 或 SOCKS5 代理拨到真实目标后双向管道，对 NLA/CredSSP 透明。
/// 每个被接受的本地连接对应一条独立的代理连接（RDP 自动重连复用监听端口）。
/// 拨号+握手受 ConnectTimeout 约束；失败即关闭两侧（RDP 侧表现为 EOF，不会挂死）。
/// 管道对半关闭的处理：某方向读到 EOF 只关对端的写方向（Shutdown Send），另一方向继续。
/// </summary>
public sealed class ProxyBridge : IDisposable
{
    private readonly string _targetHost;
    private readonly int _targetPort;
    private readonly ProxyConfig _proxy;
    private readonly ProxyMode _mode;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly HashSet<TcpClient> _active = new();
    private TcpListener? _listener;

    /// <summary>任意一次代理拨号/握手/管道异常（供上层写日志；桥本身继续监听）。</summary>
    public event Action<Exception>? ConnectionFailed;

    /// <summary>拨号 + 握手的总超时。</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>本地监听端口（Start 之后有效）。</summary>
    public int LocalPort { get; private set; }

    public ProxyBridge(string targetHost, int targetPort, ProxyConfig proxy, ProxyMode mode)
    {
        if (string.IsNullOrEmpty(targetHost)) throw new ArgumentException("target host empty", nameof(targetHost));
        if (mode is not (ProxyMode.Http or ProxyMode.Socks5)) throw new ArgumentException("mode must be Http or Socks5", nameof(mode));
        if (proxy is not { IsUsable: true }) throw new ArgumentException("proxy endpoint not usable", nameof(proxy));
        _targetHost = targetHost;
        _targetPort = targetPort;
        _proxy = proxy;
        _mode = mode;
    }

    /// <summary>在 127.0.0.1 的临时端口上开始监听（RDP 控件随后把它当作 Server/Port）。</summary>
    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>停止监听并关闭所有在途连接。</summary>
    public void Stop()
    {
        _cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;
        TcpClient[] snapshot;
        lock (_lock) snapshot = _active.ToArray();
        foreach (var c in snapshot) { try { c.Close(); } catch { } }
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync()
    {
        var listener = _listener;
        while (listener is not null && !_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break; // 取消/监听关闭
            }
            lock (_lock)
            {
                if (_cts.IsCancellationRequested) { client.Dispose(); return; }
                _active.Add(client);
            }
            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        TcpClient? proxyConn = null;
        try
        {
            client.NoDelay = true;
            using var timeout = new CancellationTokenSource(ConnectTimeout);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, _cts.Token);

            proxyConn = new TcpClient { NoDelay = true };
            await proxyConn.ConnectAsync(_proxy.Host, _proxy.Port, linked.Token).ConfigureAwait(false);
            var stream = proxyConn.GetStream();
            if (_mode == ProxyMode.Http)
                await HandshakeHttpAsync(stream, _targetHost, _targetPort, _proxy, linked.Token).ConfigureAwait(false);
            else
                await HandshakeSocks5Async(stream, _targetHost, _targetPort, _proxy, linked.Token).ConfigureAwait(false);

            var clientStream = client.GetStream();
            var toProxy = RelayAsync(clientStream, stream, proxyConn);
            var toClient = RelayAsync(stream, clientStream, client);
            await Task.WhenAll(WaitOneAsync(toProxy), WaitOneAsync(toClient)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            ConnectionFailed?.Invoke(ex);
        }
        finally
        {
            lock (_lock) _active.Remove(client);
            client.Dispose();
            try { proxyConn?.Dispose(); } catch { }
        }
    }

    private static async Task WaitOneAsync(Task t)
    {
        try { await t.ConfigureAwait(false); } catch { }
    }

    /// <summary>单向管道：读到 EOF 后关闭对端写方向（半关闭），异常按 EOF 处理。</summary>
    private static async Task RelayAsync(Stream src, Stream dst, TcpClient dstClient)
    {
        var buf = new byte[8192];
        try
        {
            int n;
            while ((n = await src.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf, 0, n).ConfigureAwait(false);
                await dst.FlushAsync().ConfigureAwait(false);
            }
        }
        catch { /* 对端关闭按 EOF 处理 */ }
        try { dstClient.Client.Shutdown(SocketShutdown.Send); } catch { }
    }

    // ---------- HTTP CONNECT ----------

    /// <summary>
    /// HTTP CONNECT 握手：发送 CONNECT + Host（有凭据时加 Proxy-Authorization: Basic），
    /// 读完响应头（到空行为止），状态码必须 2xx。
    /// </summary>
    public static async Task HandshakeHttpAsync(Stream s, string host, int port, ProxyConfig proxy, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append("CONNECT ").Append(host).Append(':').Append(port).Append(" HTTP/1.1\r\n");
        sb.Append("Host: ").Append(host).Append(':').Append(port).Append("\r\n");
        if (proxy.HasCredentials)
        {
            var token = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{proxy.User}:{proxy.Password}"));
            sb.Append("Proxy-Authorization: Basic ").Append(token).Append("\r\n");
        }
        sb.Append("\r\n");
        await WriteAllAsync(s, Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);

        var head = await ReadHttpHeadAsync(s, ct).ConfigureAwait(false);
        var statusLine = head.Split('\n')[0].TrimEnd('\r');
        var parts = statusLine.Split(' ');
        if (parts.Length < 2 || !int.TryParse(parts[1], out var code) || code is < 200 or > 299)
            throw new ProxyHandshakeException($"HTTP CONNECT rejected: {statusLine}");
    }

    /// <summary>读 HTTP 响应头直到空行（上限 16KB，防止代理返回非 HTTP 数据时无限增长）。</summary>
    public static async Task<string> ReadHttpHeadAsync(Stream s, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buf = new byte[1];
        int matched = 0; // 连续已匹配的 "\r\n\r\n" 前缀长度
        while (sb.Length < 16384)
        {
            if (await s.ReadAsync(buf, 0, 1, ct).ConfigureAwait(false) == 0)
                throw new ProxyHandshakeException("HTTP CONNECT: proxy closed during handshake");
            sb.Append((char)buf[0]);
            // 状态机匹配连续的 "\r\n\r\n"（13='\r' 10='\n'）
            matched = buf[0] switch
            {
                13 => matched is 0 or 2 ? matched + 1 : 1,
                10 when matched is 1 or 3 => matched + 1,
                _ => 0
            };
            if (matched == 4) break;
        }
        if (matched != 4) throw new ProxyHandshakeException("HTTP CONNECT: oversized or unterminated response head");
        return sb.ToString();
    }

    // ---------- SOCKS5（RFC 1928/1929） ----------

    /// <summary>
    /// SOCKS5 握手：方法协商（有凭据时提供 0x02 用户名/口令认证，否则仅 0x00 无认证），
    /// 然后 CONNECT 请求（域名编码目标地址，兼容主机名与 IP 字面量），要求响应码 0x00。
    /// </summary>
    public static async Task HandshakeSocks5Async(Stream s, string host, int port, ProxyConfig proxy, CancellationToken ct)
    {
        bool useAuth = proxy.HasCredentials;
        await WriteAllAsync(s, useAuth ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }, ct).ConfigureAwait(false);
        var sel = await ReadExactAsync(s, 2, ct).ConfigureAwait(false);
        if (sel[0] != 5) throw new ProxyHandshakeException($"SOCKS5: bad version byte {sel[0]}");
        if (sel[1] == 0xFF) throw new ProxyHandshakeException("SOCKS5: no acceptable auth method");
        if (sel[1] == 2)
        {
            var u = Encoding.UTF8.GetBytes(proxy.User ?? "");
            var p = Encoding.UTF8.GetBytes(proxy.Password ?? "");
            if (u.Length > 255 || p.Length > 255) throw new ProxyHandshakeException("SOCKS5: credentials too long");
            // 子协商格式：VER(1) ULEN(1) UNAME ULEN PLEN(1) PASSWD PLEN（RFC 1929）
            var msg = new byte[3 + u.Length + p.Length];
            msg[0] = 1; msg[1] = (byte)u.Length;
            u.CopyTo(msg, 2);
            msg[2 + u.Length] = (byte)p.Length;
            p.CopyTo(msg, 3 + u.Length);
            await WriteAllAsync(s, msg, ct).ConfigureAwait(false);
            var auth = await ReadExactAsync(s, 2, ct).ConfigureAwait(false);
            if (auth[0] != 1 || auth[1] != 0)
                throw new ProxyHandshakeException($"SOCKS5: username/password auth failed (status={auth[1]})");
        }
        else if (sel[1] != 0)
        {
            throw new ProxyHandshakeException($"SOCKS5: unexpected auth method {sel[1]}");
        }

        var h = Encoding.ASCII.GetBytes(host);
        if (h.Length is < 1 or > 255) throw new ProxyHandshakeException("SOCKS5: invalid target host length");
        var req = new byte[7 + h.Length];
        req[0] = 5; req[1] = 1; req[2] = 0; req[3] = 3; req[4] = (byte)h.Length;
        h.CopyTo(req, 5);
        req[^2] = (byte)(port >> 8); req[^1] = (byte)(port & 0xFF);
        await WriteAllAsync(s, req, ct).ConfigureAwait(false);

        var head = await ReadExactAsync(s, 4, ct).ConfigureAwait(false);
        if (head[0] != 5) throw new ProxyHandshakeException($"SOCKS5: bad version byte {head[0]}");
        if (head[1] != 0) throw new ProxyHandshakeException($"SOCKS5: connect failed, reply code={head[1]}");
        int addrLen = head[3] switch
        {
            1 => 4,
            4 => 16,
            3 => (await ReadExactAsync(s, 1, ct).ConfigureAwait(false))[0],
            _ => -1
        };
        if (addrLen < 0) throw new ProxyHandshakeException($"SOCKS5: bad address type {head[3]}");
        await ReadExactAsync(s, addrLen + 2, ct).ConfigureAwait(false); // BND.ADDR + BND.PORT
    }

    // ---------- 小工具 ----------

    public static async Task WriteAllAsync(Stream s, byte[] data, CancellationToken ct)
    {
        await s.WriteAsync(data, 0, data.Length, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<byte[]> ReadExactAsync(Stream s, int count, CancellationToken ct)
    {
        var buf = new byte[count];
        int off = 0;
        while (off < count)
        {
            int n = await s.ReadAsync(buf, off, count - off, ct).ConfigureAwait(false);
            if (n == 0) throw new ProxyHandshakeException("proxy closed the connection during handshake");
            off += n;
        }
        return buf;
    }
}
