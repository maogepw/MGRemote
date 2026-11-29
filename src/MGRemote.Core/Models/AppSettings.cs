namespace MGRemote.Core.Models;

/// <summary>全局设置：默认（全局）代理等。连接配置 ProxyMode=Inherit 时使用。</summary>
public sealed class AppSettings
{
    /// <summary>全局代理模式（Direct=不走代理；Http/Socks5 时 GlobalProxy 生效）。</summary>
    public ProxyMode GlobalProxyMode { get; set; } = ProxyMode.Direct;
    public ProxyConfig GlobalProxy { get; set; } = new();
    public string DefaultUserName { get; set; } = "";
}
