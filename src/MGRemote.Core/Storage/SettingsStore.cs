using System.Text.Json;
using MGRemote.Core.Models;

namespace MGRemote.Core.Storage;

/// <summary>全局设置存储（%AppData%/MGRemote/settings.json），原子写入，损坏时回退默认值。</summary>
public sealed class SettingsStore
{
    public string Directory { get; }
    public string FilePath { get; }

    public SettingsStore(string? dir = null)
    {
        Directory = dir ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MGRemote");
        System.IO.Directory.CreateDirectory(Directory);
        FilePath = System.IO.Path.Combine(Directory, "settings.json");
    }

    public AppSettings Load()
    {
        if (!File.Exists(FilePath)) return new();
        try
        {
            var s = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), ConnectionStore.JsonOpts);
            if (s != null)
            {
                s.GlobalProxy.Password = SecretProtector.Unprotect(s.GlobalProxy.PasswordProtected);
                return s;
            }
        }
        catch { }
        return new();
    }

    public void Save(AppSettings settings)
    {
        var copy = settings;
        var proxy = copy.GlobalProxy;
        if (!string.IsNullOrEmpty(proxy.Password))
        {
            proxy.PasswordProtected = SecretProtector.Protect(proxy.Password);
        }
        proxy.Password = null;

        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(copy, ConnectionStore.JsonOpts));
        if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
        else File.Move(tmp, FilePath);
    }
}
