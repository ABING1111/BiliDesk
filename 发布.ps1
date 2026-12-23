# BiliDesk 发布脚本
#
# 一次产出三套(2026-12-19 起; 之前是两套):
#   1) 完整便携版(7z): 自包含 + 单文件压缩 + **内置字体**(抖音美好体/HarmonyOS Sans SC) —— 解压即用;
#   2) 精简便携版(7z): 同 1 但 -p:EmbedFonts=false, **不嵌 26MB 内置字体**, 默认回落系统字体(微软雅黑) ——
#      体积小 ~12MB; 两份便携包只差这一点, 安装器与完整便携版观感一致;
#   3) 安装器载荷: 框架依赖(只含 app + libmpv) + 内置字体 —— 配 Publish\installer.iss 打 Inno 安装包,
#      .NET 桌面运行时(10+)由安装器检测、全无时引导下载(见 installer.iss 的 [Code];
#      程序在 csproj 配了 RollForward=Major, 只有 .NET 10+ 也能跑)。
#
# 产物统一落在仓库根的 Publish\ (installer.iss 就在那里, 它的相对路径按同级目录写):
#   Publish\BiliDesk-便携版\            Publish\BiliDesk-便携版-精简\
#   Publish\BiliDesk-安装器-files\
#   Publish\BiliDesk-<ver>-portable.7z         (完整便携版, LZMA2 固实压缩)
#   Publish\BiliDesk-<ver>-portable-lite.7z    (精简便携版, LZMA2 固实压缩)
#   便携包需要 7-Zip (7z.exe; PATH 或默认安装目录); 7z 比 zip/Deflate 每包小 ~19MB
#   三套产物都会带 LICENSE 与 THIRD-PARTY-NOTICES.md (libmpv/FFmpeg 许可与源码获取方式)；
#   安装器载荷里的文件会被 Publish\installer.iss 一并收进 setup.exe。
# (2026-10-03 由 "Pulish" 更正为 "Publish" —— 这是拼写错误, 目录、脚本、.gitignore、.iss 一起改。)
#
# 用法(在仓库根目录):
#   powershell -ExecutionPolicy Bypass -File 发布.ps1 [-Version 1.6.3]
#
# 注意: 这里的默认版本号要跟 App.AppVersion / csproj 的 <Version> / installer.iss 的
# MyAppVersion 一起改 —— 它只决定 7z 的文件名, 不参与程序内部显示。
param([string]$Version = "2.0.7", [switch]$FixIntegrity)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $MyInvocation.MyCommand.Path
$Out = Join-Path $Root "Publish"
$PortableDir = Join-Path $Out "BiliDesk-便携版"
$PortableLiteDir = Join-Path $Out "BiliDesk-便携版-精简"
$InstallerDir = Join-Path $Out "BiliDesk-安装器-files"

# Publish 根目录只建不清理: 里面还放着 installer.iss, 任何 Remove-Item Publish\* 都会连带删掉它。
if (-not (Test-Path $Out)) { New-Item -ItemType Directory -Path $Out -Force | Out-Null }

# ============================================================
# ★★★ 两个**产物目录**必须先清空 —— 2026-11-02 的事故就是漏了这一步
#
# dotnet publish -o 不是"干净输出": 它在原有目录上增量复制, 判据是"源文件更新才覆盖"。
# .NET 8 → .NET 10 升级后, 目录里留着 .NET 8 的 WPF 原生库
# (wpfgfx_cor3.dll / PresentationNative_cor3.dll / PenImc_cor3.dll, 文件版本 8.0.x),
# 它们的修改时间恰好比 .NET 10 运行时包里那几份**更晚** ⇒ 复制一直被跳过, 于是一直留在原地。
# 而单文件发布**不打包 WPF 原生库**(它们就是散在 exe 旁边的), 于是 .NET 10 的托管代码去调
# .NET 8 的 PresentationNative_cor3.dll 里根本不存在的导出 LsDisableSpecialCharacterLigature:
#     System.EntryPointNotFoundException: Entry point was not found.
#     at MS.Internal.WindowsBase.NativeMethodsSetLastError.LsDisableSpecialCharacterLigature(...)
#     at System.Windows.Interop.HwndTarget..ctor(...)   ← 首个窗口一显示就炸
# 1.5.1 便携版就是这么发出去的(1.5.0 同样中招)。清目录, 再配合下面第 3 步的版本校验。
# ============================================================
foreach ($dir in @($PortableDir, $PortableLiteDir, $InstallerDir)) {
    if (Test-Path $dir) { Remove-Item $dir -Recurse -Force }
}

Write-Host "== 1/6 完整便携版(自包含 + 压缩 + 内置字体) =="
dotnet publish (Join-Path $Root "BiliDesk\BiliDesk.csproj") -c Release -r win-x64 `
    --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -o $PortableDir
if ($LASTEXITCODE -ne 0) { throw "完整便携版发布失败" }

Write-Host "== 2/6 精简便携版(自包含 + 压缩, 不嵌内置字体) =="
# -p:EmbedFonts=false: csproj 里 Assets\Fonts 的 Resource 不嵌进程序集, 编译期常量 NO_BUILTIN_FONTS 让
# UiFont 的默认栈/文案回落系统字体。其余与完整便携版完全一致。
dotnet publish (Join-Path $Root "BiliDesk\BiliDesk.csproj") -c Release -r win-x64 `
    --self-contained true -p:PublishSingleFile=true -p:EnableCompressionInSingleFile=true `
    -p:EmbedFonts=false -o $PortableLiteDir
if ($LASTEXITCODE -ne 0) { throw "精简便携版发布失败" }

Write-Host "== 3/6 安装器载荷(依赖 .NET 10+ 桌面运行时, 带内置字体) =="
dotnet publish (Join-Path $Root "BiliDesk\BiliDesk.csproj") -c Release -r win-x64 `
    --self-contained false -p:PublishSingleFile=false `
    -o $InstallerDir
if ($LASTEXITCODE -ne 0) { throw "安装器载荷发布失败" }

Write-Host "== 3.4/6 补齐单文件版漏出的原生库(libmpv-2.dll / runtimes) =="
# 新版 .NET SDK 的单文件捆绑任务会把 libmpv-2.dll 从发布目录排除(告警 NETSDK1236),
# runtimes\win-x64\native\WebView2Loader.dll 也可能不落盘; 但播放器靠 P/Invoke 加载 exe 旁的 libmpv-2.dll,
# 漏了就会一直「正在缓冲」。从非单文件的安装器载荷目录原样补齐并做强校验。
foreach ($pdir in @($PortableDir, $PortableLiteDir)) {
    Copy-Item (Join-Path $InstallerDir "libmpv-2.dll") (Join-Path $pdir "libmpv-2.dll") -Force
    Copy-Item (Join-Path $InstallerDir "runtimes") $pdir -Recurse -Force
}
foreach ($dir in @($PortableDir, $PortableLiteDir, $InstallerDir)) {
    if (-not (Test-Path (Join-Path $dir "libmpv-2.dll"))) { throw "产物缺少 libmpv-2.dll: $dir" }
}

Write-Host "== 3.5/6 拷贝 LICENSE 与第三方组件声明到三套产物 =="
# 分发 libmpv(及内置字体)必须随附许可与源码获取方式, 详见 docs\third-party-notices.md
$Notice = Join-Path $Root "docs\third-party-notices.md"
if (-not (Test-Path $Notice)) { throw "缺少 docs\third-party-notices.md" }
foreach ($dir in @($PortableDir, $PortableLiteDir, $InstallerDir)) {
    Copy-Item (Join-Path $Root "LICENSE") (Join-Path $dir "LICENSE") -Force
    Copy-Item $Notice (Join-Path $dir "THIRD-PARTY-NOTICES.md") -Force
}

# 发布产物不带调试符号: BiliDesk.pdb(~1.25MB) 对用户无用, 却会进 zip 和安装器 —— 三套一起清掉
# (Publish\installer.iss 的 [Files] 另有 Excludes: "*.pdb" 兜底, 防止手动编译时混进去)。
foreach ($dir in @($PortableDir, $PortableLiteDir, $InstallerDir)) {
    Get-ChildItem $dir -Recurse -Filter *.pdb -File | Remove-Item -Force
}

Write-Host "== 4/6 校验 WPF 原生库版本(防旧 .NET 残留混进包) =="
# 只查 WPF 那三个 dll: 它们的文件版本大版本号必须等于 app 目标框架的大版本(net10.0 → 10)。
# D3DCompiler_47_cor3.dll 是 Windows SDK 的、vcruntime140_cor3.dll 是 VC 运行时的,
# 版本号与 .NET 无关, 排除在外。
$tfm = ([xml](Get-Content (Join-Path $Root "BiliDesk\BiliDesk.csproj") -Raw -Encoding UTF8)).Project.PropertyGroup |
       ForEach-Object { $_.TargetFramework } | Where-Object { $_ } | Select-Object -First 1
if (-not ($tfm -match '^net(\d+)\..*$')) { throw "无法从 csproj 读出 TargetFramework: $tfm" }
$expectedMajor = [int]$Matches[1]
$wpfNative = @("wpfgfx_cor3.dll", "PresentationNative_cor3.dll", "PenImc_cor3.dll")
foreach ($pdir in @($PortableDir, $PortableLiteDir)) {
    foreach ($dll in Get-ChildItem (Join-Path $pdir "*_cor3.dll") | Where-Object { $_.Name -in $wpfNative }) {
        $major = 0
        if ($dll.VersionInfo.FileVersion -match '^\s*(\d+)') { $major = [int]$Matches[1] }
        if ($major -ne $expectedMajor) {
            $msg = "便携版里 $($dll.Name) 是 $($dll.VersionInfo.FileVersion), 与 $tfm 不符 —— " +
                   "输出目录混进了旧 .NET 的残留, 这种包发出去会启动即报 EntryPointNotFoundException。"
            throw $msg
        }
        Write-Host ("  {0,-28} {1}  ({2})" -f $dll.Name, $dll.VersionInfo.FileVersion, (Split-Path $pdir -Leaf))
    }
}

# ============================================================
# ★★★ 4/5 把产物从 Low 完整性提回 Medium —— **不做这一步, 发出去的包全是坏的**
#
# 为什么需要: 本机(DSH 沙箱)会给**工作区内**新建的文件打 Low 完整性标签
# (`Mandatory Label\Low Mandatory Level`)。带这个标签的 exe 一旦被跑起来,
# 进程就以**低完整性**运行, 于是:
#   ① 读不了机器级证书存储 ⇒ libmpv(curl) 无法校验 B 站证书 ⇒ **视频一帧都放不出**
#      (表现:"视频播放出错, 请检查网络或尝试其他清晰度")。
#      ★ 这正是"bin\Debug 下播放正常、便携版却放不出"的原因 —— 那个目录是 Medium
#        (2026-10-11 修过一次, 见长期记忆)。
#   ② Inno 安装包更直接: 它以低完整性运行, 连在 %TEMP% 下建自己的工作目录都被拒
#      ⇒ 报 `Setup was unable to create the directory "...\Temp\is-XXXX.tmp". Error 5: 拒绝访问。`
#
# 少了它, 本地怎么测都是好的, 只有用户拿到包才会炸 —— 2026-10-17 一次性踩掉
# "便携版放不出视频 + 安装包打不开"两件事, 就是这个原因。
#
# ★ 必须对**目录**递归设(-T), 不能只设文件: 目录本身带 Low 时, 之后新写进去的文件
#   (紧接着 ISCC 生成的 setup.exe)会**继承 Low**, 于是又白干了。
# ★ 顺序必须在"打包 zip / 编译安装器"**之前**, 否则后一步产出的文件又变成 Low。
# ★ 这条在 CI 或别的机器上跑是无害的空操作(那些文件本来就不是 Low)。
# ============================================================
Write-Host "== 5/6 提回 Medium 完整性(修 Low 标签导致的放不出视频 / 安装包打不开) =="
icacls $Out /setintegritylevel Medium /T /C | Out-Null

# ★★★ 注意: 这一步**管不到**稍后由 ISCC 生成的 setup.exe。
#   ISCC 在 Publish\ 下新建的 exe 没有显式完整性标签(只继承目录的 ACE),
#   而 `icacls <文件>` 查不到标签行时看起来像"没问题", 实际要靠父目录兜底。
#   2026-11-07 连续两次发布都发现 setup.exe 缺标签, 所以这里在脚本末尾**再补一次**
#   (见文件最后的 "6/6")。宁可多跑一条无害的命令, 也不要发一个可能打不开的安装包。

Write-Host "== 6/6 打包两个便携版 (7z / LZMA2 固实压缩) =="
# 文件名用纯 ASCII: GitHub 会把非 ASCII 的资产名截掉(1.2.0 的 zip 在下载页显示成 "BiliDesk-1.2.0-.zip")
# 2026-12-19 起便携包由 zip(Deflate) 改为 7z(LZMA2): libmpv-2.dll(123MB) 用 Deflate 只压到 ~48MB,
# 7z 能压到 ~35MB, 每包小 ~19MB。Windows 11 资源管理器可直接解压, Windows 10 需 7-Zip/WinRAR 等。
$SevenZip = $null
$cmd7z = Get-Command 7z.exe -ErrorAction SilentlyContinue
if ($cmd7z) { $SevenZip = $cmd7z.Source }
if (-not $SevenZip) {
    foreach ($cand in @("C:\Program Files\7-Zip\7z.exe", "C:\Program Files (x86)\7-Zip\7z.exe")) {
        if (Test-Path $cand) { $SevenZip = $cand; break }
    }
}
if (-not $SevenZip) { throw "缺少 7-Zip (7z.exe): 便携包改用 .7z/LZMA2 打包, 请安装 7-Zip 或把 7z.exe 加入 PATH" }

$arc = Join-Path $Out "BiliDesk-$Version-portable.7z"
foreach ($stale in @($arc, (Join-Path $Out "BiliDesk-$Version-portable.zip"))) {
    if (Test-Path $stale) { Remove-Item $stale -Force }
}
& $SevenZip a -t7z -mx=9 -mmt=on $arc (Join-Path $PortableDir "*") | Out-Null
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $arc)) { throw "完整便携版 7z 打包失败" }

$arcLite = Join-Path $Out "BiliDesk-$Version-portable-lite.7z"
foreach ($stale in @($arcLite, (Join-Path $Out "BiliDesk-$Version-portable-lite.zip"))) {
    if (Test-Path $stale) { Remove-Item $stale -Force }
}
& $SevenZip a -t7z -mx=9 -mmt=on $arcLite (Join-Path $PortableLiteDir "*") | Out-Null
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $arcLite)) { throw "精简便携版 7z 打包失败" }

Write-Host ""
Write-Host "完成:"
Write-Host "  完整便携版目录 : $PortableDir"
Write-Host "  完整便携版 7z   : $arc"
Write-Host "  精简便携版目录 : $PortableLiteDir"
Write-Host "  精简便携版 7z   : $arcLite"
Write-Host "  安装器载荷      : $InstallerDir"
Write-Host "  下一步     : 用 Inno Setup 编译 Publish\installer.iss (载荷目录与它同级)"
Write-Host ""
Write-Host "★ 编译完安装器后, 记得再跑一次(ISCC 新建的 setup.exe 不带完整性标签):"
Write-Host "    powershell -ExecutionPolicy Bypass -File 发布.ps1 -FixIntegrity"
Write-Host ""

# ============================================================
# 独立开关: 只给 Publish\ 下**所有文件**补一次 Medium 完整性。
#
# 为什么需要单独一个入口: setup.exe 是 ISCC 在发布脚本**跑完之后**才生成的,
# 上面 4/5 那一步根本覆盖不到它。2026-11-07 连续两次发布都发现 setup.exe
# 缺显式标签(靠父目录兜底才没出事), 所以留一个可以随时补跑的命令。
# ============================================================
if ($FixIntegrity) {
    Write-Host "== 补完整性标签(Publish\ 下全部文件) =="
    icacls $Out /setintegritylevel Medium /T /C | Out-Null
    foreach ($f in Get-ChildItem $Out -Filter *.exe) {
        icacls $f.FullName /setintegritylevel Medium | Out-Null
        Write-Host ("  {0}" -f $f.Name)
    }
    Write-Host "完成。"
}
