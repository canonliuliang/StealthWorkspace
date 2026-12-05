; Stealth 私密浏览器 — Official Windows Installer Script (Inno Setup 6)
; Per-user Medium-Integrity install under {localappdata}\StealthWorkspace\App
; Preserves encrypted vault and preferences in {localappdata}\StealthWorkspace\Data across upgrades.

#ifndef AppVersion
  #define AppVersion "RC3.4.0"
#endif
#ifndef AppNumericVersion
  #define AppNumericVersion "0.3.4.0"
#endif
#ifndef AppArch
  #define AppArch "x64"
#endif
#ifndef SourceDir
  #error "SourceDir must be provided via /DSourceDir=..."
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\installers"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "Stealth-Setup-" + AppVersion + "-win-" + AppArch
#endif

[Setup]
AppId={{B3F21B98-5B24-4B7E-9A41-69A87E884E11}
AppName=Stealth 私密浏览器
AppVersion={#AppVersion}
AppVerName=Stealth 私密浏览器 {#AppVersion}
AppPublisher=canonliuliang
AppPublisherURL=https://canonliuliang.github.io/StealthWorkspace/
AppSupportURL=https://github.com/canonliuliang/StealthWorkspace/issues
AppUpdatesURL=https://github.com/canonliuliang/StealthWorkspace/releases
VersionInfoVersion={#AppNumericVersion}
VersionInfoProductName=Stealth 私密浏览器
VersionInfoProductVersion={#AppNumericVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoDescription=Stealth 私密浏览器安装程序 ({#AppArch})
DefaultDirName={localappdata}\StealthWorkspace\App
UsePreviousAppDir=yes
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
AppMutex=Local\StealthWorkspace.Instance.v1
CloseApplications=yes
RestartApplications=no
SetupIconFile=..\Assets\AppIcon.ico
UninstallDisplayIcon={app}\StealthWorkspace.exe
UninstallDisplayName=Stealth 私密浏览器
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
DisableWelcomePage=no
ShowLanguageDialog=no
#if AppArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif

[Languages]
Name: "zhcn"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupAppTitle=安装 Stealth 私密浏览器
SetupWindowTitle=安装 — Stealth 私密浏览器 {#AppVersion}
UninstallAppTitle=卸载 Stealth 私密浏览器
UninstallAppFullTitle=卸载 Stealth 私密浏览器 {#AppVersion}
ButtonBack=< 上一步
ButtonNext=下一步 >
ButtonInstall=立即安装
ButtonFinish=完成
ButtonCancel=取消
ButtonYes=是(&Y)
ButtonNo=否(&N)
ButtonOK=确定
WelcomeLabel1=欢迎安装 Stealth 私密浏览器
WelcomeLabel2=本程序将在你的 Windows 账户下安装 Stealth 私密浏览器 {#AppVersion}（无需管理员权限）。%n%n如已安装旧版本，本次升级将自动保留加密保险箱、收藏夹与偏好设置。
WizardSelectDir=选择安装位置
SelectDirDesc=选择 Stealth 私密浏览器的程序目录。
SelectDirLabel3=安装程序将把 Stealth 私密浏览器安装到以下文件夹：
SelectDirBrowseLabel=若要继续，请单击“下一步”。若要选择其他文件夹，请单击“浏览”。
ButtonBrowse=浏览(&R)...
WizardSelectTasks=选择附加任务
SelectTasksDesc=配置快捷方式选项。
SelectTasksLabel2=选择安装 Stealth 私密浏览器时要执行的附加任务：
WizardReady=准备安装
ReadyLabel1=安装程序已准备好在你的电脑上安装 Stealth 私密浏览器。
ReadyLabel2a=单击“安装”开始安装；若要检查或更改任何设置，请单击“上一步”。
WizardPreparing=正在准备安装
WizardInstalling=正在安装
InstallingLabel=正在安装 Stealth 私密浏览器，请稍候…
FinishedHeadingLabel=Stealth 私密浏览器安装完成
FinishedLabelNoIcons=安装程序已完成 Stealth 私密浏览器的安装。
FinishedLabel=安装程序已完成 Stealth 私密浏览器的安装。你可以通过桌面或开始菜单快捷方式启动应用。
ClickFinish=单击“完成”退出安装程序。
SetupAppRunningError=检测到 Stealth 私密浏览器正在运行。%n%n请先关闭正在运行的窗口，然后单击“确定”继续，或单击“取消”退出安装。
UninstallAppRunningError=检测到 Stealth 私密浏览器正在运行。%n%n请先关闭正在运行的窗口，然后单击“确定”继续，或单击“取消”退出卸载。
ConfirmUninstall=确定要从当前账户卸载 Stealth 私密浏览器吗？%n%n卸载完成后，系统将单独询问是否保留加密保险箱与收藏数据。
UninstalledAll=已成功卸载 Stealth 私密浏览器。
UninstalledMost=Stealth 私密浏览器卸载完成，但部分文件未能移除，如有需要可手动删除。
ExitSetupTitle=退出安装程序
ExitSetupMessage=安装尚未完成。如果现在退出，Stealth 私密浏览器将不会安装。%n%n确定要退出安装程序吗？

[CustomMessages]
zhcn.CreateDesktopIcon=创建桌面快捷方式
zhcn.LaunchAfterInstall=启动 Stealth 私密浏览器
zhcn.AdditionalShortcuts=快捷方式：
zhcn.WebView2MissingTitle=提示：未检测到 Microsoft Edge WebView2 运行时
zhcn.WebView2MissingBody=Stealth 的内置隐私浏览器依赖 Windows 自带的 Microsoft Edge WebView2 运行时。当前系统似乎尚未安装该组件。%n%n你可以继续完成安装；如首次启动网页标签时提示缺少运行时，请从微软官网安装“Evergreen Bootstrapper”。
zhcn.UninstallDeleteVault=是否同时删除本机保存的加密保险箱、收藏夹和设置？%n%n位置：%1%n%n• 选择“否”（默认推荐）：保留全部加密数据，下次重装后可直接恢复。%n• 选择“是”：永久删除本机加密保险箱与收藏数据（不可恢复）。

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalShortcuts}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Stealth 私密浏览器"; Filename: "{app}\StealthWorkspace.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\AppIcon.ico"; Comment: "打开 Stealth 私密浏览器与加密媒体工作台"
Name: "{autodesktop}\Stealth 私密浏览器"; Filename: "{app}\StealthWorkspace.exe"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\AppIcon.ico"; Comment: "打开 Stealth 私密浏览器与加密媒体工作台"; Tasks: desktopicon

[Run]
Filename: "{app}\StealthWorkspace.exe"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent

[Code]
function HasWebView2Runtime(): Boolean;
var
  Version: String;
begin
  Result := False;
  if RegQueryStringValue(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0') then
  begin
    Result := True;
    Exit;
  end;
  if RegQueryStringValue(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0') then
  begin
    Result := True;
    Exit;
  end;
  if RegQueryStringValue(HKCU, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}', 'pv', Version) and (Version <> '') and (Version <> '0.0.0.0') then
  begin
    Result := True;
    Exit;
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  if (not WizardSilent) and (not HasWebView2Runtime()) then
  begin
    SuppressibleMsgBox(
      ExpandConstant('{cm:WebView2MissingBody}'),
      mbInformation,
      MB_OK,
      IDOK
    );
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
  UpdatesDir: String;
  PromptText: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    UpdatesDir := ExpandConstant('{localappdata}\StealthWorkspace\Updates');
    if DirExists(UpdatesDir) then
      DelTree(UpdatesDir, True, True, True);

    DataDir := ExpandConstant('{localappdata}\StealthWorkspace\Data');
    if (not UninstallSilent) and DirExists(DataDir) then
    begin
      PromptText := FmtMessage(ExpandConstant('{cm:UninstallDeleteVault}'), [DataDir]);
      if MsgBox(PromptText, mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
