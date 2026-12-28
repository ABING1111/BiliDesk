; ============================================================
; BiliDesk 安装器 (Inno Setup 6)
;
; 前提: 先跑 发布.ps1 生成 "BiliDesk-安装器-files" (框架依赖版, 不含 .NET)。
; 本脚本把它打包成安装器, 并在安装前检测 .NET 桌面运行时 —— 10 及以上任何大版本
; 都可以(程序在 csproj 里配了 RollForward=Major, 没有运行时 10 时可直接跑在 11+ 上),
; 一个都没有才引导下载 .NET 10 桌面运行时(所以安装器本体能保持 ~30MB,
; 而不是把 55MB 的运行时硬塞进去)。
;
; 用 Inno Setup 打开本文件编译即可。
; 需要 Inno Setup 6.6+（建议 6.7+）：
;   - Windows 11 现代风格与 dynamic 浅色/深色跟随依赖 6.6+ 内置支持；
;   - 简体中文语言包随仓库放在 installer\ChineseSimplified.isl，无需手动安装到 Inno 目录。
; ============================================================
#define MyAppName "BiliDesk"
#define MyAppVersion "2.0.8"
#define MyAppPublisher "ABing"
#define MyAppExeName "BiliDesk.exe"
; 指向发布脚本生成的框架依赖目录(相对本 .iss 所在目录)
#define MySourceDir "BiliDesk-安装器-files"

[Setup]
; AppId 的字面 "{" 必须写成 "{{"(Inno 常量转义), 否则编译报 Unknown constant
AppId={{B3C9A1E4-2E6B-4A11-8B11-9F0D1C2E3A4B}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputDir=.
; 文件名用纯 ASCII: GitHub 会把非 ASCII 的资产名截掉(1.2.0 的 zip 在下载页显示成 "BiliDesk-1.2.0-.zip")
OutputBaseFilename=BiliDesk-{#MyAppVersion}-setup
; lzma2/ultra64: 64MB 字典 + 最高档, 比默认 lzma2 小 ~1.1MB (49.90→48.78MB), 编译多 ~13 秒
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern windows11 dynamic
; 仅提供简体中文一种向导语言，启动时直接进入安装向导，不再弹出语言选择框
ShowLanguageDialog=no
; 写 x64os 而不是已弃用的 x64 —— Inno 6.3+ 对 x64 会打弃用警告并自动替换成 x64os,
; 两者语义完全一致(都要求 OS 为 x64), 直接写 x64os 让编译输出干净。
; 别改成 x64compatible: 那个会允许在 ARM64 上以模拟方式安装, 而本包内含 x64 原生
; libmpv 原生库/自定义运行时, 没在 ARM64 上验证过。
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; 应用是 x64-only
PrivilegesRequired=admin
SetupIconFile=..\BiliDesk\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}

; 简体中文语言包随仓库提供（UTF-8，Inno 6.3+ 可直接读取）
[Languages]
Name: "chinesesimplified"; MessagesFile: "installer\ChineseSimplified.isl"

[Files]
; 框架依赖发布目录(不含 .NET 运行时、含根目录 libmpv-2.dll)
; 发布脚本已把 *.pdb 从载荷里清掉; Excludes 再兜底, 防止手动编译时把 1.25MB 调试符号打进去
Source: "{#MySourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent

[Code]
// ---- 检测 .NET 桌面运行时(Microsoft.WindowsDesktop.App 主版本 >= 10) ----
// 运行时安装在 {pf}\dotnet\shared\Microsoft.WindowsDesktop.App\<主版本>.x.y。
// 10 及以上都算可用: 程序在 csproj 里配了 RollForward=Major, 机器上只有更高大版本
// (如 .NET 11)时程序直接跑在上面。检测语义必须与那个 rollForward 一致 ——
// 用户装了 .NET 11 而没装 10 时程序照样能跑, 没理由拦着。
function HasWindowsDesktopAtLeast10(baseDir: String): Boolean;
var
  Rec: TFindRec;
  Name: String;
  DotPos: Integer;
  Major: Integer;
begin
  Result := False;
  if not DirExists(baseDir) then Exit;
  if FindFirst(baseDir + '\*', Rec) then
  begin
    repeat
      Name := Rec.Name;
      DotPos := Pos('.', Name);
      if DotPos > 1 then
      begin
        Major := StrToIntDef(Copy(Name, 1, DotPos - 1), 0);
        if Major >= 10 then Result := True;
      end;
    until (not FindNext(Rec)) or Result;
    FindClose(Rec);
  end;
end;

function IsDesktopRuntimeInstalled(): Boolean;
begin
  Result := HasWindowsDesktopAtLeast10(ExpandConstant('{pf}\dotnet\shared\Microsoft.WindowsDesktop.App'))
         or HasWindowsDesktopAtLeast10(ExpandConstant('{pf32}\dotnet\shared\Microsoft.WindowsDesktop.App'));
end;

function InitializeSetup(): Boolean;
var
  Url: String;
  Code: Integer;
begin
  Result := True;
  if IsDesktopRuntimeInstalled() then Exit;

  // 引导装 .NET 10(当前 LTS): .NET 8 桌面运行时 2026-11 就停止支持了, 别把新用户往 8 上引。
  // aka.ms 常链始终指向该大版本的最新补丁, 不会像"thank-you 页"URL 那样随版本下线失效。
  Url := 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';
  if MsgBox('检测到尚未安装 .NET 桌面运行时（.NET 10 或更高版本），它是本应用运行所必需的。' + #13#10 +
            '点击「是」将下载 .NET 10 桌面运行时（约 55MB），安装完成后重新运行本安装程序。',
            mbConfirmation, MB_YESNO) = IDYES then
  begin
    ShellExec('open', Url, '', '', SW_SHOW, ewNoWait, Code);
  end;
  Result := False;   // 中止安装, 等运行时装好再来
end;
