using MGRemote.Core.Models;

namespace MGRemote.Core.Net;

/// <summary>
/// 代理 URL 解析（smoke 参数 --proxy http://127.0.0.1:7890 / socks5://...）：
/// 支持 http:// 与 socks5:// 两种方案，可选 user:pass@ 凭据（百分号编码自动解码）。
/// </summary>
public static class ProxyUrl
{
    public static bool TryParse(string? url, out ProxyMode mode, out ProxyConfig config)
    {
        mode = ProxyMode.Direct;
        config = new ProxyConfig();
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return false;

        mode = uri.Scheme switch
        {
            "http" or "https" => ProxyMode.Http,
            "socks5" or "socks5h" => ProxyMode.Socks5,
            _ => ProxyMode.Direct
        };
        if (mode == ProxyMode.Direct) return false;

        var host = uri.DnsSafeHost;
        if (string.IsNullOrEmpty(host)) return false;
        int port = uri.Port > 0 ? uri.Port : (mode == ProxyMode.Http ? 80 : 1080);

        config = new ProxyConfig { Host = host, Port = port };
        var userInfo = uri.UserInfo;
        if (!string.IsNullOrEmpty(userInfo))
        {
            var parts = userInfo.Split(':', 2);
            config.User = Uri.UnescapeDataString(parts[0]);
            if (parts.Length == 2) config.Password = Uri.UnescapeDataString(parts[1]);
        }
        return true;
    }
}
