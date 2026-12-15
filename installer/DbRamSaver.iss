; DB RAM Saver installer (Inno Setup 6). Build with ..\build.ps1

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppName "DB RAM Saver"
#define Publisher "Tuncxy"
#define NotifyExe "DbRamSaver.Notify.exe"
#define ServiceExe "DbRamSaver.Service.exe"
#define ServiceName "DbRamSaver"
#define ServiceBin "..\src\DbRamSaver.Service\bin\Release\net48"
#define NotifyBin "..\src\DbRamSaver.Notify\bin\Release\net48"

[Setup]
AppId={{7A3E2C51-9B64-4D0A-8F2E-6C1B5D94E7A8}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#StringChange(Publisher, "{", "{{")}
AppCopyright=Copyright (c) 2026 {#Publisher}
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
DisableDirPage=yes
DisableReadyPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
UninstallDisplayIcon={app}\{#NotifyExe}
UninstallDisplayName={#AppName}
CloseApplications=no
RestartApplications=no
SetupIconFile=assets\app.ico
OutputDir=..\dist
OutputBaseFilename=DbRamSaver-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=yes
DisableWelcomePage=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"; LicenseFile: "license-installer.en.txt"
Name: "tr"; MessagesFile: "compiler:Languages\Turkish.isl"; LicenseFile: "license-installer.tr.txt"

[CustomMessages]
en.DetectTitle=Which databases should it work with?
en.DetectSubtitle=The ticked databases start when you open their application and stop when you close it.
en.DetectNone=No SQL Server or Oracle database was found on this computer. You can still continue.
en.DetectFailed=Databases could not be detected. You can continue and run this setup again later.
en.NeedDotNet=DB RAM Saver needs .NET Framework 4.8, which is included in Windows 10 1903 and later. Please update Windows or install .NET Framework 4.8 first.
en.ApplyFailed=The database settings could not be applied. The log is in %1. You can run this setup again to retry.
en.ServiceFailed=The DB RAM Saver service could not be registered or started. The log is in %1.
en.RestoreFailed=Some service settings could not be restored. The record of the original values was kept in %1.

tr.DetectTitle=Hangi veritabanlarında çalışsın?
tr.DetectSubtitle=İşaretli veritabanları, uygulamasını açınca başlar, kapatınca durur.
tr.DetectNone=Bu bilgisayarda SQL Server ya da Oracle veritabanı bulunamadı. Yine de devam edebilirsiniz.
tr.DetectFailed=Veritabanları tespit edilemedi. Devam edip bu kurulumu daha sonra tekrar çalıştırabilirsiniz.
tr.NeedDotNet=DB RAM Saver için .NET Framework 4.8 gerekir (Windows 10 1903 ve sonrasında hazır gelir). Lütfen önce Windows'u güncelleyin ya da .NET Framework 4.8 kurun.
tr.ApplyFailed=Veritabanı ayarları uygulanamadı. Log: %1. Tekrar denemek için bu kurulumu yeniden çalıştırabilirsiniz.
tr.ServiceFailed=DB RAM Saver servisi kaydedilemedi ya da başlatılamadı. Log: %1.
tr.RestoreFailed=Bazı servis ayarları geri yüklenemedi. Orijinal değerlerin kaydı şurada bırakıldı: %1.

[InstallDelete]
; Left behind by versions that had a tray application.
Type: files; Name: "{app}\DbRamSaver.Tray.exe"
Type: files; Name: "{app}\DbRamSaver.Tray.exe.config"
Type: files; Name: "{app}\tr\DbRamSaver.Tray.resources.dll"
Type: files; Name: "{autoprograms}\{#AppName}.lnk"

[Files]
Source: "{#ServiceBin}\{#ServiceExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#ServiceBin}\{#ServiceExe}.config"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#ServiceBin}\DbRamSaver.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#NotifyBin}\{#NotifyExe}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#NotifyBin}\{#NotifyExe}.config"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#NotifyBin}\tr\DbRamSaver.Notify.resources.dll"; DestDir: "{app}\tr"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Code]
const
  RunKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run';

var
  DetectPage: TWizardPage;
  DetectList: TNewCheckListBox;
  { Selection key of each list row; empty for rows that are only text. }
  ItemKeys: array of String;
  Detected, DetectOk: Boolean;
  RestoreOk: Boolean;

function DataDir: String;
begin
  Result := ExpandConstant('{commonappdata}\DbRamSaver');
end;

function InitializeSetup: Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release)
            and (Release >= 528040);
  if not Result then
    SuppressibleMsgBox(CustomMessage('NeedDotNet'), mbCriticalError, MB_OK, IDOK);
end;

procedure Remember(Index: Integer; Key: String);
begin
  if Index >= GetArrayLength(ItemKeys) then
    SetArrayLength(ItemKeys, Index + 1);
  ItemKeys[Index] := Key;
end;

procedure AddNote(Text: String);
begin
  Remember(DetectList.AddGroup(Text, '', 0, nil), '');
end;

procedure FillDetectList;
var
  Ini, Section: String;
  I, Count: Integer;
  ResultCode: Integer;
begin
  if Detected then Exit;
  Detected := True;

  ExtractTemporaryFile('{#ServiceExe}');
  ExtractTemporaryFile('DbRamSaver.Core.dll');
  Ini := ExpandConstant('{tmp}\detect.ini');
  if (not Exec(ExpandConstant('{tmp}\{#ServiceExe}'), 'detect --ini "' + Ini + '"', '',
               SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
  begin
    AddNote(CustomMessage('DetectFailed'));
    Exit;
  end;
  DetectOk := True;

  Count := GetIniInt('General', 'Instances', 0, 0, 1000, Ini);
  if Count = 0 then
    AddNote(CustomMessage('DetectNone'));
  for I := 0 to Count - 1 do
  begin
    Section := 'Instance' + IntToStr(I);
    Remember(DetectList.AddCheckBox(GetIniString(Section, 'Display', '', Ini), '', 0,
             GetIniString(Section, 'Managed', '1', Ini) = '1', True, False, True, nil),
             GetIniString(Section, 'Key', '', Ini));
  end;
end;

procedure InitializeWizard;
begin
  DetectPage := CreateCustomPage(wpLicense, CustomMessage('DetectTitle'), CustomMessage('DetectSubtitle'));
  DetectList := TNewCheckListBox.Create(DetectPage);
  DetectList.Parent := DetectPage.Surface;
  DetectList.Width := DetectPage.SurfaceWidth;
  DetectList.Height := DetectPage.SurfaceHeight;
  DetectList.MinItemHeight := ScaleY(26);
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID = DetectPage.ID then
    FillDetectList;
end;

function RunHidden(FileName, Params: String): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
  Log(FileName + ' ' + Params + ' -> ' + IntToStr(ResultCode));
end;

procedure StopOurProcesses;
var
  Taskkill: String;
begin
  { All of these may legitimately fail (first install, nothing running). }
  RunHidden(ExpandConstant('{sys}\net.exe'), 'stop {#ServiceName}');
  Taskkill := ExpandConstant('{sys}\taskkill.exe');
  RunHidden(Taskkill, '/F /IM {#NotifyExe}');
  RunHidden(Taskkill, '/F /IM DbRamSaver.Tray.exe');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopOurProcesses;
  Result := '';
end;

function WriteSelection(FileName: String): Boolean;
var
  I: Integer;
  Instances: String;
begin
  Instances := '';
  for I := 0 to GetArrayLength(ItemKeys) - 1 do
    if (ItemKeys[I] <> '') and DetectList.Checked[I] then
      Instances := Instances + ItemKeys[I] + ';';
  Result := SetIniString('Selection', 'Instances', Instances, FileName);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Exe, Selection: String;
  Applied: Boolean;
begin
  if CurStep <> ssPostInstall then Exit;

  { A silent install never shows the database page; use the detected defaults. }
  FillDetectList;

  Exe := ExpandConstant('{app}\{#ServiceExe}');
  Selection := ExpandConstant('{tmp}\selection.ini');
  { If detection failed, an empty list would unselect everything a previous install manages. }
  if DetectOk or not FileExists(DataDir + '\config.json') then
    Applied := WriteSelection(Selection) and RunHidden(Exe, 'apply --selection "' + Selection + '" --stop-now')
  else
    Applied := False;
  if not Applied then
    SuppressibleMsgBox(FmtMessage(CustomMessage('ApplyFailed'), [DataDir + '\logs']), mbError, MB_OK, IDOK);

  if (not RunHidden(Exe, 'install-service')) or
     (not RunHidden(ExpandConstant('{sys}\net.exe'), 'start {#ServiceName}')) then
    SuppressibleMsgBox(FmtMessage(CustomMessage('ServiceFailed'), [DataDir + '\logs']), mbError, MB_OK, IDOK);

  RegDeleteValue(HKLM, RunKey, '{#ServiceName}');
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Exe: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    StopOurProcesses;
    Exe := ExpandConstant('{app}\{#ServiceExe}');
    if not RunHidden(Exe, 'uninstall-service') then
      RunHidden(ExpandConstant('{sys}\sc.exe'), 'delete {#ServiceName}');
    RestoreOk := RunHidden(Exe, 'restore');
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    RegDeleteValue(HKLM, RunKey, '{#ServiceName}');
    { Windows registers this event source by itself the first time the service runs. }
    RegDeleteKeyIncludingSubkeys(HKLM, 'SYSTEM\CurrentControlSet\Services\EventLog\Application\{#ServiceName}');
    if RestoreOk then
      DelTree(DataDir, True, True, True)
    else
      SuppressibleMsgBox(FmtMessage(CustomMessage('RestoreFailed'), [DataDir + '\state.json']), mbError, MB_OK, IDOK);
  end;
end;
