using MGRemote.Core.Models;
using MGRemote.Core.Storage;

namespace MGRemote.Core.Net;

/// <summary>
/// 解析一次连接实际生效的代理：ProxyMode=Inherit 时取全局设置（settings.json），
/// 其余按连接自身配置；不可用（无地址/端口或模式为直连）一律按直连处理。
/// </summary>
public static class ProxyResolver
{
    public static (ProxyMode Mode, ProxyConfig? Proxy) Resolve(ConnectionProfile profile, AppSettings? settings = null)
    {
        var mode = profile.ProxyMode;
        var cfg = profile.Proxy;
        if (mode == ProxyMode.Inherit)
        {
            settings ??= new SettingsStore().Load();
            mode = settings.GlobalProxyMode;
            cfg = settings.GlobalProxy;
        }
        if (mode is ProxyMode.Http or ProxyMode.Socks5 && cfg is { IsUsable: true })
            return (mode, cfg);
        return (ProxyMode.Direct, null);
    }
}
