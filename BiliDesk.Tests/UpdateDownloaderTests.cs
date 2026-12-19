using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// 应用内下载更新包的逻辑: 挑文件 / 命名 / 速度与进度文案 / 真实下载(取消、失败)。
///
/// 网络部分用**本机 TCP 假服务器**打, 不依赖外网 —— 单测不该变成"今天 GitHub 通不通"的抽奖,
/// 也不该真去下几十 MB 的安装包。假服务器只认一个请求、按块吐字节(可加延迟),
/// 正好能验证"进度在涨""取消能立刻停""取消后临时文件被删掉"这三件真正重要的事。
/// </summary>
public class UpdateDownloaderTests
{
    // ==================== 挑文件 ====================

    private static UpdateAsset Asset(string name, long size = 100) =>
        new() { Name = name, Url = "https://example.com/" + name, Size = size };

    [Fact]
    public void PickAsset_优先安装器而不是便携包()
    {
        var picked = UpdateDownloader.PickAsset(new[]
        {
            Asset("BiliDesk-2.0.2-portable.zip"),
            Asset("BiliDesk-2.0.2-setup.exe")
        });

        Assert.NotNull(picked);
        Assert.Equal("BiliDesk-2.0.2-setup.exe", picked!.Name);
    }

    [Fact]
    public void PickAsset_没有安装器时回落到便携包()
    {
        var picked = UpdateDownloader.PickAsset(new[]
        {
            Asset("BiliDesk-2.0.2-symbols.zip"),
            Asset("BiliDesk-2.0.2-portable.zip")
        });

        Assert.NotNull(picked);
        Assert.Equal("BiliDesk-2.0.2-portable.zip", picked!.Name);
    }

    private static UpdateAsset[] ReleaseAssets() => new[]
    {
        Asset("BiliDesk-2.0.4-setup.exe", 48_000_000),
        Asset("BiliDesk-2.0.4-portable.7z", 101_000_000),
        Asset("BiliDesk-2.0.4-portable-lite.7z", 89_000_000)
    };

    [Fact]
    public void PickAsset_完整便携版只挑portable_不拿安装器或精简版()
    {
        var picked = UpdateDownloader.PickAsset(ReleaseAssets(), UpdateDistribution.Portable);

        Assert.NotNull(picked);
        Assert.Equal("BiliDesk-2.0.4-portable.7z", picked!.Name);
    }

    [Fact]
    public void PickAsset_精简便携版只挑portable_lite_不拿完整版或安装器()
    {
        var picked = UpdateDownloader.PickAsset(ReleaseAssets(), UpdateDistribution.PortableLite);

        Assert.NotNull(picked);
        Assert.Equal("BiliDesk-2.0.4-portable-lite.7z", picked!.Name);
        Assert.NotEqual("BiliDesk-2.0.4-portable.7z", picked.Name);
        Assert.NotEqual("BiliDesk-2.0.4-setup.exe", picked.Name);
    }

    [Fact]
    public void PickAsset_资产顺序颠倒时三种形态也不会错拿()
    {
        var reversed = ReleaseAssets().Reverse().ToArray();

        Assert.Equal("BiliDesk-2.0.4-setup.exe",
            UpdateDownloader.PickAsset(reversed, UpdateDistribution.Installed)!.Name);
        Assert.Equal("BiliDesk-2.0.4-portable.7z",
            UpdateDownloader.PickAsset(reversed, UpdateDistribution.Portable)!.Name);
        Assert.Equal("BiliDesk-2.0.4-portable-lite.7z",
            UpdateDownloader.PickAsset(reversed, UpdateDistribution.PortableLite)!.Name);
    }

    [Fact]
    public void PickAsset_便携版缺对应包时返回null_不混下别的形态()
    {
        var fullOnly = new[] { Asset("BiliDesk-2.0.4-setup.exe"), Asset("BiliDesk-2.0.4-portable.7z") };
        var liteOnly = new[] { Asset("BiliDesk-2.0.4-setup.exe"), Asset("BiliDesk-2.0.4-portable-lite.7z") };

        Assert.Null(UpdateDownloader.PickAsset(fullOnly, UpdateDistribution.PortableLite));
        Assert.Null(UpdateDownloader.PickAsset(liteOnly, UpdateDistribution.Portable));
        // 安装器版优先拿 setup; 没有 setup 时也不拿精简包顶替完整便携包
        Assert.Equal("BiliDesk-2.0.4-setup.exe",
            UpdateDownloader.PickAsset(liteOnly, UpdateDistribution.Installed)!.Name);
        var liteOnlyNoSetup = new[] { Asset("BiliDesk-2.0.4-portable-lite.7z") };
        Assert.Null(UpdateDownloader.PickAsset(liteOnlyNoSetup, UpdateDistribution.Installed));
        Assert.Null(UpdateDownloader.PickAsset(liteOnlyNoSetup, UpdateDistribution.Portable));
    }

    [Fact]
    public void PickAsset_同时有7z与zip时优先7z_旧zip资产仍能识别()
    {
        var both = new[]
        {
            Asset("BiliDesk-2.0.4-portable.zip"),
            Asset("BiliDesk-2.0.4-portable.7z"),
            Asset("BiliDesk-2.0.4-portable-lite.zip"),
            Asset("BiliDesk-2.0.4-portable-lite.7z")
        };
        Assert.Equal("BiliDesk-2.0.4-portable.7z",
            UpdateDownloader.PickAsset(both, UpdateDistribution.Portable)!.Name);
        Assert.Equal("BiliDesk-2.0.4-portable-lite.7z",
            UpdateDownloader.PickAsset(both, UpdateDistribution.PortableLite)!.Name);

        // 只有旧版 zip 时仍识别(2.0.3/2.0.4 旧 Release 的资产)
        var legacy = new[] { Asset("BiliDesk-2.0.3-portable.zip"), Asset("BiliDesk-2.0.3-portable-lite.zip") };
        Assert.Equal("BiliDesk-2.0.3-portable.zip",
            UpdateDownloader.PickAsset(legacy, UpdateDistribution.Portable)!.Name);
        Assert.Equal("BiliDesk-2.0.3-portable-lite.zip",
            UpdateDownloader.PickAsset(legacy, UpdateDistribution.PortableLite)!.Name);
    }

    [Theory]
    [InlineData(true, false, UpdateDistribution.Installed)]
    [InlineData(true, true, UpdateDistribution.Portable)]
    [InlineData(false, true, UpdateDistribution.PortableLite)]
    public void ResolveDistribution_按内置字体与发布布局区分发行形态(
        bool hasBuiltinFonts, bool portableLayout, UpdateDistribution expected)
    {
        Assert.Equal(expected, UpdateDownloader.ResolveDistribution(hasBuiltinFonts, portableLayout));
    }

    [Fact]
    public void PickAsset_清单为空或没有可用地址时返回null()
    {
        Assert.Null(UpdateDownloader.PickAsset(null));
        Assert.Null(UpdateDownloader.PickAsset(Array.Empty<UpdateAsset>()));
        Assert.Null(UpdateDownloader.PickAsset(new[] { new UpdateAsset { Name = "a.exe", Url = "" } }));
    }

    [Fact]
    public void IsInstallerName_认得出安装器与便携包()
    {
        Assert.True(UpdateDownloader.IsInstallerName("BiliDesk-2.0.2-setup.exe"));
        Assert.True(UpdateDownloader.IsInstallerName("BiliDesk-2.0.2-setup.EXE"));
        Assert.True(UpdateDownloader.IsInstallerName("BiliDesk-Installer.exe"));
        Assert.True(UpdateDownloader.IsInstallerName("BiliDesk-2.0.2.msi"));
        Assert.False(UpdateDownloader.IsInstallerName("BiliDesk-2.0.2-portable.zip"));
        Assert.False(UpdateDownloader.IsInstallerName("BiliDesk-2.0.2-portable.7z"));
        Assert.False(UpdateDownloader.IsInstallerName("BiliDesk.exe"));
        Assert.False(UpdateDownloader.IsInstallerName(null));
    }

    // ==================== 本地文件名 ====================

    [Fact]
    public void SafeFileName_只取文件名部分_不让路径逃出下载目录()
    {
        var name = UpdateDownloader.SafeFileName("../../evil.exe", new Version(9, 9, 9), true);

        Assert.Equal("evil.exe", name);
        Assert.DoesNotContain("/", name);
        Assert.DoesNotContain("\\", name);
    }

    [Fact]
    public void SafeFileName_非法字符换成下划线()
    {
        var name = UpdateDownloader.SafeFileName("BiliDesk:9.9.9*setup?.exe", new Version(9, 9, 9), true);

        Assert.Equal("BiliDesk_9.9.9_setup_.exe", name);
    }

    [Fact]
    public void SafeFileName_空名字回落到带版本号的标准名()
    {
        Assert.Equal("BiliDesk-9.9.9-setup.exe",
            UpdateDownloader.SafeFileName("", new Version(9, 9, 9), true));
        Assert.Equal("BiliDesk-9.9.9-portable.7z",
            UpdateDownloader.SafeFileName(null, new Version(9, 9, 9), false));
    }

    [Fact]
    public void SafeFileName_缺扩展名时补上_否则双击没反应()
    {
        Assert.Equal("BiliDesk-2.0.2-setup.exe",
            UpdateDownloader.SafeFileName("BiliDesk-2.0.2-setup", new Version(2, 0, 2), true));
        Assert.Equal("BiliDesk-2.0.2-portable.7z",
            UpdateDownloader.SafeFileName("BiliDesk-2.0.2-portable", new Version(2, 0, 2), false));
        Assert.Equal("BiliDesk-2.0.2-portable.7z",
            UpdateDownloader.SafeFileName("BiliDesk-2.0.2-portable.7z", new Version(2, 0, 2), false));
    }

    // ==================== 进度 / 速度文案 ====================

    [Fact]
    public void PercentOf_总长未知或超界时都夹在0到100()
    {
        Assert.Equal(0, UpdateDownloader.PercentOf(10, 0));
        Assert.Equal(0, UpdateDownloader.PercentOf(-5, 100));
        Assert.Equal(50, UpdateDownloader.PercentOf(50, 100));
        Assert.Equal(100, UpdateDownloader.PercentOf(120, 100));
    }

    [Fact]
    public void FormatSpeed_按量级给单位_速度为零时不空白()
    {
        Assert.Equal("0 B/s", UpdateDownloader.FormatSpeed(0));
        Assert.Equal("0 B/s", UpdateDownloader.FormatSpeed(-1));
        Assert.Equal("512 KB/s", UpdateDownloader.FormatSpeed(512 * 1024));
        Assert.Equal("2.1 MB/s", UpdateDownloader.FormatSpeed(2.1 * 1024 * 1024));
    }

    [Fact]
    public void FormatRemaining_按秒分时给不同写法()
    {
        Assert.Equal("", UpdateDownloader.FormatRemaining(0));
        Assert.Equal("", UpdateDownloader.FormatRemaining(double.NaN));
        Assert.Equal("剩余 25 秒", UpdateDownloader.FormatRemaining(25));
        Assert.Equal("剩余 2 分 05 秒", UpdateDownloader.FormatRemaining(125));
        Assert.Equal("剩余 1 小时 03 分", UpdateDownloader.FormatRemaining(3780));
    }

    [Fact]
    public void FormatStatusLine_拼出已下载_总长_速度_剩余()
    {
        var line = UpdateDownloader.FormatStatusLine(30L * 1024 * 1024, 60L * 1024 * 1024,
            2D * 1024 * 1024, 15);

        Assert.Equal("30 MB / 60 MB · 2 MB/s · 剩余 15 秒", line);
    }

    [Fact]
    public void FormatStatusLine_总长未知时只显示已下载()
    {
        Assert.Equal("1.5 MB",
            UpdateDownloader.FormatStatusLine((long)(1.5 * 1024 * 1024), 0, 0, 0));
    }

    [Fact]
    public void BlendSpeed_首个样本直接采用_之后向新样本平滑靠拢()
    {
        Assert.Equal(100, UpdateDownloader.BlendSpeed(0, 100));
        var blended = UpdateDownloader.BlendSpeed(100, 200);
        Assert.InRange(blended, 100, 200);
        Assert.Equal(0, UpdateDownloader.BlendSpeed(0, -50));
    }

    [Fact]
    public void RemainingSeconds_按剩余字节除以速度()
    {
        Assert.Equal(10, UpdateDownloader.RemainingSeconds(0, 100, 10));
        Assert.Equal(5, UpdateDownloader.RemainingSeconds(50, 100, 10));
        Assert.Equal(0, UpdateDownloader.RemainingSeconds(100, 100, 10));
        Assert.Equal(0, UpdateDownloader.RemainingSeconds(50, 100, 0));
        Assert.Equal(0, UpdateDownloader.RemainingSeconds(50, 0, 10));
    }

    // ==================== 真实下载(本机假服务器) ====================

    private static byte[] SampleBytes(int count)
    {
        var bytes = new byte[count];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i % 251);
        return bytes;
    }

    private static string NewTempDir()
    {
        // 优先系统临时目录; 某些受限环境(如本仓库的沙箱测试宿主)不允许往 %TEMP% 建目录,
        // 那时退到测试程序集目录旁边 —— 两处都是"跑完就删", 不影响仓库内容。
        foreach (var root in new[] { Path.GetTempPath(), AppContext.BaseDirectory })
        {
            try
            {
                var dir = Path.Combine(root, "bd-update-dl-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(dir);
                return dir;
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        throw new InvalidOperationException("找不到可写的临时目录");
    }

    [Fact]
    public async Task Download_成功_写出完整文件且进度会报告()
    {
        var body = SampleBytes(512 * 1024);
        using var server = new FakeHttpServer(body);
        var dir = NewTempDir();
        var reports = new List<UpdateDownloadProgress>();

        var result = await UpdateDownloader.DownloadAsync(
            server.Url, "BiliDesk-9.9.9-setup.exe", body.Length, dir,
            new Progress<UpdateDownloadProgress>(p => reports.Add(p)), CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.False(result.Cancelled);
        var file = Path.Combine(dir, "BiliDesk-9.9.9-setup.exe");
        Assert.Equal(file, result.FilePath);
        Assert.Equal(body.Length, new FileInfo(file).Length);
        Assert.Equal(body, await File.ReadAllBytesAsync(file));
        // 下载完不留 .part
        Assert.False(File.Exists(file + ".part"));
        Assert.NotEmpty(reports);

        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Download_中途取消_立即停止并删掉临时文件()
    {
        var body = SampleBytes(4 * 1024 * 1024);
        // 每块 32KB 停 15ms ⇒ 全下完要 1.9 秒, 足够在中途按下取消
        using var server = new FakeHttpServer(body, chunkDelayMs: 15);
        var dir = NewTempDir();
        using var cts = new CancellationTokenSource();
        var firstBytes = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (p.BytesReceived > 0) firstBytes.TrySetResult(p.BytesReceived);
        });

        var download = UpdateDownloader.DownloadAsync(
            server.Url, "BiliDesk-9.9.9-setup.exe", body.Length, dir, progress, cts.Token);

        // 等真的有字节落盘再取消, 否则测的是"还没开始就取消"
        await Task.WhenAny(firstBytes.Task, Task.Delay(5000));
        Assert.True(firstBytes.Task.IsCompleted, "下载没有产生任何进度");
        cts.Cancel();

        var result = await download;

        Assert.True(result.Cancelled);
        Assert.False(result.Ok);
        Assert.Null(result.Error);
        Assert.Empty(Directory.GetFiles(dir));   // 目标和 .part 都不该留下

        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Download_服务器返回404_给出可读错误()
    {
        using var server = new FakeHttpServer(Array.Empty<byte>(), status: "404 Not Found");
        var dir = NewTempDir();

        var result = await UpdateDownloader.DownloadAsync(
            server.Url, "BiliDesk-9.9.9-setup.exe", 100, dir, null, CancellationToken.None);

        Assert.False(result.Ok);
        Assert.False(result.Cancelled);
        Assert.Contains("404", result.Error);
        Assert.Empty(Directory.GetFiles(dir));

        Directory.Delete(dir, true);
    }

    [Fact]
    public async Task Download_同尺寸文件已存在_直接复用不重下()
    {
        var dir = NewTempDir();
        var body = SampleBytes(1024);
        var file = Path.Combine(dir, "BiliDesk-9.9.9-setup.exe");
        await File.WriteAllBytesAsync(file, body);

        // 地址故意给不可用的: 只要走了网络就会失败
        var result = await UpdateDownloader.DownloadAsync(
            "http://127.0.0.1:1/never", "BiliDesk-9.9.9-setup.exe", body.Length, dir, null,
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(file, result.FilePath);

        Directory.Delete(dir, true);
    }

    /// <summary>
    /// 只认一个请求、按固定块大小吐字节的本机 HTTP 服务器(可为每块加延迟)。
    /// 用 TcpListener 而不是 HttpListener: 后者在非管理员下常要 URL ACL, 单测不能要求权限。
    /// </summary>
    private sealed class FakeHttpServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly byte[] _body;
        private readonly int _chunkDelayMs;
        private readonly string _status;
        private readonly Task _loop;

        public FakeHttpServer(byte[] body, int chunkDelayMs = 0, string status = "200 OK")
        {
            _body = body;
            _chunkDelayMs = chunkDelayMs;
            _status = status;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public string Url => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/pkg-setup.exe";

        private async Task AcceptLoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch { /* 关服务/关连接时的正常异常 */ }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    await ReadRequestHeadersAsync(stream);

                    var head = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 {_status}\r\nContent-Length: {_body.Length}\r\n" +
                        "Content-Type: application/octet-stream\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(head, _cts.Token);

                    const int chunk = 32 * 1024;
                    for (var offset = 0; offset < _body.Length; offset += chunk)
                    {
                        var count = Math.Min(chunk, _body.Length - offset);
                        await stream.WriteAsync(_body.AsMemory(offset, count), _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                        if (_chunkDelayMs > 0) await Task.Delay(_chunkDelayMs, _cts.Token);
                    }
                }
                catch { /* 客户端提前取消下载会断开连接 */ }
            }
        }

        private async Task ReadRequestHeadersAsync(NetworkStream stream)
        {
            var buffer = new byte[1024];
            var total = 0;
            while (total < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(total), _cts.Token);
                if (read == 0) return;
                total += read;
                var text = Encoding.ASCII.GetString(buffer, 0, total);
                if (text.Contains("\r\n\r\n", StringComparison.Ordinal)) return;
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); } catch { }
            try { _loop.Wait(2000); } catch { }
            _cts.Dispose();
        }
    }
}
