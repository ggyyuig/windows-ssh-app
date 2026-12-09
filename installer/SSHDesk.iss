#ifndef AppPayload
  #define AppPayload "..\out\win-x64"
#endif
#define SetupVersion "1.1.1"

[Setup]
AppId=SSHDesk.Windows.WinUI3.89431631-C81D-4434-93CD-AD85C872E86B
AppName=SSHDesk
AppVersion={#SetupVersion}
AppVerName=SSHDesk V{#SetupVersion}
VersionInfoVersion=1.1.1.0
VersionInfoDescription=SSHDesk Windows x64 Setup
AppPublisher=ggyyuig
AppPublisherURL=https://github.com/ggyyuig/windows-ssh-app
DefaultDirName={localappdata}\Programs\SSHDesk
DefaultGroupName=SSHDesk
DisableWelcomePage=yes
DisableDirPage=yes
DisableProgramGroupPage=yes
AlwaysShowDirOnReadyPage=no
AlwaysShowGroupOnReadyPage=no
PrivilegesRequired=lowest
MinVersion=10.0.19041
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableFinishedPage=no
WizardStyle=modern
Compression=lzma2/fast
SolidCompression=yes
OutputDir=..\release\installer
OutputBaseFilename=SSHDesk-V1.1.1-Windows-x64-Setup
SetupIconFile=..\Assets\SSHDesk.ico
Uninstallable=yes
UninstallDisplayName=SSHDesk
UninstallDisplayIcon={app}\SSHDesk.exe
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Files]
Source: "{#AppPayload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\SSHDesk"; Filename: "{app}\SSHDesk.exe"; WorkingDir: "{app}"; IconFilename: "{app}\SSHDesk.exe"
Name: "{userdesktop}\SSHDesk"; Filename: "{app}\SSHDesk.exe"; WorkingDir: "{app}"; IconFilename: "{app}\SSHDesk.exe"; Check: not WizardNoIcons

[Messages]
SetupAppTitle=SSHDesk 安装程序
ButtonInstall=安装(&I)
ButtonFinish=完成(&F)
ButtonCancel=取消
WizardReady=安装 SSHDesk
ReadyLabel1=SSHDesk 将安装到当前 Windows 用户，不需要管理员权限。
ReadyLabel2a=点击「安装」继续。已有服务器配置不会被覆盖。
WizardInstalling=正在安装
InstallingLabel=正在安装 SSHDesk，请稍候。
StatusExtractFiles=正在复制程序文件...
FinishedHeadingLabel=SSHDesk 安装完成
FinishedLabel=可以从桌面或开始菜单打开 SSHDesk。卸载入口在「设置 → 应用 → 已安装的应用」。
ConfirmUninstall=卸载 %1？已有服务器配置会保留。
UninstalledAll=%1 已卸载。服务器配置未删除。

[Code]
const
  RuntimePath = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function HasRuntimeEntry(RootKey: Integer): Boolean;
var
  Version: String;
begin
  Result := RegQueryStringValue(RootKey, RuntimePath, 'pv', Version);
  if Result then
    Result := (Version <> '') and (Version <> '0.0.0.0');
end;

function InitializeSetup(): Boolean;
begin
  Result := HasRuntimeEntry(HKLM32) or HasRuntimeEntry(HKCU32) or HasRuntimeEntry(HKCU64);
  if not Result then
  begin
    Log('Microsoft Edge WebView2 Runtime not detected.');
    if not WizardSilent then
      SuppressibleMsgBox('需要 Microsoft Edge WebView2 Runtime。请先从 Microsoft 官网安装 Evergreen Runtime，然后重新运行本安装程序。', mbError, MB_OK, IDOK);
  end;
end;
