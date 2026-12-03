#define MyAppName "RigMD"
#define MyAppVersion "0.2.24"
#define MyAppPublisher "RigMD"
#define MyAppExeName "RigMD.Desktop.exe"

#ifndef DesktopPublishDirectory
  #define DesktopPublishDirectory "..\backend-dotnet\RigMD.Desktop\bin\Release\net10.0-windows10.0.19041.0\win-x64\publish"
#endif
#ifndef ApiPublishDirectory
  #define ApiPublishDirectory "..\backend-dotnet\RigMD.Api\bin\Release\net10.0-windows10.0.19041.0\win-x64\publish"
#endif
#ifndef CpuSensorSourceDirectory
  #define CpuSensorSourceDirectory "output\dependencies"
#endif

[Setup]
AppId={{9A9D9ED6-7B03-4C84-8A3D-8F6E6A2E6B1D}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
VersionInfoVersion={#MyAppVersion}.0
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\RigMD
DefaultGroupName=RigMD
DisableProgramGroupPage=yes
PrivilegesRequired=admin
MinVersion=10.0.19041
ArchitecturesAllowed=x64compatible
OutputBaseFilename=RigMD-Setup
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=output
SetupIconFile=assets\rigmd-logo.ico
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
UninstallDisplayName=RigMD
UninstallDisplayIcon={app}\Desktop\RigMD.Desktop.exe
; Discard prior uninstall logs that contain the recursive application-directory deletion.
UninstallLogMode=overwrite
SetupLogging=yes
CloseApplications=yes
RestartApplications=no

[InstallDelete]
Type: files; Name: "{app}\Api\*.sys"
Type: files; Name: "{app}\Desktop\*.sys"
Type: files; Name: "{app}\Desktop\uninstall.bat"; Check: IsLegacyUninstallBatch('{app}\Desktop\uninstall.bat')
Type: files; Name: "{app}\uninstall.bat"; Check: IsLegacyUninstallBatch('{app}\uninstall.bat')
Type: files; Name: "{app}\uninstall-rigmd.ps1"; Check: IsLegacyUninstallScript

[Files]
Source: "{#DesktopPublishDirectory}\*"; \
    DestDir: "{app}\Desktop"; \
    Excludes: "*.pdb,*.sys,appsettings.Development.json,appsettings.Development.example.json,appsettings.Local.json,appsettings.*.local.json,secrets.json,.env*,*.db,*.db-shm,*.db-wal,cloud-account.bin,*.user"; \
    Flags: ignoreversion recursesubdirs createallsubdirs

Source: "{#ApiPublishDirectory}\*"; \
    DestDir: "{app}\Api"; \
    Excludes: "*.pdb,*.sys,appsettings.Development.json,appsettings.Development.example.json,appsettings.Local.json,appsettings.*.local.json,secrets.json,.env*,*.db,*.db-shm,*.db-wal,cloud-account.bin,*.user"; \
    Flags: ignoreversion recursesubdirs createallsubdirs

Source: "CPU-SENSORS.md"; DestDir: "{app}\Support"; Flags: ignoreversion
Source: "licenses\*.txt"; DestDir: "{app}\Support\Licenses"; Flags: ignoreversion
Source: "{#CpuSensorSourceDirectory}\LibreHardwareMonitor-0.9.6-source.zip"; DestDir: "{app}\Support\Sources"; Flags: ignoreversion
Source: "{#CpuSensorSourceDirectory}\PawnIO-Modules-0.1.6-source.zip"; DestDir: "{app}\Support\Sources"; Flags: ignoreversion

[Tasks]
Name: "desktopicon"; \
    Description: "Create a desktop shortcut"; \
    GroupDescription: "Additional shortcuts:"; \
    Flags: unchecked

[Icons]
Name: "{autoprograms}\RigMD\RigMD"; \
    Filename: "{app}\Desktop\RigMD.Desktop.exe"; \
    WorkingDir: "{app}\Desktop"; \
    IconFilename: "{app}\Desktop\RigMD.Desktop.exe"

Name: "{autoprograms}\RigMD\Uninstall RigMD"; \
    Filename: "{uninstallexe}"; \
    WorkingDir: "{app}"; \
    IconFilename: "{app}\Desktop\RigMD.Desktop.exe"

Name: "{app}\Desktop\Uninstall RigMD"; \
    Filename: "{uninstallexe}"; \
    WorkingDir: "{app}"; \
    IconFilename: "{app}\Desktop\RigMD.Desktop.exe"

Name: "{autodesktop}\RigMD"; \
    Filename: "{app}\Desktop\RigMD.Desktop.exe"; \
    WorkingDir: "{app}\Desktop"; \
    Tasks: desktopicon

[Run]
Filename: "{app}\Desktop\RigMD.Desktop.exe"; \
    Description: "Launch RigMD"; \
    WorkingDir: "{app}\Desktop"; \
    Flags: nowait postinstall skipifsilent runascurrentuser

[Code]
function IsLegacyUninstaller(FileName, WindowsHash, GitHash: String): Boolean;
var
  ActualHash: String;
begin
  FileName := ExpandConstant(FileName);
  Result := False;
  if FileExists(FileName) then
  begin
    ActualHash := GetSHA256OfFile(FileName);
    Result := (CompareText(ActualHash, WindowsHash) = 0) or (CompareText(ActualHash, GitHash) = 0);
  end;
end;

function IsLegacyUninstallBatch(FileName: String): Boolean;
begin
  Result := IsLegacyUninstaller(FileName,
    '0059A72453CD5B73D3F81E8BD563BC0DFAB300C1E1D91DFF9AD5FFEA63785FCC',
    '2A620B2E782657DB87BE71E2076BC902258516C36F1811C62476EAA139B5E46E');
end;

function IsLegacyUninstallScript: Boolean;
begin
  Result := IsLegacyUninstaller('{app}\uninstall-rigmd.ps1',
    'AB7ED672B7BE57EF9EB29B96EC4D6FA37B6962BCAC1CECC0F9F41173B9C363ED',
    '1485086CB54A0479CA09ABD3524722F4D3C5364B16FE0112F4789F2E08C08467');
end;
