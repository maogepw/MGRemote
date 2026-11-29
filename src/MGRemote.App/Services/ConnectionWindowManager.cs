using System.Collections.Concurrent;
using MGRemote.App.Services;
using MGRemote.Core.Models;

namespace MGRemote.App;

/// <summary>
/// 连接窗口管理器：每个连接在独立 STA 线程内以 Application.Run 驱动 ConnectionForm
/// （RDP 控件只在 WinForms 消息循环下推进，见 S3 对照实验实测），支持多开。
/// 事件（StatusChanged/WindowClosed）在连接窗口线程触发，订阅方需自行 marshal 回 UI 线程。
/// </summary>
public sealed class ConnectionWindowManager
{
    private readonly ConcurrentDictionary<string, ConnectionForm> _windows = new();
    private int _nextIndex;

    public event Action<string, string>? StatusChanged;

    /// <summary>
    /// 连接窗口已关闭（在窗口线程触发）。第二个参数是该窗口最后的尺寸/位置，
    /// 订阅方按连接持久化，下次连接还原（用户要求）。
    /// </summary>
    public event Action<string, WindowGeometry?>? WindowClosed;

    public int OpenCount => _windows.Count;

    /// <summary>打开（或激活已打开的）连接窗口。返回 false 表示窗口创建失败。</summary>
    public bool Open(ConnectionProfile profile)
    {
        if (_windows.TryGetValue(profile.Id, out var existing))
        {
            try { existing.BeginInvoke(new Action(() => { existing.WindowState = System.Windows.Forms.FormWindowState.Normal; existing.Activate(); })); }
            catch { /* 窗口正在关闭 */ }
            return true;
        }

        var ready = new ManualResetEventSlim(false);
        ConnectionForm? created = null;
        Exception? error = null;
        int index = Interlocked.Increment(ref _nextIndex);

        var thread = new Thread(() =>
        {
            try
            {
                created = new ConnectionForm(profile);
                created.StatusChanged += (id, text) => StatusChanged?.Invoke(id, text);
            }
            catch (Exception ex)
            {
                error = ex;
            }
            finally
            {
                ready.Set();
            }
            if (created is null) return;
            try
            {
                System.Windows.Forms.Application.Run(created);
            }
            catch (Exception ex)
            {
                AppLog.Write("CONN_WINDOW_EXCEPTION", $"{profile.Id} {ex.Message}");
            }
        })
        {
            Name = "MGRemote-Conn-" + profile.Id,
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!ready.Wait(10000) || error is not null || created is null)
        {
            AppLog.Write("CONN_WINDOW_CREATE_FAIL", $"{profile.Id} {error?.Message ?? "timeout"}");
            return false;
        }

        var form = created;
        _windows[profile.Id] = form;
        form.FormClosed += (_, _) =>
        {
            _windows.TryRemove(profile.Id, out _);
            AppLog.Write("CONN_WINDOW_CLOSED", profile.Id);
            WindowClosed?.Invoke(profile.Id, form.LastGeometry);
        };
        AppLog.Write("CONN_WINDOW_OPENED", $"{profile.Id} {profile.Host}:{profile.Port}");
        return true;
    }

    /// <summary>断开指定连接（窗口会随之关闭）。</summary>
    public void Disconnect(string id)
    {
        if (_windows.TryGetValue(id, out var form))
        {
            try { form.BeginInvoke(new Action(form.DisconnectAndClose)); }
            catch { /* 窗口正在关闭 */ }
        }
    }

    /// <summary>将指定连接窗口置于前台（TopMost 切换技巧，可越过其它进程的焦点窗口）。</summary>
    public void BringToFront(string id)
    {
        if (_windows.TryGetValue(id, out var form))
        {
            try
            {
                form.BeginInvoke(new Action(() =>
                {
                    form.TopMost = true;
                    form.TopMost = false;
                    form.Activate();
                }));
            }
            catch { /* 窗口正在关闭 */ }
        }
    }

    /// <summary>在连接窗口线程内切换全屏（自动化验收用）。</summary>
    public void ToggleFullscreen(string id)
    {
        if (_windows.TryGetValue(id, out var form))
        {
            try { form.BeginInvoke(new Action(form.ToggleFullscreenForTest)); }
            catch { /* 窗口正在关闭 */ }
        }
    }

    /// <summary>在连接窗口线程内发送 Ctrl+Alt+Del（自动化取证用）。</summary>
    public void SendCtrlAltDel(string id)
    {
        if (_windows.TryGetValue(id, out var form))
        {
            try { form.BeginInvoke(new Action(form.SendCtrlAltDelForTest)); }
            catch { /* 窗口正在关闭 */ }
        }
    }

    /// <summary>在连接窗口线程内执行边缘拖拽自检（诊断用，非诊断模式内部直接返回）。</summary>
    public void ProbeEdgeResize(string id)
    {
        if (_windows.TryGetValue(id, out var form))
        {
            try { form.BeginInvoke(new Action(form.ProbeEdgeResize)); }
            catch { /* 窗口正在关闭 */ }
        }
    }

    /// <summary>
    /// 该连接的远端画面是否已跟上窗口尺寸（自动化取证前轮询用）。窗口已关闭视为「已就绪」，
    /// 让等待方自然结束。跨线程只读一个 bool，最多晚一个轮询周期，不需要加锁。
    /// </summary>
    /// <summary>该连接的缩放校验（S7-D）是否还在跑：跑完前截图会拍到抬档前的旧画面。</summary>
    public bool IsScaleProbeRunning(string id) =>
        _windows.TryGetValue(id, out var form) && !form.IsDisposed && form.IsScaleProbeRunning;

    /// <summary>该连接的拖边自检是否还在跑（S7-M 多步探针）：取证链路据此等待。</summary>
    public bool IsDragProbeRunning(string id) =>
        _windows.TryGetValue(id, out var form) && !form.IsDisposed && form.IsDragProbeRunning;

    public bool IsVisualSettled(string id) =>
        !_windows.TryGetValue(id, out var form) || form.IsDisposed || form.IsVisualSettled;

    public void CloseAll()
    {
        foreach (var (id, _) in _windows.ToArray()) Disconnect(id);
    }
}
