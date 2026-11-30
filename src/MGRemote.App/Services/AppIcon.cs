using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using Drawing = System.Drawing;
using WpfApp = System.Windows.Application;

namespace MGRemote.App.Services;

/// <summary>
/// 应用图标单一入口：exe 的 Win32 图标由 csproj 的 &lt;ApplicationIcon&gt; 打进 PE 资源，
/// 运行期的 WPF 窗口 / WinForms 连接窗口 / 托盘图标统一从这里取 Assets/MGRemote.ico，
/// 免得多处各画一份（旧代码是 32x32 用 GDI+ 现画一个蓝底 M，跟 exe 图标对不上）。
/// </summary>
public static class AppIcon
{
    private const string IcoPack = "pack://application:,,,/Assets/MGRemote.ico";
    private const string PngPack = "pack://application:,,,/Assets/MGRemote.png";

    private static Drawing.Icon? _icon;
    private static BitmapSource? _png;

    /// <summary>WinForms 侧（连接窗口 Form.Icon、NotifyIcon）。惰性加载并缓存。</summary>
    public static Drawing.Icon WinForms
    {
        get
        {
            if (_icon is not null) return _icon;
            var info = WpfApp.GetResourceStream(new Uri(IcoPack));
            // ico 流必须交给 Icon 托管生命周期：Clone 一份再关流，否则 Form 用完句柄就悬空。
            using var raw = new Drawing.Icon(info!.Stream);
            _icon = (Drawing.Icon)raw.Clone();
            return _icon;
        }
    }

    /// <summary>
    /// 取 ico 里的指定尺寸帧（按需缩放）：连接窗口标签条这类 WinForms 控件要的是
    /// 位图而不是 Icon 对象。ico 我们本来就按 16/20/24/32 分别做了「小裁切」帧，
    /// 所以这里交给 Icon(size) 去挑最合适的一帧，比自己缩放 PNG 更清晰。
    /// </summary>
    public static Drawing.Bitmap Small(int size)
    {
        var info = WpfApp.GetResourceStream(new Uri(IcoPack));
        using var stream = info!.Stream;
        using var scaled = new Drawing.Icon(stream, size, size);
        return scaled.ToBitmap();
    }

    /// <summary>WPF 侧（Window.Icon、标题栏小图标）。</summary>
    public static BitmapSource Png
    {
        get
        {
            if (_png is not null) return _png;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.UriSource = new Uri(PngPack);
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.EndInit();
            bmp.Freeze();
            _png = bmp;
            return _png;
        }
    }

    /// <summary>WPF 窗口图标：优先用 ico 里的 32px 帧（任务栏/Alt+Tab 走系统取帧，比 png 缩放清晰）。</summary>
    public static BitmapSource WindowIcon
    {
        get
        {
            try
            {
                var info = WpfApp.GetResourceStream(new Uri(IcoPack));
                using var stream = info!.Stream;
                var dec = new IconBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapFrame best = dec.Frames[0];
                foreach (var f in dec.Frames)
                    if (f.PixelWidth >= 32 && f.PixelWidth < best.PixelWidth) best = f;
                best.Freeze();
                return best;
            }
            catch (Exception)
            {
                // 资源缺失时退回 png，不让图标问题挡住启动。
                return Png;
            }
        }
    }
}
