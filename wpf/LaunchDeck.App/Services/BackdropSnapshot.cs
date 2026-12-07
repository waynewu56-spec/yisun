using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace LaunchDeck.Services;

/// <summary>
/// v2.0（Flare 对标 T2-B）：桌面快照模糊底。
///
/// 为什么需要它：DWM 系统亚克力的模糊半径是固定的、还带一层噪点纹理，
/// 而且首帧合成时机不可控（BUG-082 首开灰底）。改用"唤起前抓一张桌面 → 自己模糊 → 当静态底图"，
/// 半径完全可控、运行时零开销、也不依赖 DWM 时序。
///
/// 成本控制：模糊在 1/4 缩略图上做（720×480），再由 GPU（Image 的 HighQuality）放大到全屏；
/// 全流程约 140ms，放在 Show 之前的路径里基本察觉不到。
///
/// v2.0.2 三处修正（见 V20-MOTION-REPORT.md）：
///   ① 按**物理像素**抓屏（原来用 DIP，高分屏下等于先丢掉 3/4 的像素再放大）；
///   ② 半径按**屏宽归一**（sigma ≈ 1.8%），换分辨率观感一致；
///   ③ 模糊后补一道极轻的色阶塑形 —— "看得清轮廓"靠的是明暗差，不是半径大小。
/// </summary>
internal static class BackdropSnapshot
{
    /// <summary>最近一次生成的底图平均亮度（0~255）。亮底要压得更实，否则白字糊在背景里。</summary>
    public static double LastMeanLuma { get; private set; } = 128;
    /// <summary>
    /// 抓当前桌面并返回已模糊的底图（1/4 尺寸，由 GPU 放大）；失败返回 null（调用方回退 DWM 档）。
    ///
    /// blurRadius = 0（默认）表示按屏宽自动取半径：用户对着 Flare 的原话是
    /// "基本背景是模糊的，但是能看清楚基本的轮廓"—— 半径是相对量，必须随分辨率缩放。
    /// </summary>
    public static BitmapSource? Capture(int downscale = 4, int blurRadius = 0, int passes = 3, bool shape = true,
        MonitorInfo? monitor = null)
    {
        using var raw = CaptureRaw(monitor);
        if (raw is null) return null;
        return Finish(raw, downscale, blurRadius, passes, shape);
    }

    /// <summary>
    /// 抓一张**原始**桌面（物理像素）。失败返回 null。
    ///
    /// 用 GetSystemMetrics 而不是 SystemParameters：后者是 DIP，在 125%/150% 缩放下
    /// 会比真实像素小一圈，CopyFromScreen 按 DIP 抓出来的图再放大回去就是"糊上加糊"。
    ///
    /// v3.0.0（需求① FR-M06）：传 <paramref name="monitor"/> 时只抓**那一块屏**的矩形。
    /// 不传则保持老行为（整个虚拟桌面），单屏下两者完全等价。
    /// </summary>
    public static System.Drawing.Bitmap? CaptureRaw(MonitorInfo? monitor = null)
    {
        try
        {
            int vx, vy, vw, vh;
            if (monitor is { } m)
            {
                vx = m.X;
                vy = m.Y;
                vw = m.Width;
                vh = m.Height;
            }
            else
            {
                vx = Interop.NativeMethods.GetSystemMetrics(76);   // SM_XVIRTUALSCREEN
                vy = Interop.NativeMethods.GetSystemMetrics(77);   // SM_YVIRTUALSCREEN
                vw = Interop.NativeMethods.GetSystemMetrics(78);   // SM_CXVIRTUALSCREEN
                vh = Interop.NativeMethods.GetSystemMetrics(79);   // SM_CYVIRTUALSCREEN
            }
            if (vw <= 0 || vh <= 0)                        // 远程桌面/异常会话兜底
            {
                vx = (int)SystemParameters.VirtualScreenLeft;
                vy = (int)SystemParameters.VirtualScreenTop;
                vw = Math.Max(1, (int)SystemParameters.VirtualScreenWidth);
                vh = Math.Max(1, (int)SystemParameters.VirtualScreenHeight);
            }

            var full = new System.Drawing.Bitmap(vw, vh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(full))
            {
                g.CopyFromScreen(vx, vy, 0, 0, new System.Drawing.Size(vw, vh),
                    System.Drawing.CopyPixelOperation.SourceCopy);
            }
            return full;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>等效 sigma ≈ 屏宽 1.8%：1440 宽 → 26px，2880 宽 → 52px，4K → 69px。
    /// 之前是硬编码像素半径，同一套参数在 4K 屏上等于把模糊砍掉一半，观感随分辨率漂移。</summary>
    internal static int AutoRadius(int screenWidth, int downscale)
    {
        var sigma = screenWidth * 0.018 / Math.Max(1, downscale);
        var r = (int)Math.Round((-1 + Math.Sqrt(1 + 4 * sigma * sigma)) / 2);
        return Math.Clamp(r, 2, 24);
    }

    /// <summary>把一张原始桌面处理成模糊底：1/4 缩略 → 盒式模糊 → 色阶塑形。
    /// blurRadius &lt;= 0 表示按屏幕宽度自动取值。</summary>
    internal static BitmapSource? Finish(System.Drawing.Bitmap full, int downscale, int blurRadius,
        int passes, bool shape, bool upscaleToScreen = false)
    {
        try
        {
            var vw = full.Width;
            var vh = full.Height;

            var sw = Math.Max(16, vw / Math.Max(1, downscale));
            var sh = Math.Max(16, vh / Math.Max(1, downscale));
            using var small = new System.Drawing.Bitmap(sw, sh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(small))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(full, new System.Drawing.Rectangle(0, 0, sw, sh));
            }

            var r = blurRadius > 0 ? blurRadius : AutoRadius(vw, downscale);
            BlurInPlace(small, r, Math.Max(1, passes));
            if (shape) LastMeanLuma = ShapeInPlace(small);

            // v2.0.2：默认交回 1/4 缩略图，让 GPU（Image 的 HighQuality = Fant）放大。
            // 原来在 C# 里双三次放大回全屏、再对 550 万像素补一遍 r=2 柔化，
            // 单这一趟就要 1.5s（实测），而 GPU 放大是免费的、观感上还更均匀。
            if (!upscaleToScreen) return ToBitmapSource(small);

            using var big = new System.Drawing.Bitmap(vw, vh, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (var g = System.Drawing.Graphics.FromImage(big))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(small, new System.Drawing.Rectangle(0, 0, vw, vh));
            }
            BlurInPlace(big, 2, 1);
            return ToBitmapSource(big);
        }
        catch
        {
            return null;
        }
    }

    internal static BitmapSource ToBitmapSource(System.Drawing.Bitmap bmp)
    {
        var w = bmp.Width;
        var h = bmp.Height;
        var stride = w * 4;
        var buf = new byte[stride * h];
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
            ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            for (var y = 0; y < h; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), buf, y * stride, stride);
        }
        finally
        {
            bmp.UnlockBits(data);
        }

        var wb = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        wb.WritePixels(new Int32Rect(0, 0, w, h), buf, stride, 0);
        wb.Freeze();
        return wb;
    }

    /// <summary>三次盒式模糊 ≈ 高斯：先水平后垂直各 3 遍，成本只有 6 次线性扫描</summary>
    internal static void BlurInPlace(System.Drawing.Bitmap bmp, int radius, int passes)
    {
        if (radius <= 0 || passes <= 0) return;
        var w = bmp.Width;
        var h = bmp.Height;
        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
            ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var len = stride * h;
            var cur = new byte[len];
            var tmp = new byte[len];
            Marshal.Copy(data.Scan0, cur, 0, len);

            for (var p = 0; p < passes; p++)
            {
                BoxHorizontal(cur, tmp, w, h, stride, radius);
                BoxVertical(tmp, cur, w, h, stride, radius);
            }

            Marshal.Copy(cur, 0, data.Scan0, len);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    /// <summary>
    /// v2.0.2：模糊之后的"色阶塑形"。大半径模糊会把画面压成一片同亮的糊团，
    /// 用户对照 Flare 的原话是"能看清基本的轮廓"——轮廓靠的是明暗差，不是模糊半径。
    /// 这里在缩略图上做一次极轻的对比/饱和提升 + 一点点提亮，把城市灯光、建筑分隔重新拉开。
    /// 幅度刻意保守（对比 1.08 / 饱和 1.10 / 提亮 4），再猛就会变成"加了滤镜的插画"。
    /// </summary>
    internal static double ShapeInPlace(System.Drawing.Bitmap bmp, double contrast = 1.08,
        double saturation = 1.10, int lift = 4)
    {
        var w = bmp.Width;
        var h = bmp.Height;

        // 对比 + 提亮 是纯 256 项映射，先做成 LUT；逐像素就只剩一次饱和插值 + 三次查表。
        // （不用 LUT 时 720×480 要 78ms，做法是每像素 9 次 double 乘加）
        var lut = new byte[256];
        for (var v = 0; v < 256; v++)
        {
            var x = (v - 128) * contrast + 128 + lift;
            lut[v] = (byte)(x < 0 ? 0 : x > 255 ? 255 : x);
        }
        var sd = saturation - 1.0;

        var data = bmp.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
            ImageLockMode.ReadWrite, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        try
        {
            var stride = data.Stride;
            var len = stride * h;
            var buf = new byte[len];
            Marshal.Copy(data.Scan0, buf, 0, len);

            double sum = 0;
            var n = 0;
            for (var i = 0; i < len; i += 4)
            {
                double b = buf[i], g = buf[i + 1], r = buf[i + 2];
                // 饱和度（围绕亮度灰轴拉伸）
                var gray = 0.114 * b + 0.587 * g + 0.299 * r;
                var nb = b + (b - gray) * sd;
                var ng = g + (g - gray) * sd;
                var nr = r + (r - gray) * sd;
                buf[i] = lut[nb <= 0 ? 0 : nb >= 255 ? 255 : (int)nb];
                buf[i + 1] = lut[ng <= 0 ? 0 : ng >= 255 ? 255 : (int)ng];
                buf[i + 2] = lut[nr <= 0 ? 0 : nr >= 255 ? 255 : (int)nr];

                sum += 0.114 * buf[i] + 0.587 * buf[i + 1] + 0.299 * buf[i + 2];
                n++;
            }

            Marshal.Copy(buf, 0, data.Scan0, len);
            return n == 0 ? 128 : sum / n;
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }

    private static void BoxHorizontal(byte[] src, byte[] dst, int w, int h, int stride, int r)
    {
        var win = r * 2 + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * stride;
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (var i = -r; i <= r; i++)
            {
                var x = Math.Clamp(i, 0, w - 1);
                var o = row + x * 4;
                sb += src[o]; sg += src[o + 1]; sr += src[o + 2]; sa += src[o + 3];
            }
            for (var x = 0; x < w; x++)
            {
                var o = row + x * 4;
                dst[o] = (byte)(sb / win);
                dst[o + 1] = (byte)(sg / win);
                dst[o + 2] = (byte)(sr / win);
                dst[o + 3] = (byte)(sa / win);

                var xOut = Math.Clamp(x - r, 0, w - 1);
                var xIn = Math.Clamp(x + r + 1, 0, w - 1);
                var oo = row + xOut * 4;
                var oi = row + xIn * 4;
                sb += src[oi] - src[oo];
                sg += src[oi + 1] - src[oo + 1];
                sr += src[oi + 2] - src[oo + 2];
                sa += src[oi + 3] - src[oo + 3];
            }
        }
    }

    private static void BoxVertical(byte[] src, byte[] dst, int w, int h, int stride, int r)
    {
        var win = r * 2 + 1;
        for (var x = 0; x < w; x++)
        {
            var col = x * 4;
            int sb = 0, sg = 0, sr = 0, sa = 0;
            for (var i = -r; i <= r; i++)
            {
                var y = Math.Clamp(i, 0, h - 1);
                var o = y * stride + col;
                sb += src[o]; sg += src[o + 1]; sr += src[o + 2]; sa += src[o + 3];
            }
            for (var y = 0; y < h; y++)
            {
                var o = y * stride + col;
                dst[o] = (byte)(sb / win);
                dst[o + 1] = (byte)(sg / win);
                dst[o + 2] = (byte)(sr / win);
                dst[o + 3] = (byte)(sa / win);

                var yOut = Math.Clamp(y - r, 0, h - 1);
                var yIn = Math.Clamp(y + r + 1, 0, h - 1);
                var oo = yOut * stride + col;
                var oi = yIn * stride + col;
                sb += src[oi] - src[oo];
                sg += src[oi + 1] - src[oo + 1];
                sr += src[oi + 2] - src[oo + 2];
                sa += src[oi + 3] - src[oo + 3];
            }
        }
    }
}
