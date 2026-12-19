using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Helpers;

namespace BiliDesk.Services;

/// <summary>
/// 下载进度的一次快照。下载线程产生, 界面只读这个(不碰流) —— 速度由下载线程按
/// "滑动窗口平滑"算好后带过来, 界面不做二次计算, 也就不会两处各算一套、显示打架。
/// </summary>
public readonly record struct UpdateDownloadProgress(
    long BytesReceived, long TotalBytes, double BytesPerSecond, double ElapsedSeconds)
{
    /// <summary>0~100; 总长未知(服务器没给 Content-Length)时为 0</summary>
    public double Percent => UpdateDownloader.PercentOf(BytesReceived, TotalBytes);

    /// <summary>"12.4 MB / 67.2 MB · 2.1 MB/s · 剩余 25 秒"(缺哪段少哪段)</summary>
    public string StatusLine => UpdateDownloader.FormatStatusLine(
        BytesReceived, TotalBytes, BytesPerSecond, RemainingSeconds);

    /// <summary>按当前速度还要多久(秒); 速度未知或已下完时为 0</summary>
    public double RemainingSeconds => UpdateDownloader.RemainingSeconds(
        BytesReceived, TotalBytes, BytesPerSecond);
}

/// <summary>一次下载的结果。失败与取消要分开: 取消是用户的正常操作, 不算错误。</summary>
public sealed class UpdateDownloadResult
{
    public bool Ok { get; init; }

    /// <summary>用户中途终止(或关窗) —— 临时文件已删除, 断点不保留</summary>
    public bool Cancelled { get; init; }

    /// <summary>成功时的本地文件绝对路径</summary>
    public string FilePath { get; init; } = "";

    public long Bytes { get; init; }

    /// <summary>失败原因(给用户看的短句)</summary>
    public string? Error { get; init; }
}

/// <summary>当前运行的发行形态 —— 决定应用内更新下载哪个发行包, 避免把精简版/完整版/安装器下混。</summary>
public enum UpdateDistribution
{
    /// <summary>安装器版(框架依赖): 下载 setup.exe。</summary>
    Installed,
    /// <summary>完整便携版(单文件自包含, 内置字体): 下载 portable.7z(旧版资产为 portable.zip)。</summary>
    Portable,
    /// <summary>精简便携版(单文件自包含, 不嵌字体): 下载 portable-lite.7z(旧版资产为 -lite.zip)。</summary>
    PortableLite
}

/// <summary>
/// 应用内下载更新包的实现: 检查更新里直接下当前发行形态对应的更新包, 实时显示速度/进度, 随时能停。
///
/// 设计取舍:
///   · **只下载, 不静默安装** —— 下完给"立即安装", 由官方 Inno 安装器接管进程替换/UAC;
///     客户端自己覆盖 exe 会撞上文件占用与权限, 出错面太大。
///   · **不做断点续传** —— 更新包是几十 MB 的单个文件, 用户要么等完要么取消; 取消即删 .part,
///     下次从头再来。断点续传要处理 ETag/范围校验(见 ResumableTransfer), 对这条路径不值得。
///   · **进度按真实字节** —— 请求里明确 Accept-Encoding: identity, 避免中间层 gzip 后
///     Content-Length 与实际写入量对不上, 进度条乱跳/永远到不了 100%。
///   · 先写 <c>.part</c> 再原子改名: 用户看到的文件名一定是完整的文件, 双击就去装。
///
/// 纯逻辑(挑文件/命名/速度文案)都是 public static, 单测直接覆盖; 真正的网络下载由
/// <see cref="DownloadAsync"/> 完成 —— 单测用本机 TCP 假服务器打, 不依赖外网。
/// </summary>
public static class UpdateDownloader
{
    /// <summary>进度回调的最小间隔。太快刷 UI 会白占渲染线程, 150ms 人眼已连续。</summary>
    private const double ReportIntervalSeconds = 0.15;

    private const int BufferSize = 81920;

    /// <summary>新样本权重: 0.3 意味着约 3 个样本(≈0.5 秒)完成大半过渡, 数字不会跳。</summary>
    private const double SpeedSmoothing = 0.3;

    /// <summary>
    /// 专用 HttpClient: **不能复用 UpdateChecker.Http** —— 那边 Timeout=10s 是为检查接口设的,
    /// 几十 MB 的包在慢线路上下不完。这里不设总超时, 由调用方的 CancellationToken 控制,
    /// 用户随时可以终止(且卡住时表现为 0 B/s, 用户看得见)。
    /// </summary>
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    static UpdateDownloader()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd(HttpDefaults.UserAgent);
    }

    /// <summary>已下字节 / 总字节 → 0~100。总长未知时返回 0(进度条走不确定态)。</summary>
    public static double PercentOf(long received, long total)
    {
        if (total <= 0) return 0;
        var percent = received / (double)total * 100d;
        if (percent < 0) return 0;
        return percent > 100 ? 100 : percent;
    }

    /// <summary>
    /// 这个资产是不是"安装器"(而不是便携 zip)。
    /// 认法: 扩展名是 .msi, 或 .exe 且名字里带 setup/installer/install ——
    /// 本仓库发版名固定是 <c>BiliDesk-&lt;ver&gt;-setup.exe</c>(见 installer.iss 的 OutputBaseFilename)。
    /// </summary>
    public static bool IsInstallerName(string? name)
    {
        var n = (name ?? "").Trim().ToLowerInvariant();
        if (n.Length == 0) return false;
        if (n.EndsWith(".msi", StringComparison.Ordinal)) return true;
        if (!n.EndsWith(".exe", StringComparison.Ordinal)) return false;
        return n.Contains("setup", StringComparison.Ordinal)
               || n.Contains("installer", StringComparison.Ordinal)
               || n.Contains("install", StringComparison.Ordinal);
    }

    /// <summary>当前进程对应的发行形态。</summary>
    public static UpdateDistribution CurrentDistribution =>
        ResolveDistribution(UiFont.HasBuiltinFonts, IsPortableLayout());

    /// <summary>按"是否内嵌字体 + 是否单文件便携布局"判定发行形态(纯逻辑, 方便单测)。</summary>
    public static UpdateDistribution ResolveDistribution(bool hasBuiltinFonts, bool portableLayout)
    {
        // 精简便携版由编译期 NO_BUILTIN_FONTS 唯一确定(发布.ps1 只以 -p:EmbedFonts=false 产出这一种)
        if (!hasBuiltinFonts) return UpdateDistribution.PortableLite;
        return portableLayout ? UpdateDistribution.Portable : UpdateDistribution.Installed;
    }

    private static bool IsPortableLayout()
    {
        try
        {
            // 便携版以 PublishSingleFile 发布: 目录里只有 BiliDesk.exe + 原生 dll, 没有托管的 BiliDesk.dll;
            // 安装器载荷是框架依赖的多文件发布, BiliDesk.dll 一定在旁边。
            return !File.Exists(Path.Combine(AppContext.BaseDirectory, "BiliDesk.dll"));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 从 Release 的资产清单里按发行形态挑"该下载的那一个":
    ///   · 安装器版: 安装器 → 完整便携包 → 任意非精简压缩包 → 任意 exe;
    ///   · 完整便携版: 只挑 *-portable.7z(兼容旧版 *-portable.zip; 不拿安装器, 也不拿 lite);
    ///   · 精简便携版: 只挑 *-portable-lite.7z(兼容旧版 *-portable-lite.zip; 不拿安装器, 也不拿完整版)。
    /// 找不到对应形态的包时返回 null(按钮置灰, 只留「打开下载页」), 宁可让用户手动下也不混下错包。
    /// </summary>
    public static UpdateAsset? PickAsset(IReadOnlyList<UpdateAsset>? assets,
        UpdateDistribution distribution = UpdateDistribution.Installed)
    {
        if (assets == null || assets.Count == 0) return null;
        var usable = assets.Where(a => a != null && !string.IsNullOrWhiteSpace(a.Url)).ToList();
        if (usable.Count == 0) return null;

        var lite = Prefer7z(usable, IsPortableLiteName);
        var portable = Prefer7z(usable, IsPortableFullName);

        return distribution switch
        {
            UpdateDistribution.PortableLite => lite,
            UpdateDistribution.Portable => portable,
            _ => usable.FirstOrDefault(a => IsInstallerName(a.Name))
                 ?? portable
                 ?? usable.FirstOrDefault(a => IsArchiveName(a.Name) && !IsPortableLiteName(a.Name))
                 ?? usable.FirstOrDefault(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        };
    }

    /// <summary>同一形态同时有 .7z 与旧版 .zip 时优先 .7z(体积小约 19MB), 只有旧包时仍兼容认 zip。</summary>
    private static UpdateAsset? Prefer7z(IReadOnlyList<UpdateAsset> assets, Func<string?, bool> match) =>
        assets.FirstOrDefault(a => match(a.Name) && Is7zName(a.Name))
        ?? assets.FirstOrDefault(a => match(a.Name));

    private static bool Is7zName(string? name) =>
        (name ?? "").Trim().EndsWith(".7z", StringComparison.OrdinalIgnoreCase);

    private static bool IsArchiveName(string? name)
    {
        var n = (name ?? "").Trim();
        return n.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)
               || n.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPortableLiteName(string? name) => HasPortableStem(name, "-portable-lite");

    private static bool IsPortableFullName(string? name) => HasPortableStem(name, "-portable");

    private static bool HasPortableStem(string? name, string stem)
    {
        var n = (name ?? "").Trim();
        return n.EndsWith(stem + ".7z", StringComparison.OrdinalIgnoreCase)
               || n.EndsWith(stem + ".zip", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 资产名 → 本地安全文件名。
    /// 只取文件名部分(防 <c>../</c> 逃出下载目录), 非法字符换成'_', 去掉开头的点和结尾的空格/点
    /// (Windows 不认); 名字为空或扩展名不是 exe/zip/7z/msi 时回落到 <c>BiliDesk-&lt;ver&gt;-setup.exe</c>
    /// 或 <c>BiliDesk-&lt;ver&gt;-portable.7z</c>, 免得下完之后双击"没有反应"。
    /// </summary>
    public static string SafeFileName(string? name, Version version, bool installer)
    {
        var fallback = $"BiliDesk-{version}-{(installer ? "setup.exe" : "portable.7z")}";
        var raw = (name ?? "").Trim();
        try { raw = Path.GetFileName(raw); }
        catch { raw = ""; }
        if (raw.Length == 0) return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw) sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
        var cleaned = sb.ToString().Trim().TrimStart('.').TrimEnd(' ', '.');
        if (cleaned.Length == 0) return fallback;

        var ext = Path.GetExtension(cleaned).ToLowerInvariant();
        if (ext is not (".exe" or ".zip" or ".7z" or ".msi")) cleaned += installer ? ".exe" : ".7z";
        return cleaned;
    }

    /// <summary>
    /// 速度平滑(指数滑动平均)。瞬时速度由"两个采样点之差"得到, 抖动很大(尤其共享带宽/代理),
    /// 直接显示会一秒三跳; 平滑后数字稳定, 但线路真掉到 0 时几个样本内也会跟着掉下来。
    /// </summary>
    public static double BlendSpeed(double previous, double sample)
    {
        if (double.IsNaN(sample) || double.IsInfinity(sample) || sample < 0) sample = 0;
        if (double.IsNaN(previous) || double.IsInfinity(previous) || previous <= 0) return sample;
        return previous * (1 - SpeedSmoothing) + sample * SpeedSmoothing;
    }

    /// <summary>剩余秒数(按"剩余字节 / 当前速度")。速度未知或已下完返回 0。</summary>
    public static double RemainingSeconds(long received, long total, double bytesPerSecond)
    {
        if (total <= 0 || bytesPerSecond <= 0 || received >= total) return 0;
        var remaining = (total - received) / bytesPerSecond;
        return double.IsNaN(remaining) || double.IsInfinity(remaining) ? 0 : remaining;
    }

    /// <summary>"2.1 MB/s"(速度为 0 时给 "0 B/s", 让用户看到"卡住了"而不是空白)</summary>
    public static string FormatSpeed(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond) || bytesPerSecond <= 0)
            return "0 B/s";
        return ByteSize.Format((long)Math.Round(bytesPerSecond)) + "/s";
    }

    /// <summary>"剩余 25 秒" / "剩余 2 分 05 秒" / "剩余 1 小时 03 分"; 算不出来时返回空串。</summary>
    public static string FormatRemaining(double seconds)
    {
        if (double.IsNaN(seconds) || double.IsInfinity(seconds) || seconds <= 0) return "";
        var total = (int)Math.Round(seconds);
        if (total < 1) total = 1;
        if (total < 60) return $"剩余 {total} 秒";
        if (total < 3600) return $"剩余 {total / 60} 分 {total % 60:00} 秒";
        return $"剩余 {total / 3600} 小时 {total % 3600 / 60:00} 分";
    }

    /// <summary>
    /// 进度条下方那行字: "27.9 MB / 67.2 MB · 3.4 MB/s · 剩余 12 秒"。
    /// 总长未知时省掉分母, 速度/剩余算不出来时省掉对应段 —— 不写 "0 B/s" 之外的占位符。
    /// </summary>
    public static string FormatStatusLine(long received, long total, double bytesPerSecond,
        double remainingSeconds)
    {
        var parts = new List<string>(3)
        {
            total > 0
                ? ByteSize.Format(received) + " / " + ByteSize.Format(total)
                : ByteSize.Format(received)
        };
        // 速度为 0 多半是"刚连上/卡住", 与其写个 0 B/s 不如先不写速度那一段
        if (bytesPerSecond > 0) parts.Add(FormatSpeed(bytesPerSecond));
        var remaining = FormatRemaining(remainingSeconds);
        if (remaining.Length > 0) parts.Add(remaining);
        return string.Join(" · ", parts);
    }

    /// <summary>
    /// 下载一个更新包到 <paramref name="directory"/>(文件名 <paramref name="fileName"/>)。
    /// 进度通过 <paramref name="progress"/> 回调(已节流到约 150ms 一次), 取消抛
    /// <see cref="OperationCanceledException"/> 不算异常, 返回 Cancelled=true 且删掉临时文件。
    /// </summary>
    /// <param name="expectedSize">接口给的字节数, 0 = 未知(用响应头的 Content-Length)</param>
    public static async Task<UpdateDownloadResult> DownloadAsync(
        string url, string fileName, long expectedSize, string directory,
        IProgress<UpdateDownloadProgress>? progress, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url))
            return new UpdateDownloadResult { Error = "没有可用的下载地址" };
        if (string.IsNullOrWhiteSpace(fileName))
            return new UpdateDownloadResult { Error = "下载文件名无效" };

        string target;
        try
        {
            Directory.CreateDirectory(directory);
            target = Path.Combine(directory, fileName);
        }
        catch (Exception ex)
        {
            return new UpdateDownloadResult { Error = "无法创建下载目录: " + ex.Message };
        }

        // 已经下过同样的包(大小一致)就不重下: 用户可能上次下完没装, 又点了"下载并安装"
        try
        {
            if (expectedSize > 0 && File.Exists(target) && new FileInfo(target).Length == expectedSize)
            {
                progress?.Report(new UpdateDownloadProgress(expectedSize, expectedSize, 0, 0));
                return new UpdateDownloadResult { Ok = true, FilePath = target, Bytes = expectedSize };
            }
        }
        catch { /* 读不到大小就照常重下 */ }

        var part = target + ".part";
        TryDelete(part);

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            // 不让中间层压缩/转码: 进度必须按真实字节算, gzip 后长度对不上会让进度条乱跳
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

            using var response = await Http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateDownloadResult
                {
                    Error = $"服务器返回 HTTP {(int)response.StatusCode}, 请改用「打开下载页」"
                };
            }

            var total = expectedSize > 0 ? expectedSize : response.Content.Headers.ContentLength ?? 0;
            progress?.Report(new UpdateDownloadProgress(0, total, 0, 0));

            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[BufferSize];
            var clock = Stopwatch.StartNew();
            long received = 0;
            long sampleBytes = 0;
            var sampleAt = 0d;
            var speed = 0d;

            await using (var dest = new FileStream(part, FileMode.Create, FileAccess.Write,
                             FileShare.None, BufferSize, useAsync: true))
            {
                int read;
                while ((read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)
                           .ConfigureAwait(false)) > 0)
                {
                    await dest.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;

                    var elapsed = clock.Elapsed.TotalSeconds;
                    if (elapsed - sampleAt >= ReportIntervalSeconds)
                    {
                        var dt = elapsed - sampleAt;
                        speed = BlendSpeed(speed, dt > 0 ? (received - sampleBytes) / dt : 0);
                        sampleBytes = received;
                        sampleAt = elapsed;
                        progress?.Report(new UpdateDownloadProgress(received, total, speed, elapsed));
                    }
                }
                await dest.FlushAsync(ct).ConfigureAwait(false);
            }

            // 原子收尾: 用户看到的文件名一定对应一个完整的文件
            File.Move(part, target, overwrite: true);
            progress?.Report(new UpdateDownloadProgress(received, received, 0, clock.Elapsed.TotalSeconds));
            return new UpdateDownloadResult { Ok = true, FilePath = target, Bytes = received };
        }
        catch (OperationCanceledException)
        {
            TryDelete(part);
            return new UpdateDownloadResult { Cancelled = true };
        }
        catch (Exception ex)
        {
            TryDelete(part);
            return new UpdateDownloadResult
            {
                Error = ex is HttpRequestException or IOException
                    ? "下载中断: " + ex.Message
                    : "下载失败: " + ex.Message
            };
        }
    }

    /// <summary>删除半截文件(取消/失败后清理); 删不掉也不影响后续流程。</summary>
    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 下次下载会覆盖 */ }
    }
}
