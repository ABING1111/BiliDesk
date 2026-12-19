using System;
using System.Linq;
using System.Text.Json;
using BiliDesk.Services;
using Xunit;

namespace BiliDesk.Tests;

/// <summary>
/// Release JSON 里的 assets 解析, 以及 Atom 备用源"按发版约定拼地址"那条兜底路径。
/// 这些字段缺失/变形会让整条检查更新失败, 必须安静地退化成"没有可下载的候选"。
/// </summary>
public class UpdateAssetTests
{
    private static JsonElement Release(string json) => JsonDocument.Parse(json).RootElement;

    private const string FullRelease = """
{
  "tag_name": "v9.9.9",
  "assets": [
    {
      "name": "BiliDesk-9.9.9-setup.exe",
      "size": 41000000,
      "browser_download_url": "https://github.com/ABING1111/BiliDesk/releases/download/v9.9.9/BiliDesk-9.9.9-setup.exe"
    },
    {
      "name": "BiliDesk-9.9.9-portable.zip",
      "size": 120000000,
      "browser_download_url": "https://github.com/ABING1111/BiliDesk/releases/download/v9.9.9/BiliDesk-9.9.9-portable.zip"
    }
  ]
}
""";

    [Fact]
    public void ParseAssets_读出名字_大小_地址()
    {
        var assets = UpdateChecker.ParseAssets(Release(FullRelease));

        Assert.Equal(2, assets.Count);
        Assert.Equal("BiliDesk-9.9.9-setup.exe", assets[0].Name);
        Assert.Equal(41000000, assets[0].Size);
        Assert.Contains("/download/v9.9.9/BiliDesk-9.9.9-setup.exe", assets[0].Url);
    }

    [Fact]
    public void ParseAssets_套更新镜像()
    {
        var assets = UpdateChecker.ParseAssets(Release(FullRelease), "https://gh-proxy.com/");

        Assert.Equal(2, assets.Count);
        Assert.StartsWith("https://gh-proxy.com/https://github.com/", assets[0].Url);
    }

    [Fact]
    public void ParseAssets_没有assets字段时返回空而不是抛异常()
    {
        Assert.Empty(UpdateChecker.ParseAssets(Release("""{ "tag_name": "v9.9.9" }""")));
        Assert.Empty(UpdateChecker.ParseAssets(Release("""{ "assets": [] }""")));
        Assert.Empty(UpdateChecker.ParseAssets(Release("""{ "assets": "oops" }""")));
    }

    [Fact]
    public void ParseAssets_跳过缺名字或缺地址的条目()
    {
        var assets = UpdateChecker.ParseAssets(Release("""
{
  "assets": [
    { "name": "", "size": 1, "browser_download_url": "https://x/1" },
    { "name": "a.exe", "size": 1 },
    { "name": "ok-setup.exe", "browser_download_url": "https://x/2" }
  ]
}
"""));

        var asset = Assert.Single(assets);
        Assert.Equal("ok-setup.exe", asset.Name);
        Assert.Equal(0, asset.Size);   // size 缺失按"未知"处理, 进度条改用响应头
    }

    [Fact]
    public void ParseAssets_size不是数字时按未知处理()
    {
        var assets = UpdateChecker.ParseAssets(Release("""
{
  "assets": [
    { "name": "a-setup.exe", "size": "big", "browser_download_url": "https://x/2" }
  ]
}
"""));

        Assert.Equal(0, Assert.Single(assets).Size);
    }

    [Fact]
    public void BuildConventionalAssets_按发版约定拼出安装器与便携包()
    {
        var version = new Version(9, 9, 9);
        var assets = UpdateChecker.BuildConventionalAssets("v9.9.9", version);

        // 三件: 安装器 + 完整便携包(带内置字体) + 精简便携包(不嵌字体)
        Assert.Equal(3, assets.Count);
        Assert.Equal("BiliDesk-9.9.9-setup.exe", assets[0].Name);
        Assert.EndsWith("/releases/download/v9.9.9/BiliDesk-9.9.9-setup.exe", assets[0].Url);
        Assert.Equal("BiliDesk-9.9.9-portable.zip", assets[1].Name);
        Assert.Equal("BiliDesk-9.9.9-portable-lite.zip", assets[2].Name);
        Assert.EndsWith("/releases/download/v9.9.9/BiliDesk-9.9.9-portable-lite.zip", assets[2].Url);

        // 挑出来的应当是安装器 —— 与真实发版(发布.ps1 + installer.iss)一致
        Assert.Equal("BiliDesk-9.9.9-setup.exe", UpdateDownloader.PickAsset(assets)!.Name);
        // 便携版/精简版各自只拿自己的包, 不能互相串台
        Assert.Equal("BiliDesk-9.9.9-portable.zip",
            UpdateDownloader.PickAsset(assets, UpdateDistribution.Portable)!.Name);
        Assert.Equal("BiliDesk-9.9.9-portable-lite.zip",
            UpdateDownloader.PickAsset(assets, UpdateDistribution.PortableLite)!.Name);
    }

    [Fact]
    public void BuildConventionalAssets_tag缺失时用v加版本号()
    {
        var assets = UpdateChecker.BuildConventionalAssets(null, new Version(9, 9, 9));

        Assert.EndsWith("/releases/download/v9.9.9/BiliDesk-9.9.9-setup.exe", assets[0].Url);
    }

    [Fact]
    public void BuildConventionalAssets_套更新镜像()
    {
        var assets = UpdateChecker.BuildConventionalAssets("v9.9.9", new Version(9, 9, 9),
            "https://gh-proxy.com/");

        Assert.StartsWith("https://gh-proxy.com/https://github.com/", assets[0].Url);
    }
}
