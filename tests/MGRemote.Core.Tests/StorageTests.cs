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

    /// <summary>
    /// 只改指定字段的写法（ConnectionStore.Update）：不许拿调用方手里的旧快照整条替换。
    /// 真实坑：连接窗口关闭时刚存下用户拖出来的窗口尺寸，随后缩放校验结束又用打开窗口那一刻的
    /// 旧 profile 整条 Upsert，磁盘上的新几何被盖回旧值（用户要求「记住窗口大小位置」就是这么失效的）。
    /// </summary>
    [Fact]
    public void Update_Changes_Only_Target_Fields_And_Keeps_Freshly_Written_Geometry()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);

        var profile = Sample();
        store.Upsert(profile);

        // 另一条路径（窗口关闭）先写下用户拖出来的尺寸
        store.Update(profile.Id, p => p.Window = new WindowGeometry { X = 10, Y = 20, Width = 1600, Height = 1000 });

        // 旧快照（打开窗口那刻，Window 是空）随后写缩放结论：几何不能被它盖回去
        var stale = profile.Clone();
        Assert.Null(stale.Window);
        store.Update(stale.Id, p =>
        {
            p.LearnedScalePercent = 150;
            p.LearnedScaleBand = 57;
        });

        var loaded = store.Load()[0];
        Assert.Equal(150, loaded.LearnedScalePercent);
        Assert.Equal(57, loaded.LearnedScaleBand);
        Assert.NotNull(loaded.Window);
        Assert.Equal(1600, loaded.Window!.Width);
        Assert.Equal(20, loaded.Window.Y);

        // 卡片被删掉后 Update 不复活它
        store.Delete(profile.Id);
        store.Update(profile.Id, p => p.LearnedScalePercent = 175);
        Assert.Empty(store.Load());
    }

    [Fact]
    public void Window_Geometry_IsUsable_Is_Not_Persisted()
    {
        using var dir = new TempDir();
        var store = new ConnectionStore(dir.Path);
        var profile = Sample();
        profile.Window = new WindowGeometry { X = 1, Y = 2, Width = 1280, Height = 800 };
        store.Upsert(profile);

        var json = File.ReadAllText(store.FilePath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var win = doc.RootElement[0].GetProperty("window");
        var keys = win.EnumerateObject().Select(p => p.Name).ToArray();
        // 只读计算属性不该落盘：几何对象只应该有 x/y/width/height/maximized 五个字段
        Assert.Equal(new[] { "x", "y", "width", "height", "maximized" }, keys);
        Assert.True(store.Load()[0].Window!.IsUsable);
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
