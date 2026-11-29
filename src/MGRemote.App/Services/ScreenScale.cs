using System.Runtime.InteropServices;
using MGRemote.Core.Models;

namespace MGRemote.App.Services;

/// <summary>
/// 本机主屏的显示缩放比（百分比）。1Remote 同款做法：卡片上的缩放比默认「跟随本机」，
/// 连接前探测一次使用者电脑的缩放（144DPI → 150%），跟着换电脑/换显示器自动变，用户不用去选。
/// 只用主屏：远端会话的「元素缩放」表达的是「我这个屏幕看着多大」，多屏时按主屏取档最符合直觉。
/// </summary>
public static class ScreenScale
{
    private static int? _percent;

    /// <summary>本机主屏缩放百分比（100–500）。探测失败按 100%（不放大，绝不把脏值协商出去）。</summary>
    public static int SystemPercent => _percent ??= Detect();

    /// <summary>只用于测试/诊断：丢掉缓存重新探测一次。</summary>
    public static int Redetect() { _percent = null; return SystemPercent; }

    private static int Detect()
    {
        uint dpi = 0;
        try
        {
            var screen = System.Windows.Forms.Screen.PrimaryScreen;
            if (screen is not null)
            {
                var b = screen.Bounds;
                // PerMonitorV2 进程里 WinForms 坐标就是物理像素，MonitorFromPoint 直接按屏幕坐标取
                nint hmon = MonitorFromPoint(new POINT { X = b.Left + b.Width / 2, Y = b.Top + b.Height / 2 }, MonitorDefaultToNearest);
                if (hmon != 0 && GetDpiForMonitor(hmon, MdtEffectiveDpi, out uint dx, out _) == 0 && dx > 0)
                    dpi = dx;
            }
        }
        catch (Exception ex) { AppLog.Write("SCREEN_SCALE_MONITOR_FAIL", ex.Message); }

        if (dpi == 0)
        {
            // 兜底：GDI 的 LOGPIXELSX（系统 DPI，多屏不同 DPI 时给的是登录时的系统值，够用）
            nint dc = GetDC(0);
            if (dc != 0)
            {
                int log = GetDeviceCaps(dc, LogPixelsX);
                ReleaseDC(0, dc);
                if (log > 0) dpi = (uint)log;
            }
        }

        int percent = dpi > 0 ? (int)Math.Round(dpi * 100.0 / 96.0) : 100;
        percent = ScalePlanner.ClampPercent(percent);
        AppLog.Write("SCREEN_SCALE", $"dpi={dpi} percent={percent}%");
        return percent;
    }

    private const int MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;
    private const int LogPixelsX = 88;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("Shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern int GetDeviceCaps(nint hdc, int index);
}
