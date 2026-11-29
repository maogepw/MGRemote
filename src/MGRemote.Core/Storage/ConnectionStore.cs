using System.Text.Json;
using System.Text.Json.Serialization;
using MGRemote.Core.Models;

namespace MGRemote.Core.Storage;

/// <summary>
/// 连接配置 JSON 存储（%AppData%/MGRemote/connections.json）。
/// 原子写入（临时文件 + Replace）；文件损坏时备份为 .bad-&lt;时间戳&gt; 并从空列表恢复。
/// </summary>
public sealed class ConnectionStore
{
    internal static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string Directory { get; }
    public string FilePath { get; }

    public ConnectionStore(string? dir = null)
    {
        Directory = dir ?? System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MGRemote");
        System.IO.Directory.CreateDirectory(Directory);
        FilePath = System.IO.Path.Combine(Directory, "connections.json");
    }

    public List<ConnectionProfile> Load()
    {
        if (!File.Exists(FilePath)) return new();

        string text;
        try { text = File.ReadAllText(FilePath); }
        catch { return new(); }

        List<ConnectionProfile>? list;
        try
        {
            list = JsonSerializer.Deserialize<List<ConnectionProfile>>(text, JsonOpts);
        }
        catch
        {
            list = null;
        }

        // S7-O：自定义分辨率已砍掉。connections.json 里枚举按数字存储，旧卡片 resolution=1（Custom）
        // 在反序列化成功后统一迁移成 FitWindow（自适应窗口）；枚举成员保留否则删成员会让整库加载失败，
        // 见 ConnectionProfile 的 Resolution/CustomWidth/Height 注释。
        if (list is not null)
            foreach (var p in list)
                if (p.Resolution == ResolutionMode.Custom) p.Resolution = ResolutionMode.FitWindow;

        if (list == null)
        {
            // 损坏：备份后从空列表恢复
            try
            {
                var backup = FilePath + ".bad-" + DateTime.Now.ToString("yyyyMMddHHmmss");
                File.Copy(FilePath, backup, overwrite: true);
                File.Delete(FilePath);
            }
            catch { }
            return new();
        }

        foreach (var p in list)
        {
            p.Password = SecretProtector.Unprotect(p.PasswordProtected) ?? "";
            p.Proxy.Password = SecretProtector.Unprotect(p.Proxy.PasswordProtected);
        }
        return list;
    }

    public void Save(IEnumerable<ConnectionProfile> profiles)
    {
        var snapshot = profiles.Select(p =>
        {
            var c = p.Clone();
            c.PasswordProtected = string.IsNullOrEmpty(p.Password) ? null : SecretProtector.Protect(p.Password);
            if (!string.IsNullOrEmpty(p.Proxy.Password))
            {
                c.Proxy.PasswordProtected = SecretProtector.Protect(p.Proxy.Password!);
            }
            else
            {
                c.Proxy.PasswordProtected = p.Proxy.PasswordProtected; // 保留旧密文（未修改时不清空）
            }
            c.Proxy.Password = null;
            c.Password = "";
            return c;
        }).ToList();

        var tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot, JsonOpts));
        if (File.Exists(FilePath))
        {
            File.Replace(tmp, FilePath, null);
        }
        else
        {
            File.Move(tmp, FilePath);
        }
    }

    public List<ConnectionProfile> Upsert(ConnectionProfile profile)
    {
        var list = Load();
        profile.UpdatedUtc = DateTime.UtcNow;
        var idx = list.FindIndex(x => x.Id == profile.Id);
        if (idx >= 0) list[idx] = profile;
        else list.Add(profile);
        Save(list);
        return list;
    }

    /// <summary>
    /// 只改一条卡片的若干字段：先重新读盘、改、再存。绝不拿调用方手里的旧快照整条替换——
    /// 旧快照会把别处刚写下的新内容覆盖掉。实测过的坑：窗口关闭时刚存下用户拖出来的尺寸
    /// （MainWindow 的 WindowClosed 处理器），随后缩放校验结束又用打开时那份旧 profile
    /// 整条 Upsert 一次，磁盘上的新几何被旧值盖了回去（app-20261129.log 13:44:41 那条）。
    /// id 不存在（卡片被删）时什么都不做，不复活它。
    /// </summary>
    public List<ConnectionProfile> Update(string id, Action<ConnectionProfile> mutate)
    {
        var list = Load();
        var p = list.Find(x => x.Id == id);
        if (p is null) return list;
        mutate(p);
        p.UpdatedUtc = DateTime.UtcNow;
        Save(list);
        return list;
    }

    public List<ConnectionProfile> Delete(string id)
    {
        var list = Load();
        list.RemoveAll(x => x.Id == id);
        Save(list);
        return list;
    }
}
