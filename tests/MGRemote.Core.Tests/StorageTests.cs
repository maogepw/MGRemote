using MGRemote.Core.Models;
using MGRemote.Core.Storage;

namespace MGRemote.Core.Tests;

/// <summary>临时目录夹具，测试后清理。</summary>
internal sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mgremote-test-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(Path, recursive: true); } catch { }
    }
}

public class ConnectionStoreTests
{
    private static ConnectionProfile Sample(string password = "test-password-123") => new()
    {
        Name = "测试机",
        Host = "23.160.161.111",
        Port = 43389,
        UserName = "Administrator",
        Password = password,
        ProxyMode = ProxyMode.Http,
        Proxy = new ProxyConfig { Host = "127.0.0.1", Port = 7890, Password = "proxy-pass" },
        RedirectDrives = true,
        ScalePercent = 125
    };

    [Fact]
    public void RoundTrip_Preserves_Fields_And_Protects_Passwords_OnDisk()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);

        var profile = Sample();
        store.Upsert(profile);

        var json = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("test-password-123", json);
        Assert.DoesNotContain("proxy-pass", json);

        var loaded = store.Load();
        Assert.Single(loaded);
        var p = loaded[0];
        Assert.Equal("测试机", p.Name);
        Assert.Equal("23.160.161.111", p.Host);
        Assert.Equal(43389, p.Port);
        Assert.Equal("Administrator", p.UserName);
        Assert.Equal("test-password-123", p.Password);
        Assert.Equal(ProxyMode.Http, p.ProxyMode);
        Assert.Equal(7890, p.Proxy.Port);
        Assert.Equal("proxy-pass", p.Proxy.Password);
        Assert.True(p.RedirectDrives);
        Assert.Equal(125, p.ScalePercent);
    }

    /// <summary>窗口状态持久化（用户要求：记住上次窗口的尺寸/位置，下次连接还原）。</summary>
    [Fact]
    public void Window_Geometry_RoundTrips_And_Survives_Clone()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);

        var profile = Sample();
        profile.Window = new WindowGeometry { X = 120, Y = 80, Width = 1440, Height = 900, Maximized = true };
        // 编辑器保存走的是 Clone，窗口状态不能在那一步丢掉
        Assert.Equal(1440, profile.Clone().Window!.Width);
        store.Upsert(profile);

        var loaded = store.Load()[0];
        Assert.NotNull(loaded.Window);
        Assert.Equal(120, loaded.Window!.X);
        Assert.Equal(80, loaded.Window.Y);
        Assert.Equal(1440, loaded.Window.Width);
        Assert.Equal(900, loaded.Window.Height);
        Assert.True(loaded.Window.Maximized);
        Assert.True(loaded.Window.IsUsable);

        // 从没打开过窗口的连接不落盘 window 字段（旧文件也读得回来：Window 为 null）
        var fresh = Sample();
        fresh.Name = "C";
        store.Upsert(fresh);
        Assert.Null(store.Load().First(x => x.Name == "C").Window);
    }

    [Fact]
    public void Corrupt_File_Recovers_Empty_And_Creates_Backup()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);
        File.WriteAllText(store.FilePath, "{ this is not json ");

        var loaded = store.Load();

        Assert.Empty(loaded);
        Assert.NotEmpty(Directory.GetFiles(dir.Path, "connections.json.bad-*"));
    }

    [Fact]
    public void Upsert_And_Delete_Persist_Across_Loads()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);

        var a = Sample(); a.Name = "A";
        var b = Sample(); b.Name = "B";
        store.Upsert(a);
        store.Upsert(b);
        Assert.Equal(2, store.Load().Count);

        // 更新 A 的口令
        a.Password = "new-pass";
        store.Upsert(a);

        store.Delete(b.Id);
        var loaded = store.Load();
        Assert.Single(loaded);
        Assert.Equal(a.Id, loaded[0].Id);
        Assert.Equal("new-pass", loaded[0].Password);
    }

    [Fact]
    public void Save_Is_Atomic_NoTmpFileLeftBehind()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);
        store.Save(new[] { Sample() });
        Assert.False(File.Exists(store.FilePath + ".tmp"));
    }

    [Fact]
    public void Empty_Password_Is_Not_Stored_As_Protected()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);
        var p = Sample(password: "");
        store.Upsert(p);
        var loaded = store.Load();
        Assert.Equal("", loaded[0].Password);
        Assert.Null(loaded[0].PasswordProtected);
    }
}

public class SettingsStoreTests
{
    [Fact]
    public void Missing_File_Returns_Defaults()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.Path);
        var s = store.Load();
        Assert.Equal("", s.GlobalProxy.Host);
        Assert.Equal(0, s.GlobalProxy.Port);
    }

    [Fact]
    public void GlobalProxy_RoundTrip_Protects_Password()
    {
        using var dir = new TempDir();
        var store = new SettingsStore(dir.Path);
        var s = new AppSettings
        {
            GlobalProxy = new ProxyConfig { Host = "127.0.0.1", Port = 7890, User = "u", Password = "s3cret" },
            DefaultUserName = "Administrator"
        };
        store.Save(s);

        var json = File.ReadAllText(store.FilePath);
        Assert.DoesNotContain("s3cret", json);

        var loaded = store.Load();
        Assert.Equal("127.0.0.1", loaded.GlobalProxy.Host);
        Assert.Equal(7890, loaded.GlobalProxy.Port);
        Assert.Equal("u", loaded.GlobalProxy.User);
        Assert.Equal("s3cret", loaded.GlobalProxy.Password);
        Assert.Equal("Administrator", loaded.DefaultUserName);
    }
}

public class SecretProtectorTests
{
    [Fact]
    public void RoundTrip_Works()
    {
        var p = SecretProtector.Protect("test-password-123");
        Assert.NotEqual("test-password-123", p);
        Assert.Equal("test-password-123", SecretProtector.Unprotect(p));
    }

    [Fact]
    public void Tampered_Or_Empty_Returns_Null()
    {
        Assert.Null(SecretProtector.Unprotect(null));
        Assert.Null(SecretProtector.Unprotect(""));
        Assert.Null(SecretProtector.Unprotect("not-base64!!!"));
        var p = SecretProtector.Protect("abc");
        Assert.Null(SecretProtector.Unprotect(p + "XX"));
    }
}
