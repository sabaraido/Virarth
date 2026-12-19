; Built by installer\release.ps1: ISCC.exe /DStage=<folder> /DAppVer=<version> /DOutDir=<folder> Virarth.iss

#ifndef Stage
  #define Stage "..\bin\release\stage"
#endif
#ifndef AppVer
  #define AppVer "2.0.0"
#endif
#ifndef OutDir
  #define OutDir "..\bin\release"
#endif
#define ReleaseName "Virarth Beta 2.0 Critical Soaring"

[Setup]
AppId={{6F1C2A57-3B8E-4F0B-9C6D-5A2E7B1D4C90}
AppName=Virarth
AppVersion={#AppVer}
AppVerName={#ReleaseName}
AppPublisher=sabaraido
AppPublisherURL=https://github.com/sabaraido
DefaultDirName={autopf}\Virarth
DefaultGroupName=Virarth
DisableProgramGroupPage=yes
LicenseFile={#Stage}\LICENSE
OutputDir={#OutDir}
OutputBaseFilename=Virarth-Beta2.0-CriticalSoaring-Setup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=dialog
WizardStyle=modern
UninstallDisplayIcon={app}\Virarth.exe
UninstallDisplayName={#ReleaseName}
CloseApplications=yes
ChangesAssociations=yes
MinVersion=10.0

[Languages]
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Virarth"; Filename: "{app}\Virarth.exe"
Name: "{group}\{cm:UninstallProgram,Virarth}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\Virarth"; Filename: "{app}\Virarth.exe"; Tasks: desktopicon

[Registry]
Root: HKA; Subkey: "Software\Classes\.vrx"; ValueType: string; ValueName: ""; ValueData: "Virarth.VirtualMachine"; Flags: uninsdeletevalue
Root: HKA; Subkey: "Software\Classes\Virarth.VirtualMachine"; ValueType: string; ValueName: ""; ValueData: "Virarth 仮想マシン"; Flags: uninsdeletekey
Root: HKA; Subkey: "Software\Classes\Virarth.VirtualMachine\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\Virarth.exe,0"
Root: HKA; Subkey: "Software\Classes\Virarth.VirtualMachine\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Virarth.exe"" ""%1"""

[Run]
Filename: "{app}\Virarth.exe"; Description: "{cm:LaunchProgram,Virarth}"; Flags: nowait postinstall skipifsilent; Check: HasDesktopRuntime

[Code]
const
  RuntimeUrl = 'https://dotnet.microsoft.com/download/dotnet/9.0';

// Framework-dependent: needs the .NET 9 Desktop Runtime (x64).
function HasDesktopRuntime: Boolean;
var
  R: TFindRec;
begin
  Result := FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.WindowsDesktop.App\9.*'), R);
  if Result then FindClose(R);
end;

function InitializeSetup: Boolean;
var
  Code: Integer;
  Msg: String;
begin
  Result := True;
  if HasDesktopRuntime then Exit;
  if ActiveLanguage = 'ja' then
    Msg := 'Virarth を動かすには「.NET 9 デスクトップ ランタイム（x64）」が必要ですが、この PC には入っていません。' + #13#10#13#10 +
           'ダウンロードのページを開きますか？（Virarth のインストールはこのまま続けられます。ランタイムはあとから入れても大丈夫です）'
  else
    Msg := 'Virarth needs the .NET 9 Desktop Runtime (x64), which is not installed on this PC.' + #13#10#13#10 +
           'Open the download page? (Setup continues either way; you can install the runtime later.)';
  if MsgBox(Msg, mbConfirmation, MB_YESNO) = IDYES then
    ShellExec('open', RuntimeUrl, '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;
