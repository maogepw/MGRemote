using System.IO;

namespace MGRemote.App.Services;

/// <summary>
/// 极简文件日志：每行立即落盘，供自动化验收读取。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static string _path = DefaultPath();

    private static string DefaultPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MGRemote", "logs");
        return Path.Combine(dir, $"app-{DateTime.Now:yyyyMMdd}.log");
    }

    public static void Init(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (Gate)
        {
            _path = Path.GetFullPath(path);
        }
    }

    public static void Write(string tag, string message = "")
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{tag}] {message}";
        lock (Gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch
            {
                // 日志失败不影响主流程
            }
        }
        System.Diagnostics.Debug.WriteLine(line);
    }
}
