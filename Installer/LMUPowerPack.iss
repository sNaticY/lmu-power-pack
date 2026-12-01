#define AppName "LMU Power Pack"
#define AppExe "LMUPowerPack.App.exe"
#define WebView2Installer "MicrosoftEdgeWebView2RuntimeInstallerX64.exe"
#define HasChineseMessages FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")

[Setup]
AppId={{AA26F43F-C0D9-4BAD-A092-E0C6057BD141}
AppName={#AppName}
AppPublisher=LMU Power Pack
AppPublisherURL=https://github.com/sNaticY/lmu-power-pack
AppUpdatesURL=https://github.com/sNaticY/lmu-power-pack/releases
AppVersion={#ReleaseVersion}
VersionInfoVersion={#WindowsVersion}
DefaultDirName={localappdata}\Programs\LMUPowerPack
DefaultGroupName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
OutputBaseFilename=LMUPowerPack-{#ReleaseVersion}-win-x64-Setup
SetupIconFile={#PublishDir}\wwwroot\assets\app-icon\app.ico
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.17763
AppMutex=LMUPowerPack.App.Running
CloseApplications=no
RestartApplications=no
AllowNoIcons=yes
WizardStyle=modern
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
#if HasChineseMessages
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif

[CustomMessages]
en.DependencyError=The bundled Microsoft Edge WebView2 Runtime could not be installed. Repair WebView2 and run Setup again.
en.BackupError=Setup could not back up the existing careers.json. Check the installation folder's permissions and available space, then try again.
en.ChooseProgramDirectory=Choose a program directory outside the PowerPack player data folder.
#if HasChineseMessages
zh.DependencyError=无法安装附带的 Microsoft Edge WebView2 运行时。请修复 WebView2 后重新运行安装程序。
zh.BackupError=无法备份现有 careers.json。请检查安装目录的权限和可用空间后重试。
zh.ChooseProgramDirectory=请选择 PowerPack 玩家数据目录之外的程序目录。
#endif

[Files]
Source: "{#WebView2Dir}\{#WebView2Installer}"; Flags: dontcopy
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"

[Code]
const
  WebView2Key = 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';

function HasWebView2At(Root: Integer): Boolean;
var
  Version: String;
  PackedVersion: Int64;
begin
  Result := RegQueryStringValue(Root, WebView2Key, 'pv', Version)
    and StrToVersion(Version, PackedVersion) and (PackedVersion > 0);
end;

function HasWebView2(): Boolean;
begin
  Result := HasWebView2At(HKLM32) or HasWebView2At(HKCU);
end;

function BackupContent(): Boolean;
var
  Content, Directory, Prefix, Destination: String;
  Suffix: Integer;
begin
  Content := ExpandConstant('{app}\Content\careers.json');
  Result := True;
  if not FileExists(Content) then
    Exit;

  Directory := ExpandConstant('{app}\Content\backups');
  if not ForceDirectories(Directory) then
  begin
    Result := False;
    Exit;
  end;
  Prefix := Directory + '\careers-' + GetDateTimeString('yyyymmdd-hhnnss', '-', ':');
  Destination := Prefix + '.json.bak';
  Suffix := 0;
  while FileExists(Destination) do
  begin
    Suffix := Suffix + 1;
    Destination := Prefix + '-' + IntToStr(Suffix) + '.json.bak';
  end;
  Result := FileCopy(Content, Destination, True);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ExitCode: Integer;
  DataDirectory, ProgramDirectory: String;
begin
  Result := '';
  DataDirectory := AddBackslash(Lowercase(ExpandConstant('{localappdata}\LMUPowerPack')));
  ProgramDirectory := AddBackslash(Lowercase(ExpandFileName(ExpandConstant('{app}'))));
  if Pos(DataDirectory, ProgramDirectory) = 1 then
  begin
    Result := CustomMessage('ChooseProgramDirectory');
    Exit;
  end;

  if not HasWebView2() then
  begin
    try
      ExtractTemporaryFile('{#WebView2Installer}');
      if not Exec(ExpandConstant('{tmp}\{#WebView2Installer}'), '/silent /install',
          '', SW_HIDE, ewWaitUntilTerminated, ExitCode) or not HasWebView2() then
      begin
        Log(Format('WebView2 installer result: %d', [ExitCode]));
        Result := CustomMessage('DependencyError');
        Exit;
      end;
    except
      Log(GetExceptionMessage());
      Result := CustomMessage('DependencyError');
      Exit;
    end;
  end;

  if not BackupContent() then
    Result := CustomMessage('BackupError');
end;
