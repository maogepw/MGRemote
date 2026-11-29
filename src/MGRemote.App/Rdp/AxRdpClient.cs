using System.Runtime.InteropServices;
using System.Windows.Forms;
using MGRemote.App.Services;
using MSTSCLib;

namespace MGRemote.App.Rdp;

/// <summary>
/// MsRdpClient9NotSafeForScripting 的 AxHost 承载控件（S3 起使用）。
/// NotSafeForScripting 宿主不会弹"网站正在尝试启动远程连接"安全警告（1Remote 同款控件，
/// CLSID 经反射 MSTSCLib interop 的 MsRdpClient9NotSafeForScriptingClass 确认）。
/// 通过自定义事件 sink（实现 MSTSCLib.IMsTscAxEvents）把 RDP 控件事件转发为 .NET 事件。
/// 方法签名与 interop 中的 IMsTscAxEvents 完全一致（由 tools/check-interop.ps1 反射导出）。
/// </summary>
public sealed class AxRdpClient : AxHost
{
    /// <summary>MsRdpClient9NotSafeForScripting 的 CLSID（注册表 "Microsoft RDP Client Control - version 10"）。</summary>
    // 取证（rk125e）：更高版本的控件不可用 —— "version 12"（1DF7C823-…）CoCreateInstance 报
    // REGDB_E_CLASSNOTREG（未注册），"version 13"（3F859AA3-…）报 CLASS_E_CLASSNOTAVAILABLE，
    // 因此控件版本不是服务端缩放不生效的原因，保持 version 10。
    private const string ClientClsid = "8B918B82-7985-4C24-89DF-C33AD2BBFBCD";

    public AxRdpClient() : base(ClientClsid)
    {
    }

    // ===== 对外转发的 RDP 事件 =====
    public event Action? Connecting;
    public event Action? Connected;
    public event Action? LoginComplete;
    public event Action<int>? Disconnected;
    public event Action<int>? FatalError;
    public event Action<int>? LogonError;
    public event Action<int>? Warning;
    public event Action? AuthenticationWarningDisplayed;
    public event Action? AuthenticationWarningDismissed;

    private RdpEventSink? _sink;
    private System.Runtime.InteropServices.ComTypes.IConnectionPoint? _connectionPoint;
    private int _adviseCookie;
    private System.Windows.Forms.Timer? _adviseTimer;
    // 状态轮询兜底：实测该控件对 Advise 成功的手工 vtable sink 不投递任何 IDispatch::Invoke
    // （Advise 后无任何 vtable 调用，疑似校验 sink 的 ITypeInfo），因此以轮询 Client.Connected
    // 合成 Connected/LoginComplete（带 _connectedFired/_loginFired 去重，事件与轮询双通道安全共存）。
    private System.Windows.Forms.Timer? _pollTimer;
    private bool _connectedFired;
    private bool _loginFired;
    private int _connectedStreak;
    private int _pollAttempts; // 本轮连接的轮询计数（RestartStatusPolling 时清零）
    private int _pollMaxAttempts = 240;

    /// <summary>事件源接口候选 IID：interop 生成的新 IID 优先，失败回退经典 MSTSCLib 类型库 IID。</summary>
    private static readonly Guid[] EventSourceIids =
    [
        new("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), // interop IMsTscAxEvents（反射确认）
        new("8C11EFA3-92C3-11D1-BC1E-00C04FA31489")  // 经典 MSTSCLib 1.0 IMsTscAxEvents
    ];

    /// <summary>创建事件 sink 并接线转发（惰性，仅 AdviseEventSink 调用）。
    /// 注意：不能覆写 CreateSink —— 基类事件接线链依赖其内部状态，覆写后就地激活不完整，
    /// 控件 Connect() 立即返回且不发起连接（round30–34 实测；探针不覆写时连接正常）。</summary>
    private void EnsureSink()
    {
        if (_sink is not null) return;
        var sink = new RdpEventSink();
        sink.EvConnecting += () => Connecting?.Invoke();
        sink.EvConnected += FireConnected;
        sink.EvLoginComplete += FireLoginComplete;
        sink.EvDisconnected += code => Disconnected?.Invoke(code);
        sink.EvFatalError += code => FatalError?.Invoke(code);
        sink.EvLogonError += code => LogonError?.Invoke(code);
        sink.EvWarning += code => Warning?.Invoke(code);
        sink.EvAuthenticationWarningDisplayed += () => AuthenticationWarningDisplayed?.Invoke();
        sink.EvAuthenticationWarningDismissed += () => AuthenticationWarningDismissed?.Invoke();
        _sink = sink;
    }

    /// <summary>把事件 sink 挂到 RDP 控件连接点。
    /// 实测连接点在控件完成就地激活（窗口显示、消息泵运行）后才出现，
    /// 因此先同步尝试一次，失败则用定时器在消息空闲时非阻塞重试（不可用 Sleep 阻塞 UI 线程）。</summary>
    public void AdviseEventSink(int intervalMs = 200, int maxAttempts = 150)
    {
        StartStatusPolling(); // 事件投递不可靠（见字段注释），状态轮询兜底始终启动
        if (_connectionPoint is not null) return;
        EnsureSink();
        if (TryAdviseOnce(logFailure: true)) { OnAdvised(); return; }
        int attempts = 0;
        var timer = _adviseTimer = new System.Windows.Forms.Timer { Interval = intervalMs };
        timer.Tick += (_, _) =>
        {
            attempts++;
            if (TryAdviseOnce(logFailure: attempts == 1 || attempts >= maxAttempts))
            {
                timer.Stop();
                OnAdvised();
            }
            else if (attempts >= maxAttempts)
            {
                timer.Stop();
                AppLog.Write("RDP_SINK_ADVICE_FAIL", $"gave up after {maxAttempts + 1} attempts");
            }
        };
        timer.Start();
    }

    /// <summary>挂接成功后的补偿：若连接已建立（错过了事件），合成 LoginComplete。</summary>
    private void OnAdvised()
    {
        try
        {
            // Connected: 0=未连接 1=已连接 2=正在连接。仅 1 才算登录完成。
            if (Client.Connected == 1)
            {
                AppLog.Write("RDP_SINK_LATE_COMPENSATE", "connected");
                FireConnected();
                FireLoginComplete();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_SINK_COMPENSATE_FAIL", ex.Message);
        }
    }

    private void FireConnected()
    {
        if (_connectedFired) return;
        _connectedFired = true;
        Connected?.Invoke();
    }

    private void FireLoginComplete()
    {
        if (_loginFired) return;
        _loginFired = true;
        _pollTimer?.Stop();
        LoginComplete?.Invoke();
    }

    /// <summary>轮询 Client.Connected：连续两次（约 1 秒）为 1（已连接）视为登录完成，合成 Connected+LoginComplete。
    /// 预填凭据的自动登录场景下，Connected 稳定为 1 即登录 UI 已完成（无交互提示）。</summary>
    private void StartStatusPolling(int intervalMs = 500, int maxAttempts = 240)
    {
        if (_pollTimer is not null) return;
        _pollMaxAttempts = maxAttempts;
        var timer = _pollTimer = new System.Windows.Forms.Timer { Interval = intervalMs };
        timer.Tick += (_, _) =>
        {
            if (_loginFired || ++_pollAttempts > _pollMaxAttempts) { timer.Stop(); return; }
            short state;
            try { state = Client.Connected; }
            catch { return; } // 控件尚未就绪（OCx 未创建）
            if (state == 1) // Connected: 0=未连接 1=已连接 2=正在连接（round43 实测 2 时画面尚未渲染）
            {
                if (++_connectedStreak >= 2)
                {
                    timer.Stop();
                    AppLog.Write("RDP_POLL_SYNTHESIZE", "connected+loginComplete");
                    FireConnected();
                    FireLoginComplete();
                }
            }
            else
            {
                _connectedStreak = 0;
            }
        };
        timer.Start();
    }

    /// <summary>
    /// 为一次新的连接重新启用状态合成。同一个控件断开后再次 Connect 时（按新窗口尺寸重连、
    /// 手动重新连接），上一轮的 _connectedFired/_loginFired 与轮询预算会让新会话的
    /// Connected/LoginComplete 永远不再合成，上层就再也等不到「已连接」——
    /// 所以每次发起连接前都要调用本方法（RdpSession.Connect）。
    /// </summary>
    public void RestartStatusPolling()
    {
        _connectedFired = false;
        _loginFired = false;
        _connectedStreak = 0;
        _pollAttempts = 0;
        if (_pollTimer is null) { StartStatusPolling(); return; }
        _pollTimer.Start();
    }

    private bool TryAdviseOnce(bool logFailure)
    {
        // 实测该控件 FindConnectionPoint 对已存在的连接点仍返回 0x80040202，
        // 因此用 EnumConnectionPoints 收集全部连接点：优先尝试事件接口 IID，
        // 失败再尝试其余连接点（控件可能通过 dispOnly 事件源投递同一组事件）。
        // Advise 直接传 sink 对象（由封送器提供 CCW 的 IUnknown）。
        var preferred = new List<(System.Runtime.InteropServices.ComTypes.IConnectionPoint Cp, Guid Iid)>();
        var others = new List<(System.Runtime.InteropServices.ComTypes.IConnectionPoint Cp, Guid Iid)>();
        try
        {
            var container = (System.Runtime.InteropServices.ComTypes.IConnectionPointContainer)Client;
            container.EnumConnectionPoints(out var pen);
            if (pen is not null)
            {
                try
                {
                    pen.Reset();
                    var arr = new System.Runtime.InteropServices.ComTypes.IConnectionPoint[8];
                    while (pen.Next(1, arr, IntPtr.Zero) == 0 && arr[0] is not null)
                    {
                        var cp = arr[0];
                        arr[0] = null!;
                        cp.GetConnectionInterface(out Guid iidp);
                        bool match = false;
                        foreach (var want in EventSourceIids)
                        {
                            if (iidp == want) { match = true; break; }
                        }
                        (match ? preferred : others).Add((cp, iidp));
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(pen);
                }
            }
        }
        catch (Exception ex)
        {
            if (logFailure) AppLog.Write("RDP_SINK_ADVICE_FAIL", $"stage=enum {ex.Message}");
        }

        // 把手工 vtable sink 指针包成 RCW：Advise(object) 的封送器会把底层 IUnknown 指针原样传入，
        // COM 侧对该指针 QI(IDispatch) 将命中 vtable 的 QueryInterface 实现。
        object sinkObj = Marshal.GetObjectForIUnknown(_sink!.ComPointer);
        try
        {
            foreach (var (cp, iid) in preferred.Concat(others))
            {
                if (logFailure) AppLog.Write("RDP_CP_TRY", $"iid={iid:N}");
                try
                {
                    cp.Advise(sinkObj, out _adviseCookie); // 失败抛 COMException（0x80040202 等）
                    _connectionPoint = cp;
                    AppLog.Write("RDP_SINK_ADVICE_OK", $"iid={iid} cookie={_adviseCookie}");
                    foreach (var (other, _) in preferred.Concat(others))
                    {
                        if (!ReferenceEquals(other, cp)) Marshal.ReleaseComObject(other);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    if (logFailure) AppLog.Write("RDP_CP_ADVISE_FAIL", $"iid={iid:N} {ex.Message}");
                }
            }
            if (logFailure) AppLog.Write("RDP_SINK_ADVICE_FAIL", "all connection points rejected");
        }
        finally
        {
            // 挂接成功后 COM 侧已自行 AddRef；释放 CLR 侧对 RCW 的引用
            Marshal.ReleaseComObject(sinkObj);
            if (_connectionPoint is null)
            {
                foreach (var (cp, _) in preferred.Concat(others)) Marshal.ReleaseComObject(cp);
            }
        }
        return false;
    }

    protected override void DetachSink()
    {
        try
        {
            _adviseTimer?.Stop();
            _adviseTimer?.Dispose();
            _adviseTimer = null;
            _pollTimer?.Stop();
            _pollTimer?.Dispose();
            _pollTimer = null;
            if (_connectionPoint != null && _adviseCookie != 0)
            {
                _connectionPoint.Unadvise(_adviseCookie);
                Marshal.ReleaseComObject(_connectionPoint);
                _connectionPoint = null;
                _adviseCookie = 0;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_SINK_UNADVISE_FAIL", ex.Message);
        }
        _sink?.Dispose();
        _sink = null;
        base.DetachSink();
    }

    /// <summary>底层 RDP 控件实例（version 9 接口，含 AdvancedSettings7 等全部所需成员）。</summary>
    public IMsRdpClient9 Client => (IMsRdpClient9)GetOcx();

    /// <summary>
    /// 把安全注意序列（SAS）发送到远端。菜单项仍写「Ctrl+Alt+Del」，实际发送的是 Ctrl+Alt+End：
    /// 微软明确说明 Ctrl+Alt+Del 永远不会被重定向到远端（它是本地 SAS），官方等价写法就是
    /// Ctrl+Alt+End —— AdvancedSettings.HotKeyCtrlAltDel 定义的就是「与 Ctrl+Alt 组合成 SAS 的虚拟键」，
    /// 默认值即 VK_END。也就是说 SAS 由控件在**真实按键**上做的热键替换产生，
    /// 所以这里用 keybd_event 注入 Ctrl+Alt+End（与用户手按完全同一条通路）。
    /// </summary>
    /// <remarks>
    /// 实测（round98，用户测试机）：注入后远端出现 SAS 画面（锁定 / 注销 / 更改密码 / 任务管理器），
    /// RDP 画面区域 94.7% 的采样点发生变化；同一轮里不按键的两个对照帧之间 0 变化，
    /// 证明这个差异只由这次按键产生。对照通路 IMsRdpClientNonScriptable::SendKeys 也试过：
    /// 调用成功（S_OK，焦点已确认在控件上）且按键确实到达远端（它能取消已经出现的 SAS 画面），
    /// 但 Ctrl+Alt+End 与 Ctrl+Alt+Delete 都不会触发 SAS —— 与文档一致：SendKeys 的按键是
    /// 「原子地直投到远端会话」，不经过控件本地的热键替换。
    /// 反射/dynamic/IDispatch 也不可用：GetOcx() 返回裸 __ComObject，其 IDispatch 只暴露默认接口
    /// IMsRdpClient9 的成员，而类型库里根本没有 SendAltCtrlDel（实测 DISP_E_UNKNOWNNAME）。
    /// </remarks>
    public void SendAltCtrlDel()
    {
        // 控件没有焦点时按键不会进入远端输入管线（微软文档：按键按真实键盘输入处理）。
        try
        {
            FindForm()?.Activate();
            Focus();
        }
        catch { /* 窗口正在关闭 */ }

        // 扫描码取左 Ctrl / 左 Alt；End 属扩展键（0xE0 0x4F）。
        keybd_event(VK_CONTROL, 0x1D, 0, UIntPtr.Zero);
        keybd_event(VK_MENU, 0x38, 0, UIntPtr.Zero);
        keybd_event(VK_END, 0x4F, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        keybd_event(VK_END, 0x4F, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_MENU, 0x38, KEYEVENTF_KEYUP, UIntPtr.Zero);
        keybd_event(VK_CONTROL, 0x1D, KEYEVENTF_KEYUP, UIntPtr.Zero);
        var form = FindForm();
        AppLog.Write("RDP_SEND_CAD", $"end via keybd_event focus={Focused}/{ContainsFocus} formFocus={form?.ContainsFocus}");
    }

    private const int VK_CONTROL = 0x11, VK_MENU = 0x12, VK_END = 0x23;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

}

/// <summary>事件 sink：手写原生 vtable 的 IDispatch COM 对象（不依赖 CLR 的 CCW——
/// 实测 .NET 8 的 CCW 无论普通类还是显式实现接口，QI(IDispatch) 均为 E_NOINTERFACE，
/// 官方 WinForms 在 .NET 8 中同样为 WebBrowser 手写原生 vtable EventSink）。
/// 对象指针即 vtable 指针，槽位：0..6 = QI/AddRef/Release/GetTypeInfoCount/GetTypeInfo/GetIDsOfNames/Invoke，
/// 槽 7 = 实例的 GCHandle（静态处理器由此还原实例）。
/// 事件按 dispid 分发：IMsTscAxEvents 为 dual 接口，dispid = 16 + 方法声明顺序。</summary>
internal sealed class RdpEventSink : IDisposable
{
    private const int VtableSlots = 8;
    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IDispatch = new("00020400-0000-0000-C000-000000000046");
    // dispOnly 事件源的接口 IID（_DMsTscAxEvents dispinterface）。
    // 实测连接点 Advise 时会对 sink QI 其事件接口 IID，只答 IDispatch 会被拒（0x80040202）；
    // dispOnly 源接受后全部事件经 IDispatch::Invoke 投递，与手工 vtable 兼容。
    // typed 源（IMsTscAxEvents dual 接口）经 vtable 槽 7+ 直接调用事件方法，
    // 与手工 sink 的 7 槽布局不兼容，故不认领其 IID，让 typed Advise 自然失败后回退 dispOnly。
    private static readonly Guid IID_DMsTscAxEvents = new("9BFBBC02-EFF1-101A-84ED-00AA00341D07");

    private readonly IntPtr _block;      // 分配基址：[0]=vptr 字段，[8..]=vtable 槽
    private readonly IntPtr _vtable;     // _block + IntPtr.Size
    private readonly GCHandle _handle;
    private readonly Delegate[] _delegates;
    private int _refCount = 1;

    /// <summary>传给 IConnectionPoint.Advise 的 COM 对象指针（首字段为 vtable 指针）。</summary>
    public IntPtr ComPointer => _block;

    // 所有参数用原始指针/ blittable 类型：非 blittable 参数（uint/ushort）的默认封送会改变
    // 原生栈/寄存器布局导致调用方-被调方错位（实测 fail-fast 崩溃）。
    private delegate int QueryInterfaceFunc(IntPtr thisPtr, IntPtr riid, IntPtr ppvObject);
    private delegate IntPtr AddRefFunc(IntPtr thisPtr);
    private delegate IntPtr ReleaseFunc(IntPtr thisPtr);
    private delegate int GetTypeInfoCountFunc(IntPtr thisPtr, IntPtr pCount);
    private delegate int GetTypeInfoFunc(IntPtr thisPtr, IntPtr index, IntPtr lcid, IntPtr ppTInfo);
    private delegate int GetIDsOfNamesFunc(IntPtr thisPtr, IntPtr riid, IntPtr names, IntPtr count, IntPtr lcid, IntPtr dispIds);
    private delegate int InvokeFunc(IntPtr thisPtr, IntPtr dispId, IntPtr riid, IntPtr lcid, IntPtr flags, IntPtr dispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr pArgErr);

    public RdpEventSink()
    {
        // COM 对象内存布局：对象指针指向 vptr 字段，vptr 字段指向 vtable 数组。
        _block = Marshal.AllocHGlobal((1 + VtableSlots) * IntPtr.Size);
        _vtable = _block + IntPtr.Size;
        ZeroMemory(_block, (1 + VtableSlots) * IntPtr.Size);
        Marshal.WriteIntPtr(_block, _vtable);
        _handle = GCHandle.Alloc(this);
        Marshal.WriteIntPtr(_vtable, 7 * IntPtr.Size, GCHandle.ToIntPtr(_handle));
        _delegates =
        [
            new QueryInterfaceFunc(DoQueryInterface),
            new AddRefFunc(DoAddRef),
            new ReleaseFunc(DoRelease),
            new GetTypeInfoCountFunc(DoGetTypeInfoCount),
            new GetTypeInfoFunc(DoGetTypeInfo),
            new GetIDsOfNamesFunc(DoGetIDsOfNames),
            new InvokeFunc(DoInvoke)
        ];
        for (int i = 0; i < _delegates.Length; i++)
        {
            Marshal.WriteIntPtr(_vtable, i * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(_delegates[i]));
        }
    }

    public void Dispose()
    {
        if (_handle.IsAllocated) _handle.Free();
        Marshal.FreeHGlobal(_block);
    }

    private static void ZeroMemory(IntPtr p, int bytes)
    {
        for (int i = 0; i < bytes; i++) Marshal.WriteByte(p, i, 0);
    }

    private static RdpEventSink? GetInstance(IntPtr thisPtr)
    {
        if (thisPtr == IntPtr.Zero) return null;
        IntPtr vtable = Marshal.ReadIntPtr(thisPtr); // vptr 字段
        if (vtable == IntPtr.Zero) return null;
        IntPtr handle = Marshal.ReadIntPtr(vtable, 7 * IntPtr.Size);
        return GCHandle.FromIntPtr(handle).Target as RdpEventSink;
    }

    private static int DoQueryInterface(IntPtr thisPtr, IntPtr riid, IntPtr ppvObject)
    {
        var sink = GetInstance(thisPtr);
        if (sink is null || riid == IntPtr.Zero || ppvObject == IntPtr.Zero) return unchecked((int)0x80004001); // E_POINTER
        Guid iid = Marshal.PtrToStructure<Guid>(riid);
        if (iid == IID_IUnknown || iid == IID_IDispatch || iid == IID_DMsTscAxEvents)
        {
            Marshal.WriteIntPtr(ppvObject, thisPtr);
            sink._refCount++;
            return 0; // S_OK：dispOnly 事件源仅要求 QI 命中 + IDispatch::Invoke
        }
        Marshal.WriteIntPtr(ppvObject, IntPtr.Zero);
        return unchecked((int)0x80004002); // E_NOINTERFACE
    }

    // 原生 AddRef/Release 返回 ULONG，但 x64 调用方只读 eax，返回 IntPtr（低 32 位有效）即可。
    private static IntPtr DoAddRef(IntPtr thisPtr)
    {
        var sink = GetInstance(thisPtr);
        return sink is null ? IntPtr.Zero : (IntPtr)(long)++sink._refCount;
    }

    private static IntPtr DoRelease(IntPtr thisPtr)
    {
        var sink = GetInstance(thisPtr);
        return sink is null ? IntPtr.Zero : (IntPtr)(long)Math.Max(0, --sink._refCount);
    }

    private static int DoGetTypeInfoCount(IntPtr thisPtr, IntPtr pCount)
    {
        if (pCount == IntPtr.Zero) return unchecked((int)0x80004001);
        Marshal.WriteInt32(pCount, 0);
        return 0; // S_OK：不提供类型信息
    }

    private static int DoGetTypeInfo(IntPtr thisPtr, IntPtr index, IntPtr lcid, IntPtr ppTInfo)
    {
        if (ppTInfo != IntPtr.Zero) Marshal.WriteIntPtr(ppTInfo, IntPtr.Zero);
        return unchecked((int)0x8002801B); // TYPE_E_UNKNOWNINTERFACE
    }

    private static int DoGetIDsOfNames(IntPtr thisPtr, IntPtr riid, IntPtr names, IntPtr count, IntPtr lcid, IntPtr dispIds)
    {
        int n = count.ToInt32(); // x64 32 位参数仅低 32 位有效
        for (int i = 0; i < n && dispIds != IntPtr.Zero; i++)
        {
            Marshal.WriteInt32(dispIds, i * 4, -1); // DISPID_UNKNOWN
        }
        return 0; // S_OK
    }

    private static int DoInvoke(IntPtr thisPtr, IntPtr dispId, IntPtr riid, IntPtr lcid, IntPtr flags, IntPtr dispParams, IntPtr pVarResult, IntPtr pExcepInfo, IntPtr pArgErr)
    {
        int dispid = dispId.ToInt32(); // x64 32 位参数仅低 32 位有效
        if (pArgErr != IntPtr.Zero) Marshal.WriteInt32(pArgErr, 0);
        var sink = GetInstance(thisPtr);
        if (sink is null) return unchecked((int)0x80004001);
        try
        {
            sink.Dispatch(dispid, dispParams);
        }
        catch (Exception ex)
        {
            AppLog.Write("RDP_EVT_INVOKE_FAIL", $"dispid={dispid} {ex.Message}");
        }
        return 0; // S_OK
    }

        public event Action? EvConnecting;
        public event Action? EvConnected;
        public event Action? EvLoginComplete;
        public event Action<int>? EvDisconnected;
        public event Action<int>? EvFatalError;
        public event Action<int>? EvLogonError;
        public event Action<int>? EvWarning;
        public event Action? EvAuthenticationWarningDisplayed;
        public event Action? EvAuthenticationWarningDismissed;

        private static readonly HashSet<int> s_unhandledDispids = [];

        private void Dispatch(int dispid, IntPtr dispParams)
        {
            switch (dispid - 16) // idx = IMsTscAxEvents 方法声明顺序
            {
                case 0: EvConnecting?.Invoke(); break; // OnConnecting
                case 1: EvConnected?.Invoke(); break; // OnConnected
                case 2: EvLoginComplete?.Invoke(); break; // OnLoginComplete
                case 3: EvDisconnected?.Invoke(ReadIntArg(dispParams, 0)); break; // OnDisconnected(discReason)
                case 9: EvFatalError?.Invoke(ReadIntArg(dispParams, 0)); break; // OnFatalError(errorCode)
                case 10: EvWarning?.Invoke(ReadIntArg(dispParams, 0)); break; // OnWarning(warningCode)
                case 14: WriteBoolArg(dispParams, 0, true); break; // OnConfirmClose: 允许关闭
                case 16: WriteIntArg(dispParams, 2, 0); break; // OnAutoReconnecting: 继续自动重连
                case 17: EvAuthenticationWarningDisplayed?.Invoke(); break;
                case 18: EvAuthenticationWarningDismissed?.Invoke(); break;
                case 22: EvLogonError?.Invoke(ReadIntArg(dispParams, 0)); break; // OnLogonError(lError)
                default:
                    // 其余事件暂不消费；每个未知 dispid 只记录一次，便于验证 dispid 映射假设
                    if (s_unhandledDispids.Add(dispid))
                    {
                        AppLog.Write("RDP_EVT_DISPID_UNHANDLED",
                            $"dispid={dispid} idx={dispid - 16} args={CountArgs(dispParams)}");
                    }
                    break;
            }
        }

        // DISPPARAMS { VARIANTARG* rgvarg; DISPID* rgdispidNamedArgs; UINT cArgs; UINT cNamedArgs; }
        // rgvarg 按逆序存放；VARIANT 在 x64 上大小 24、数据偏移 8。
        private const int VariantSize = 24;
        private const int VariantDataOffset = 8;

        private static int CountArgs(IntPtr dispParams)
            => dispParams == IntPtr.Zero ? 0 : Marshal.ReadInt32(dispParams, 16) - Marshal.ReadInt32(dispParams, 20);

        /// <summary>取第 index 个位置参数（正序）的 VARIANT 指针。</summary>
        private static IntPtr ArgVariant(IntPtr dispParams, int index)
        {
            int pos = CountArgs(dispParams);
            if (dispParams == IntPtr.Zero || index < 0 || index >= pos) return IntPtr.Zero;
            IntPtr rgvarg = Marshal.ReadIntPtr(dispParams, 0);
            return IntPtr.Add(rgvarg, VariantSize * (pos - 1 - index)); // 逆序
        }

        private static int ReadIntArg(IntPtr dispParams, int index)
        {
            IntPtr pvar = ArgVariant(dispParams, index);
            if (pvar == IntPtr.Zero) return 0;
            ushort vt = (ushort)Marshal.ReadInt16(pvar, 0);
            IntPtr data = IntPtr.Add(pvar, VariantDataOffset);
            if ((vt & 0x4000) != 0) data = Marshal.ReadIntPtr(data); // VT_BYREF
            return vt switch
            {
                2 => Marshal.ReadInt16(data), // VT_I2
                3 => Marshal.ReadInt32(data), // VT_I4
                19 => (int)(uint)Marshal.ReadInt32(data), // VT_UI4
                0x4002 => Marshal.ReadInt16(data),
                0x4003 => Marshal.ReadInt32(data),
                0x4013 => (int)(uint)Marshal.ReadInt32(data),
                _ => 0
            };
        }

        private static void WriteBoolArg(IntPtr dispParams, int index, bool value)
        {
            IntPtr pvar = ArgVariant(dispParams, index);
            if (pvar == IntPtr.Zero) return;
            ushort vt = (ushort)Marshal.ReadInt16(pvar, 0);
            IntPtr data = IntPtr.Add(pvar, VariantDataOffset);
            if ((vt & 0x4000) != 0) data = Marshal.ReadIntPtr(data);
            Marshal.WriteInt16(data, value ? unchecked((short)0xFFFF) : (short)0); // VARIANT_BOOL
        }

        private static void WriteIntArg(IntPtr dispParams, int index, int value)
        {
            IntPtr pvar = ArgVariant(dispParams, index);
            if (pvar == IntPtr.Zero) return;
            ushort vt = (ushort)Marshal.ReadInt16(pvar, 0);
            IntPtr data = IntPtr.Add(pvar, VariantDataOffset);
            if ((vt & 0x4000) != 0) data = Marshal.ReadIntPtr(data);
            Marshal.WriteInt32(data, value);
        }
}
