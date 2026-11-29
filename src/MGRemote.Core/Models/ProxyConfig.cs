namespace MGRemote.Core.Models;

/// <summary>代理模式：继承全局设置 / 直连 / HTTP CONNECT / SOCKS5。</summary>
public enum ProxyMode { Inherit, Direct, Http, Socks5 }

/// <summary>音频策略。</summary>
public enum AudioMode { PlayRemote, PlayLocal, DoNotPlay }

/// <summary>显示尺寸模式。</summary>
// S7-O：Custom（自定义分辨率）已砍掉，只剩自适应窗口；成员保留是因为 connections.json 按数字存枚举，
// 旧卡片 resolution=1 删成员会导致反序列化失败（迁移见 ConnectionProfile.MigrateResolution）。
public enum ResolutionMode { FitWindow, Custom }

/// <summary>代理端点配置。Password 为运行时明文，PasswordProtected 为持久化密文。</summary>
public sealed class ProxyConfig
{
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public string? User { get; set; }
    public string? Password { get; set; }
    public string? PasswordProtected { get; set; }

    public bool HasCredentials => !string.IsNullOrEmpty(User);

    public bool IsUsable => !string.IsNullOrEmpty(Host) && Port > 0;

    public ProxyConfig Clone() => new()
    {
        Host = Host,
        Port = Port,
        User = User,
        Password = Password,
        PasswordProtected = PasswordProtected
    };
}
