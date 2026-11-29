using System.Drawing;
using System.Drawing.Imaging;

namespace MGRemote.App.Services;

/// <summary>全屏截图（smoke 验收取证用）。</summary>
public static class ScreenCapture
{
    public static void ToFile(string path)
    {
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);

        var bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
        using var bmp = new Bitmap(bounds.Width, bounds.Height);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
        }
        bmp.Save(path, ImageFormat.Png);
    }
}
