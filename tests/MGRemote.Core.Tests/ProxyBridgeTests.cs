using System.Net;
using System.Net.Sockets;
using System.Text;
using MGRemote.Core.Models;
using MGRemote.Core.Net;

namespace MGRemote.Core.Tests;

/// <summary>
/// S5 代理桥单测：内置假代理服务器（TCP 监听，按 HTTP CONNECT / SOCKS5 协议应答），
/// 覆盖握手成功后的双向管道、认证、拒绝/超时（RDP 侧应看到 EOF 而非挂死）、半关闭。
/// </summary>
public class ProxyBridgeTests
{
    // ---------- 假代理服务器与测试工具 ----------

    /// <summary>启动一个假代理服务器：每条连接交给 handler 处理，返回监听端口与停止句柄。</summary>
    private static (int Port, IDisposable Stop) StartFakeProxy(Func<TcpClient, Task> handler)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var run = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient c;
                try { c = await listener.AcceptTcpClientAsync(); } catch { break; }
                _ = Task.Run(async () =>
                {
                    try { await handler(c); }
                    finally { c.Dispose(); }
                });
            }
        });
        return (((IPEndPoint)listener.LocalEndpoint).Port, new Stoppable(() =>
        {
            try { listener.Stop(); } catch { }
            run.Wait(1000);
        }));
    }

    private sealed class Stoppable : IDisposable
    {
        private readonly Action _act;
        public Stoppable(Action act) => _act = act;
        public void Dispose() => _act();
    }

    private static async Task<byte[]> ReadExactAsync(Stream s, int n)
    {
        var buf = new byte[n];
        int off = 0;
        while (off < n)
        {
            int r = await s.ReadAsync(buf, off, n - off);
            if (r == 0) throw new EndOfStreamException($"unexpected EOF at {off}/{n}");
            off += r;
        }
        return buf;
    }

    /// <summary>读客户端请求头直到空行（假 HTTP 代理用）。</summary>
    private static async Task<string> ReadHeadAsync(Stream s)
    {
        var sb = new StringBuilder();
        var b = new byte[1];
        while (true)
        {
            if (await s.ReadAsync(b, 0, 1) == 0) break;
            sb.Append((char)b[0]);
            if (sb.Length >= 4 && sb.ToString(sb.Length - 4, 4) == "\r\n\r\n") break;
        }
        return sb.ToString();
    }

    /// <summary>启动桥并连上它的本地端口，返回（桥, RDP 侧连接流）。</summary>
    private static async Task<(ProxyBridge Bridge, Stream RdpSide)> ConnectThroughBridgeAsync(
        int proxyPort, ProxyMode mode, string targetHost = "example.test", int targetPort = 7000,
        ProxyConfig? proxyOverride = null, TimeSpan? timeout = null)
    {
        var cfg = proxyOverride ?? new ProxyConfig { Host = "127.0.0.1", Port = proxyPort };
        var bridge = new ProxyBridge(targetHost, targetPort, cfg, mode);
        if (timeout is not null) bridge.ConnectTimeout = timeout.Value;
        bridge.Start();
        var rdp = new TcpClient();
        await rdp.ConnectAsync(IPAddress.Loopback, bridge.LocalPort);
        return (bridge, rdp.GetStream());
    }

    private static ProxyConfig ProxyWithAuth(int port) =>
        new() { Host = "127.0.0.1", Port = port, User = "u1", Password = "p@ss" };

    // ---------- HTTP CONNECT ----------

    [Fact]
    public async Task HttpConnect_Handshake_Ok_Pipes_Both_Directions()
    {
        var tcs = new TaskCompletionSource();
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            var head = await ReadHeadAsync(s);
            Assert.StartsWith("CONNECT example.test:7000 HTTP/1.1", head);
            Assert.Contains("Host: example.test:7000", head);
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("HTTP/1.1 200 Connection established\r\n\r\n"), default);
            // 先主动下行一帧，再回显上行（验证两个方向）
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("hi"), default);
            Assert.Equal("abc", Encoding.ASCII.GetString(await ReadExactAsync(s, 3)));
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("ABC"), default);
            tcs.TrySetResult();
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Http);
            using (bridge)
            {
                Assert.Equal("hi", Encoding.ASCII.GetString(await ReadExactAsync(rdp, 2)));
                await ProxyBridge.WriteAllAsync(rdp, Encoding.ASCII.GetBytes("abc"), default);
                Assert.Equal("ABC", Encoding.ASCII.GetString(await ReadExactAsync(rdp, 3)));
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task HttpConnect_Sends_Basic_Proxy_Authorization()
    {
        var tcs = new TaskCompletionSource();
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            var head = await ReadHeadAsync(s);
            string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("u1:p@ss"));
            Assert.Contains("Proxy-Authorization: " + expected, head);
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nProxy-Agent: fake\r\n\r\n"), default);
            var one = await ReadExactAsync(s, 1);
            await ProxyBridge.WriteAllAsync(s, new byte[] { (byte)(one[0] - 32) }, default); // 回显大写
            tcs.TrySetResult();
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Http, proxyOverride: ProxyWithAuth(port));
            using (bridge)
            {
                await ProxyBridge.WriteAllAsync(rdp, Encoding.ASCII.GetBytes("z"), default);
                Assert.Equal("Z", Encoding.ASCII.GetString(await ReadExactAsync(rdp, 1)));
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task HttpConnect_Non200_Closes_RdpSide_With_Eof()
    {
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            _ = await ReadHeadAsync(s);
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\n\r\n"), default);
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Http);
            using (bridge)
            {
                var buf = new byte[1];
                using var timeout = new CancellationTokenSource(5000);
                // 握手被拒 → RDP 侧应立即看到 EOF（0），而不是挂住
                Assert.Equal(0, await rdp.ReadAsync(buf, 0, 1, timeout.Token));
            }
        }
    }

    // ---------- SOCKS5 ----------

    [Fact]
    public async Task Socks5_NoAuth_Handshake_Ok_Pipes_Both_Directions()
    {
        var tcs = new TaskCompletionSource();
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            var greet = await ReadExactAsync(s, 3); // VER NMETHODS METHODS
            Assert.Equal(new byte[] { 5, 1, 0 }, greet);
            await ProxyBridge.WriteAllAsync(s, new byte[] { 5, 0 }, default);
            var req = await ReadExactAsync(s, 5);
            Assert.Equal(new byte[] { 5, 1, 0, 3, 12 }, req); // CONNECT 域名编码
            var hostBytes = await ReadExactAsync(s, 12);
            Assert.Equal("example.test", Encoding.ASCII.GetString(hostBytes));
            var portBytes = await ReadExactAsync(s, 2);
            Assert.Equal(7000, (portBytes[0] << 8) | portBytes[1]);
            await ProxyBridge.WriteAllAsync(s, new byte[] { 5, 0, 0, 1, 127, 0, 0, 1, 0, 0 }, default);
            Assert.Equal("ping", Encoding.ASCII.GetString(await ReadExactAsync(s, 4)));
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("pong"), default);
            tcs.TrySetResult();
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Socks5);
            using (bridge)
            {
                await ProxyBridge.WriteAllAsync(rdp, Encoding.ASCII.GetBytes("ping"), default);
                Assert.Equal("pong", Encoding.ASCII.GetString(await ReadExactAsync(rdp, 4)));
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task Socks5_UserPass_Auth_Works()
    {
        var tcs = new TaskCompletionSource();
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            var greet = await ReadExactAsync(s, 4); // VER NMETHODS METHODS(00,02)
            Assert.Equal(new byte[] { 5, 2, 0, 2 }, greet); // 提供 无认证+用户名口令
            await ProxyBridge.WriteAllAsync(s, new byte[] { 5, 2 }, default); // 选择 0x02
            var sub = await ReadExactAsync(s, 1 + 1 + 2 + 1 + 4); // VER ULEN U PLEN P（u1 / p@ss）
            Assert.Equal(new byte[] { 1, 2 }, sub.AsSpan(0, 2).ToArray());
            Assert.Equal("u1", Encoding.UTF8.GetString(sub, 2, 2));
            Assert.Equal("p@ss", Encoding.UTF8.GetString(sub, 5, 4));
            await ProxyBridge.WriteAllAsync(s, new byte[] { 1, 0 }, default);
            var req = await ReadExactAsync(s, 5);
            Assert.Equal(new byte[] { 5, 1, 0, 3, 12 }, req);
            await ReadExactAsync(s, 14); // host + port
            await ProxyBridge.WriteAllAsync(s, new byte[] { 5, 0, 0, 3, 0, 0, 0 }, default); // VER RET RSV ATYP=域名 ALEN=0 + BND.PORT
            Assert.Equal("x", Encoding.ASCII.GetString(await ReadExactAsync(s, 1)));
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("y"), default);
            tcs.TrySetResult();
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Socks5, proxyOverride: ProxyWithAuth(port));
            using (bridge)
            {
                await ProxyBridge.WriteAllAsync(rdp, Encoding.ASCII.GetBytes("x"), default);
                Assert.Equal("y", Encoding.ASCII.GetString(await ReadExactAsync(rdp, 1)));
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task Socks5_Auth_Failure_Closes_RdpSide()
    {
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            await ReadExactAsync(s, 4); // 问候 [5,2,0,2]
            await ProxyBridge.WriteAllAsync(s, new byte[] { 5, 2 }, default);
            await ReadExactAsync(s, 9); // 子协商（u1 / p@ss）
            await ProxyBridge.WriteAllAsync(s, new byte[] { 1, 1 }, default); // 认证失败
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Socks5, proxyOverride: ProxyWithAuth(port));
            using (bridge)
            {
                using var timeout = new CancellationTokenSource(5000);
                Assert.Equal(0, await rdp.ReadAsync(new byte[1], 0, 1, timeout.Token));
            }
        }
    }

    [Fact]
    public async Task Socks5_Method_Rejected_Closes_RdpSide()
    {
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            await ReadExactAsync(s, 2);
            await ProxyBridge.WriteAllAsync(s, new byte[] { 5, 0xFF }, default);
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Socks5);
            using (bridge)
            {
                using var timeout = new CancellationTokenSource(5000);
                Assert.Equal(0, await rdp.ReadAsync(new byte[1], 0, 1, timeout.Token));
            }
        }
    }

    // ---------- 超时与半关闭 ----------

    [Fact]
    public async Task Proxy_Silent_After_Accept_Bridges_Out_On_Timeout()
    {
        var keep = new TaskCompletionSource();
        var (port, stop) = StartFakeProxy(async c =>
        {
            // 接受连接但不回任何握手数据，直到测试结束
            await keep.Task;
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Http, timeout: TimeSpan.FromMilliseconds(300));
            using (bridge)
            {
                var failed = new TaskCompletionSource();
                bridge.ConnectionFailed += _ => failed.TrySetResult();
                using var timeout = new CancellationTokenSource(5000);
                // 拨号+握手超时 → 桥关闭 RDP 侧（EOF），并上报失败
                Assert.Equal(0, await rdp.ReadAsync(new byte[1], 0, 1, timeout.Token));
                await failed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            keep.SetResult();
        }
    }

    [Fact]
    public async Task HalfClose_Client_ShutdownSend_Forwards_Eof_But_Other_Direction_Keeps_Flowing()
    {
        var tcs = new TaskCompletionSource();
        var (port, stop) = StartFakeProxy(async c =>
        {
            var s = c.GetStream();
            _ = await ReadHeadAsync(s);
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\n\r\n"), default);
            // 先收到 RDP 侧半关闭前发送的最后一个字节
            Assert.Equal("q", Encoding.ASCII.GetString(await ReadExactAsync(s, 1)));
            // 再读到 RDP 侧半关闭的 EOF
            var one = new byte[1];
            int n;
            using (var t = new CancellationTokenSource(5000))
                n = await s.ReadAsync(one, 0, 1, t.Token);
            Assert.Equal(0, n);
            // 反方向仍必须可用：下行数据要能继续送达 RDP 侧
            await ProxyBridge.WriteAllAsync(s, Encoding.ASCII.GetBytes("tail"), default);
            tcs.TrySetResult();
        });
        using (stop)
        {
            var (bridge, rdp) = await ConnectThroughBridgeAsync(port, ProxyMode.Http);
            using (bridge)
            {
                await ProxyBridge.WriteAllAsync(rdp, Encoding.ASCII.GetBytes("q"), default);
                // 半关闭：只关 RDP→代理 的写方向
                var sock = ((System.Net.Sockets.NetworkStream)rdp).Socket;
                sock.Shutdown(SocketShutdown.Send);
                await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal("tail", Encoding.ASCII.GetString(await ReadExactAsync(rdp, 4)));
            }
        }
    }

    // ---------- URL 解析与有效代理解析 ----------

    [Fact]
    public void ProxyUrl_Parses_Http_And_Socks5_With_Credentials()
    {
        Assert.True(ProxyUrl.TryParse("http://127.0.0.1:7890", out var m1, out var c1));
        Assert.Equal(ProxyMode.Http, m1);
        Assert.Equal(("127.0.0.1", 7890), (c1.Host, c1.Port));

        Assert.True(ProxyUrl.TryParse("socks5://127.0.0.1:7890", out var m2, out var c2));
        Assert.Equal(ProxyMode.Socks5, m2);

        Assert.True(ProxyUrl.TryParse("socks5://u1:p%40ss@proxy.example.com:1080", out var m3, out var c3));
        Assert.Equal(ProxyMode.Socks5, m3);
        Assert.Equal(("proxy.example.com", 1080), (c3.Host, c3.Port));
        Assert.Equal("u1", c3.User);
        Assert.Equal("p@ss", c3.Password);

        Assert.False(ProxyUrl.TryParse("ftp://127.0.0.1:21", out _, out _));
        Assert.False(ProxyUrl.TryParse("not a url", out _, out _));
        Assert.False(ProxyUrl.TryParse("", out _, out _));
    }

    [Fact]
    public void ProxyResolver_Prefers_Profile_Then_Global_Then_Direct()
    {
        var global = new AppSettings
        {
            GlobalProxyMode = ProxyMode.Socks5,
            GlobalProxy = new ProxyConfig { Host = "127.0.0.1", Port = 7890 }
        };

        // Inherit → 用全局
        var p1 = new ConnectionProfile { Host = "h", ProxyMode = ProxyMode.Inherit };
        var (m1, c1) = ProxyResolver.Resolve(p1, global);
        Assert.Equal(ProxyMode.Socks5, m1);
        Assert.Equal(7890, c1!.Port);

        // 连接级覆盖全局
        var p2 = new ConnectionProfile { Host = "h", ProxyMode = ProxyMode.Http, Proxy = new ProxyConfig { Host = "p", Port = 3128 } };
        var (m2, c2) = ProxyResolver.Resolve(p2, global);
        Assert.Equal(ProxyMode.Http, m2);
        Assert.Equal(3128, c2!.Port);

        // 连接级直连：即使全局有代理也不走
        var p3 = new ConnectionProfile { Host = "h", ProxyMode = ProxyMode.Direct };
        var (m3, c3) = ProxyResolver.Resolve(p3, global);
        Assert.Equal(ProxyMode.Direct, m3);
        Assert.Null(c3);

        // 全局模式是代理但地址不可用 → 直连
        var emptyGlobal = new AppSettings { GlobalProxyMode = ProxyMode.Http };
        var (m4, c4) = ProxyResolver.Resolve(p1, emptyGlobal);
        Assert.Equal(ProxyMode.Direct, m4);
        Assert.Null(c4);
    }
}
