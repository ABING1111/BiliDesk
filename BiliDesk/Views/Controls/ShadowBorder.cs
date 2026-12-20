using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using BiliDesk.Helpers;

namespace BiliDesk.Views.Controls;

/// <summary>
/// 带「静态九宫格投影」的 Border: 替代 <c>Border.Effect = DropShadowEffect</c>。
///
/// 为什么不用 DropShadowEffect:
///   WPF 的 Effect 每帧都要把整棵子树栅格化到独立离屏表面、再走一次着色器(
///   CMilDropShadowEffectDuce → 驱动顶点缓冲锁 DdLockLH), 在 200% DPI、8MP 最大化的
///   首页滚动里占渲染线程约 22% CPU(见《BiliDesk-信息流掉帧调查交接.md》§4.2)。投影本身是静态的 ——
///   形状不变, 只是位置每帧在动 —— 完全没必要每帧重算。
///
/// 做法:
///   · 投影是圆角矩形的「位移 + 高斯模糊」, 用解析式(圆角矩形 SDF + erfc)一次算成位图;
///   · 位图按「圆角半径 + 模糊外扩」切九宫格, 中间一列/一行拉伸, 所以任意宽高的胶囊/卡片
///     都共用同一张瓦片(按 圆角/模糊/位移/不透明度/颜色/DPI 缓存, 有容量上限);
///   · 渲染时只是 9 次 DrawImage(纹理绘制), 不再有 Effect 管线开销;
///   · 投影画在 Border 自己的边界之外(不参与布局), 但命中范围仍严格限制在元素自身的布局范围内
///     (见 <see cref="HitTestCore"/>), 与 DropShadowEffect 不扩大命中区一致;
///     背景/描边/内容仍由 Border 本体绘制, 因此是 Border 的 drop-in 替代。
///
/// 与 DropShadowEffect 对齐的语义:
///   · ShadowBlur = BlurRadius(内核按默认 Performance 档实测等效 σ = Blur/3), ShadowDepth = ShadowDepth(仅向下, 等价 Direction=270),
///     ShadowOpacity = Opacity; ShadowColor 的 A 通道会与 ShadowOpacity 相乘;
///   · 底色半透明时影强随底色 alpha 衰减: 读 Background 的 SolidColorBrush.Color.A, 在绘制时用
///     PushOpacity 乘入(不写进缓存 key)。主题/亚克力切换是给共享刷子的 Color 做动画(ThemeService),
///     所以额外订阅 SolidColorBrush.Changed(动画每帧触发)按帧重绘跟随; 渐变/非纯色/未设置
///     Background 时按 1 不衰减;
///   · 跨 DPI(跨屏 / 改缩放)时由 <see cref="OnDpiChanged"/> 主动失效, 按新 DPI 重建瓦片。
///
/// 已知限制(当前调用点都不涉及):
///   · 仅支持向下投影(Direction=270), 四角圆角不同时按最大半径近似(当前全为统一圆角);
///   · 高斯尾影在 3σ 处截断;
///   · ShadowBlur &lt;= 0 当作"不画投影"(而 DropShadowEffect.BlurRadius=0 会画硬边影);
///     默认值 0 保持"新增 ShadowBorder 不带影", 需要硬边影请用别的方式;
///   · Shadow* 与 CornerRadius 不应做逐帧动画: 瓦片按量化参数缓存, 动画会离散跳变并挤占缓存。
/// </summary>
public class ShadowBorder : Border
{
    /// <summary>当前在监听的纯色底刷子(主题切换是给它做 Color 动画, 见 <see cref="WatchBackgroundBrush"/>)。</summary>
    private SolidColorBrush? _watchedBrush;

    /// <summary>模糊半径(DIP), 数值对齐 DropShadowEffect.BlurRadius; 生成内核按默认 RenderingBias=Performance 的实测等效 σ=Blur/3 近似(其它档位不适用; 上一版按 σ=Blur/2 实现, 并非 Performance 档实测口径)。&lt;= 0 表示不画投影(不画硬边影)。</summary>
    public static readonly DependencyProperty ShadowBlurProperty =
        DependencyProperty.Register(nameof(ShadowBlur), typeof(double), typeof(ShadowBorder),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>向下偏移(DIP), 对齐 DropShadowEffect.ShadowDepth(Direction=270)。</summary>
    public static readonly DependencyProperty ShadowDepthProperty =
        DependencyProperty.Register(nameof(ShadowDepth), typeof(double), typeof(ShadowBorder),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>投影不透明度 0..1, 对齐 DropShadowEffect.Opacity。</summary>
    public static readonly DependencyProperty ShadowOpacityProperty =
        DependencyProperty.Register(nameof(ShadowOpacity), typeof(double), typeof(ShadowBorder),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>投影颜色, 对齐 DropShadowEffect.Color; 颜色的 A 通道会与 ShadowOpacity 相乘。</summary>
    public static readonly DependencyProperty ShadowColorProperty =
        DependencyProperty.Register(nameof(ShadowColor), typeof(Color), typeof(ShadowBorder),
            new FrameworkPropertyMetadata(Colors.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    public ShadowBorder()
    {
        // 九宫格瓦片是 1:1 像素生成、再按 DIP 尺寸绘制的, 双线性缩放足够且最便宜。
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        // 只在挂到视觉树期间监听底色刷子, 卸载即退订(刷子是主题共享对象, 不退订会留住元素)。
        Loaded += (_, _) => WatchBackgroundBrush();
        Unloaded += (_, _) => WatchBackgroundBrush();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == BackgroundProperty && IsLoaded) WatchBackgroundBrush();
    }

    /// <summary>
    /// 主题/亚克力切换是给共享 SolidColorBrush 的 Color 做 240ms 动画(ThemeService), 刷子对象本身不变;
    /// Border.Background 的元数据带 SubPropertiesDoNotAffectRender, 刷子 Color 变化不会触发 OnRender。
    /// 所以这里监听 Freezable.Changed(已实测: 动画每帧都会触发, 直到动画结束), 让影强按底色 alpha 逐帧跟随。
    /// </summary>
    private void WatchBackgroundBrush()
    {
        SolidColorBrush? want = IsLoaded && Background is SolidColorBrush { IsFrozen: false } solid ? solid : null;
        if (ReferenceEquals(want, _watchedBrush)) return;
        if (_watchedBrush != null) _watchedBrush.Changed -= OnBackgroundBrushChanged;
        _watchedBrush = want;
        if (_watchedBrush != null) _watchedBrush.Changed += OnBackgroundBrushChanged;
    }

    private void OnBackgroundBrushChanged(object? sender, EventArgs e) => InvalidateVisual();

    public double ShadowBlur
    {
        get => (double)GetValue(ShadowBlurProperty);
        set => SetValue(ShadowBlurProperty, value);
    }

    public double ShadowDepth
    {
        get => (double)GetValue(ShadowDepthProperty);
        set => SetValue(ShadowDepthProperty, value);
    }

    public double ShadowOpacity
    {
        get => (double)GetValue(ShadowOpacityProperty);
        set => SetValue(ShadowOpacityProperty, value);
    }

    public Color ShadowColor
    {
        get => (Color)GetValue(ShadowColorProperty);
        set => SetValue(ShadowColorProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = RenderSize.Width;
        double h = RenderSize.Height;
        double blur = ShadowBlur;
        double opacity = ShadowOpacity;

        if (w > 0 && h > 0 && blur > 0 && opacity > 0)
        {
            CornerRadius cr = CornerRadius;
            double radius = Math.Max(Math.Max(cr.TopLeft, cr.TopRight), Math.Max(cr.BottomRight, cr.BottomLeft));
            // 形状比圆角直径还窄时(如宽度动画的中间态), 圆角最多只能到短边的一半。
            double rEff = Math.Min(radius, Math.Min(w, h) / 2.0);

            // 瓦片是正方形, X/Y 缩放不一致的非方形 DPI 取大值(更清晰的一侧), 避免被拉糊。
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            double scale = Math.Max(dpi.DpiScaleX, dpi.DpiScaleY);
            if (!(scale > 0)) scale = 1.0;

            // 与 DropShadowEffect 对齐: 底色半透明时影强按底色 alpha 衰减。
            // 纯色底取 Color.A; 渐变/图片/未设置(null)等无法用单一 alpha 表达的按 1(不衰减)。
            // 刷子 Color 变化(主题/亚克力动画)由 WatchBackgroundBrush 订阅 Changed 后重进这里。
            double bgAlpha = Background is SolidColorBrush solid
                ? ShadowRenderMath.BackgroundAlpha(solid.Color.A)
                : 1.0;
            double effectiveOpacity = ShadowRenderMath.EffectiveShadowOpacity(opacity, bgAlpha);

            if (effectiveOpacity > 0)
            {
                // 瓦片的缓存 key 只用静态样式参数(ShadowOpacity 与 ShadowColor.A), 不含底色 alpha:
                // 主题/亚克力切换动画每帧 alpha 都不同, 写进 key 会每帧生成新瓦片。
                // 底色 alpha 在绘制时用 PushOpacity 乘入(9 块互不重叠, 不产生额外开销)。
                double tileOpacity = Math.Min(1.0, opacity);
                ShadowTile tile = ShadowTileCache.Get(rEff, blur, ShadowDepth, tileOpacity, ShadowColor, scale);
                if (bgAlpha < 1.0)
                {
                    dc.PushOpacity(bgAlpha);
                    tile.Draw(dc, w, h);
                    dc.Pop();
                }
                else
                {
                    tile.Draw(dc, w, h);
                }
            }
        }

        // 背景 / 描边 / 内容照常由 Border 本体画在投影之上。
        base.OnRender(dc);
    }

    /// <summary>
    /// 命中范围严格限制在元素自身的布局范围 (0,0)-(RenderSize)。
    /// 投影画在 RenderSize 之外, 若只靠 OnRender 的绘制内容(含越界投影), WPF 会把命中区一并外扩
    /// 25~30 DIP: 点悬浮按钮下方空白会命中按钮、相邻控件被吞点击/滚轮。DropShadowEffect 不扩大
    /// 命中区, 这里保持同样行为(判定见 <see cref="ShadowRenderMath.IsHitPointInside"/>, 有单测)。
    /// </summary>
    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
    {
        Point p = hitTestParameters.HitPoint;
        if (!ShadowRenderMath.IsHitPointInside(p.X, p.Y, RenderSize.Width, RenderSize.Height))
            return null!;
        return base.HitTestCore(hitTestParameters);
    }

    /// <summary>
    /// 跨屏 / 改缩放后, 瓦片要按新 DPI 重新生成。WPF 的 DPI 变化不会自动重新调用 OnRender
    /// (只把已保留的 DrawImage 按新 DPI 重采样 → 旧瓦片发虚或偏锐), 所以这里主动失效。
    /// 旧 scale 的瓦片交给 <see cref="ShadowTileCache"/> 的容量上限自然淘汰。
    /// </summary>
    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }
}

/// <summary>
/// 一张九宫格投影瓦片: 圆角矩形(2r+1 宽)向下位移 depth 后的高斯模糊位图。
/// 左/中/右三列与上/中/下三行分别对应 切片/拉伸/切片, 见 <see cref="ShadowBorder"/> 注释。
/// </summary>
internal sealed class ShadowTile
{
    /// <summary>四角切片边长(DIP) = 圆角半径 + 模糊外扩。</summary>
    public double Slice { get; }
    /// <summary>投影在形状四周的外扩(DIP)。</summary>
    public double Pad { get; }

    /// <summary>
    /// WPF DropShadowEffect 默认 RenderingBias=Performance 的实测等效模糊核 σ ≈ BlurRadius/3:
    /// BlurRadius 12/14/18 实测 σ 约 3.8~4.0 / 4.6~4.7 / 5.8~5.9 DIP(代表值 3.98/4.66/5.94, 见记录文档 §17);
    /// ShadowDepth 不受核宽影响, 保持不变。本类按这一实测口径生成内核(上一版 σ=Blur/2 并非 Performance 档实际表现)。
    /// </summary>
    private const double PerformanceSigmaDivisor = 3.0;

    private readonly CroppedBitmap?[,] _parts = new CroppedBitmap?[3, 3];

    private ShadowTile(double slice, double pad, BitmapSource bitmap, int slicePx, int midPx, int totalPx)
    {
        Slice = slice;
        Pad = pad;

        // 预切好九块(CroppedBitmap 是轻量视图, 共享同一份像素), 绘制时直接 DrawImage。
        int[] cuts = { 0, slicePx, slicePx + midPx, totalPx };
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                var crop = new CroppedBitmap(bitmap,
                    new Int32Rect(cuts[col], cuts[row], cuts[col + 1] - cuts[col], cuts[row + 1] - cuts[row]));
                crop.Freeze();
                _parts[row, col] = crop;
            }
        }
    }

    /// <summary>把投影画到 w×h(DIP)的形状周围, 形状左上角为 (0,0)。</summary>
    public void Draw(DrawingContext dc, double w, double h)
    {
        double x0 = -Pad;
        double y0 = -Pad;
        double tw = w + 2 * Pad;
        double th = h + 2 * Pad;
        double midW = tw - 2 * Slice;
        double midH = th - 2 * Slice;
        if (midW < 0 || midH < 0) return; // 调用方已把半径夹到短边一半, 正常不会走到

        Span<double> dx = stackalloc double[4] { x0, x0 + Slice, x0 + Slice + midW, x0 + tw };
        Span<double> dy = stackalloc double[4] { y0, y0 + Slice, y0 + Slice + midH, y0 + th };

        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 3; col++)
            {
                double dw = dx[col + 1] - dx[col];
                double dh = dy[row + 1] - dy[row];
                if (dw <= 0 || dh <= 0) continue;
                dc.DrawImage(_parts[row, col]!, new Rect(dx[col], dy[row], dw, dh));
            }
        }
    }

    public static ShadowTile Create(double radius, double blur, double depth, double opacity, Color color, double scale)
    {
        // 官方 Performance 档等效核 σ = Blur/3(见 PerformanceSigmaDivisor 注释); 3σ 之外基本衰减到 0。
        double sigma = blur / PerformanceSigmaDivisor;
        double pad = Math.Ceiling(sigma * 3.0) + Math.Ceiling(Math.Abs(depth)) + 1.0;
        double slice = radius + pad;
        double tileDip = 2 * slice + 1.0;

        int px = (int)Math.Ceiling(tileDip * scale);
        if (px < 3) px = 3;
        int slicePx = (int)Math.Round(slice * scale);
        if (slicePx < 1) slicePx = 1;
        if (px < slicePx * 2 + 1) px = slicePx * 2 + 1;
        int midPx = px - 2 * slicePx;

        // 瓦片里的形状: 宽 2r+1 的圆角矩形, 左边距 pad, 中心在 (pad+r+0.5, pad+r+0.5),
        // 半宽高 = r+0.5。投影 = 形状整体向下位移 depth 后做高斯模糊。
        double center = pad + radius + 0.5;
        double half = radius + 0.5;
        double dipPerPx = tileDip / px;
        double invSqrt2Sigma = 1.0 / (sigma * 1.4142135623730951);

        int stride = px * 4;
        var buf = new byte[stride * px];
        byte cb = color.B, cg = color.G, cr = color.R;
        // 与 DropShadowEffect.Color 对齐: 颜色自带的 alpha 与 Opacity 相乘。
        double colorFactor = ShadowRenderMath.ShadowColorAlphaFactor(color.A);

        for (int j = 0; j < px; j++)
        {
            double y = (j + 0.5) * dipPerPx - depth - center;
            int row = j * stride;
            for (int i = 0; i < px; i++)
            {
                double x = (i + 0.5) * dipPerPx - center;
                double d = SdRoundRect(x, y, half, radius);
                double coverage = 0.5 * Erfc(d * invSqrt2Sigma);
                double a = coverage * opacity * colorFactor;
                if (a <= 0.0005) continue;
                if (a > 1) a = 1;

                byte alpha = (byte)(a * 255.0 + 0.5);
                int o = row + i * 4;
                // Pbgra32: 预乘 alpha。
                buf[o + 0] = (byte)(cb * alpha / 255);
                buf[o + 1] = (byte)(cg * alpha / 255);
                buf[o + 2] = (byte)(cr * alpha / 255);
                buf[o + 3] = alpha;
            }
        }

        var bitmap = BitmapSource.Create(px, px, 96, 96, PixelFormats.Pbgra32, null, buf, stride);
        bitmap.Freeze();
        return new ShadowTile(slice, pad, bitmap, slicePx, midPx, px);
    }

    /// <summary>圆角矩形有向距离场(外正内负), 半宽高 half、圆角半径 r。</summary>
    private static double SdRoundRect(double px, double py, double half, double r)
    {
        double qx = Math.Abs(px) - half + r;
        double qy = Math.Abs(py) - half + r;
        double ax = Math.Max(qx, 0);
        double ay = Math.Max(qy, 0);
        return Math.Min(Math.Max(qx, qy), 0) + Math.Sqrt(ax * ax + ay * ay) - r;
    }

    /// <summary>互补误差函数(Numerical Recipes 有理逼近, 相对误差 ~1e-7)。</summary>
    private static double Erfc(double x)
    {
        double z = Math.Abs(x);
        double t = 1.0 / (1.0 + 0.5 * z);
        double ans = t * Math.Exp(-z * z - 1.26551223 + t * (1.00002368 + t * (0.37409196 +
            t * (0.09678418 + t * (-0.18628806 + t * (0.27886807 + t * (-1.13520398 +
            t * (1.48851587 + t * (-0.82215223 + t * 0.17087277)))))))));
        return x >= 0 ? ans : 2.0 - ans;
    }
}

/// <summary>
/// 按 (圆角/模糊/位移/不透明度/颜色/DPI) 缓存瓦片; 瓦片不可变, 进程内共享。
/// 软上限 <see cref="MaxEntries"/> 条, 超了按插入顺序淘汰最老的 —— 防止主题/亚克力/多 DPI 组合
/// 或误对 Shadow* 做动画时无界增长(单瓦片 200% 下最大约 172 KiB)。
/// </summary>
internal static class ShadowTileCache
{
    internal const int MaxEntries = 32;
    private static readonly Dictionary<string, ShadowTile> Cache = new();
    private static readonly Queue<string> InsertionOrder = new();
    private static readonly object Gate = new();

    public static ShadowTile Get(double radius, double blur, double depth, double opacity, Color color, double scale)
    {
        // 量化 key: 圆角 0.25 DIP、DPI 0.05 —— 避免近似参数产生大量近似瓦片。
        // 注意: Shadow* 与 CornerRadius 不应做逐帧动画(见 ShadowBorder 注释), 量化只为兜底。
        double qr = Math.Round(radius * 4) / 4.0;
        double qs = Math.Round(scale * 20) / 20.0;
        if (qs <= 0) qs = 1.0;
        string key = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{qr:F2}|{blur:F2}|{depth:F2}|{opacity:F3}|{color.A:X2}{color.R:X2}{color.G:X2}{color.B:X2}|{qs:F2}");

        lock (Gate)
        {
            if (Cache.TryGetValue(key, out ShadowTile? hit)) return hit;
            ShadowTile tile = ShadowTile.Create(qr, blur, depth, opacity, color, qs);
            while (Cache.Count >= MaxEntries && InsertionOrder.Count > 0)
            {
                string oldest = InsertionOrder.Dequeue();
                Cache.Remove(oldest);
            }
            Cache[key] = tile;
            InsertionOrder.Enqueue(key);
            return tile;
        }
    }
}