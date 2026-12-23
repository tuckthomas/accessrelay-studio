; Single-file Windows installer. Build it with scripts/New-StudioInstallers.ps1.
; Studio replaces its own files after this runs, so the installation folder stays
; fixed, writable by the user, and free of any version in its name.
#define Product "AccessRelay Studio"
#define Id "0BA9AE3A-CFC8-4F3E-90FC-0BBAFA775CCB"

[Setup]
AppId={{{#Id}}
AppName={#Product}
AppVersion={#Version}
AppVerName={#Product} {#Version}
AppPublisher={#Product}
AppPublisherURL=https://github.com/tuckthomas/accessrelay-studio
VersionInfoVersion={#FileVersion}
DefaultDirName={localappdata}\Programs\AccessRelay Studio\App
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
; A forced close could lose unsaved work. PrepareToInstall asks the user instead.
CloseApplications=no
CreateUninstallRegKey=not ManagedByMsi
UninstallDisplayIcon={app}\AccessRelayStudio.exe
SetupIconFile={#Repository}\src\AccessRelayStudio\Assets\AccessRelayStudio.ico
WizardStyle=modern
Compression={#Compression}
SolidCompression=yes
LZMAUseSeparateProcess=yes
OutputDir={#Output}
OutputBaseFilename={#BaseName}

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "remoteplay"; Description: "Install GStreamer for &Xbox Remote Play (downloaded from gstreamer.freedesktop.org, needs administrator approval)"; Check: OfferRemotePlay
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[InstallDelete]
; The interface files carry a hash in their names. Clear the previous set.
Type: filesandordirs; Name: "{app}\DesktopUi\assets"; Check: ReplaceFiles

[Files]
Source: "{#Prerequisites}\vc_redist.x64.exe"; Flags: dontcopy
Source: "{#Prerequisites}\MicrosoftEdgeWebview2Setup.exe"; Flags: dontcopy
Source: "{#Payload}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Check: ReplaceFiles

[Icons]
Name: "{userprograms}\{#Product}"; Filename: "{app}\AccessRelayStudio.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\{#Product}"; Filename: "{app}\AccessRelayStudio.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\AccessRelayStudio.exe"; Description: "{cm:LaunchProgram,{#Product}}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Later self-updates add files this installer never logged. The generated list names
; only application folders. Plugins, recordings, models and settings stay in place.
#include Cleanup
Type: filesandordirs; Name: "{app}\.studio-update"
Type: files; Name: "{app}\*.dll"
Type: files; Name: "{app}\*.exe"
Type: files; Name: "{app}\*.winmd"
Type: files; Name: "{app}\*.pri"
Type: files; Name: "{app}\*.lib"
Type: files; Name: "{app}\AccessRelayStudio.*.json"
Type: files; Name: "{app}\workloads*.json"
Type: dirifempty; Name: "{app}"
Type: dirifempty; Name: "{localappdata}\Programs\AccessRelay Studio"

[Code]
var
  Downloads: TDownloadWizardPage;
  KeepNewer, RestartNeeded: Boolean;

// The MSI runs this installer and owns the entry in Windows Settings.
function FromMsi: Boolean;
begin
  Result := ExpandConstant('{param:MSI|0}') = '1';
end;

function ManagedByMsi: Boolean;
begin
  Result := FromMsi or RegValueExists(HKCU, 'Software\AccessRelay Studio\Setup', 'Msi');
end;

function ReplaceFiles: Boolean;
begin
  Result := not KeepNewer;
end;

// A running program or an active update holds these files open.
function InUse(const Name: String): Boolean;
var
  Stream: TFileStream;
begin
  Result := False;
  if not FileExists(Name) then Exit;
  try
    Stream := TFileStream.Create(Name, fmOpenReadWrite or fmShareExclusive);
    Stream.Free;
  except
    Result := True;
  end;
end;

function StudioRunning(const Folder: String): Boolean;
begin
  Result := InUse(Folder + '\AccessRelayStudio.exe') or InUse(Folder + '\.studio-update\update.lock');
end;

// Self-updates replace this file, so it names the build that is really installed.
function InstalledVersion: String;
var
  Data: AnsiString;
  Text: String;
  Start: Integer;
begin
  Result := '';
  if not LoadStringFromFile(ExpandConstant('{localappdata}\Programs\AccessRelay Studio\App\AccessRelayStudio.deps.json'), Data) then Exit;
  Text := String(Data);
  Start := Pos('"AccessRelayStudio/', Text);
  if Start = 0 then Exit;
  Text := Copy(Text, Start + Length('"AccessRelayStudio/'), 41);
  Result := Copy(Text, 1, Pos('"', Text) - 1);
end;

function NextNumber(var Text: String): Integer;
var
  Dot: Integer;
begin
  Dot := Pos('.', Text);
  if Dot = 0 then Dot := Length(Text) + 1;
  Result := StrToIntDef(Copy(Text, 1, Dot - 1), 0);
  Delete(Text, 1, Dot);
end;

// Match StudioRelease.Order: numbers in turn, and a stable build after its betas.
function Newer(Left, Right: String): Boolean;
var
  Index, A, B: Integer;
begin
  Result := False;
  if Pos('-beta.', Left) = 0 then Left := Left + '.2147483647';
  if Pos('-beta.', Right) = 0 then Right := Right + '.2147483647';
  StringChangeEx(Left, '-beta.', '.', True);
  StringChangeEx(Right, '-beta.', '.', True);
  for Index := 1 to 4 do begin
    A := NextNumber(Left);
    B := NextNumber(Right);
    if A <> B then begin
      Result := A > B;
      Exit;
    end;
  end;
end;

function InitializeSetup: Boolean;
var
  Installed: String;
begin
  Result := True;
  Installed := InstalledVersion;
  KeepNewer := (Installed <> '') and Newer(Installed, '{#Version}');
  if KeepNewer then
    Log('Studio ' + Installed + ' is newer than this installer.');
  // The MSI still needs to register itself when Studio has already updated past it.
  if KeepNewer and not FromMsi then begin
    SuppressibleMsgBox('Studio ' + Installed + ' is already installed and is newer than this installer ({#Version}). Nothing was changed.',
      mbInformation, MB_OK, IDOK);
    Result := False;
  end;
end;

function HasVisualCpp: Boolean;
var
  Key: String;
  Installed, Major, Minor: Cardinal;
begin
  Key := 'SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64';
  Result := RegQueryDWordValue(HKLM64, Key, 'Installed', Installed) and (Installed = 1) and
    RegQueryDWordValue(HKLM64, Key, 'Major', Major) and RegQueryDWordValue(HKLM64, Key, 'Minor', Minor) and
    ((Major > 14) or ((Major = 14) and (Minor >= 44))) and
    FileExists(ExpandConstant('{sys}\msvcp140.dll')) and FileExists(ExpandConstant('{sys}\vcruntime140_1.dll'));
end;

function HasWebView: Boolean;
var
  Key, Version: String;
begin
  Key := 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}';
  Result := (RegQueryStringValue(HKLM32, Key, 'pv', Version) or RegQueryStringValue(HKCU, Key, 'pv', Version)) and
    (Version <> '') and (Version <> '0.0.0.0');
end;

function MediaRuntimeAt(const Folder: String): Boolean;
begin
  Result := (Folder <> '') and FileExists(AddBackslash(Folder) + 'bin\gstwebrtc-1.0-0.dll') and
    FileExists(AddBackslash(Folder) + 'lib\gstreamer-1.0\gstwebrtc.dll') and
    FileExists(AddBackslash(Folder) + 'lib\gstreamer-1.0\gstnice.dll');
end;

function HasMediaRuntime: Boolean;
var
  Name, Folder: String;
begin
  Name := 'GSTREAMER_1_0_ROOT_MSVC_X86_64';
  Result := MediaRuntimeAt(GetEnv(Name)) or MediaRuntimeAt(ExpandConstant('{commonpf64}\gstreamer\1.0\msvc_x86_64')) or
    MediaRuntimeAt(ExpandConstant('{sd}\gstreamer\1.0\msvc_x86_64'));
  if not Result and RegQueryStringValue(HKLM64, 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment', Name, Folder) then
    Result := MediaRuntimeAt(Folder);
end;

// Windows cannot run a second MSI from inside the first one.
function OfferRemotePlay: Boolean;
begin
  Result := not FromMsi and not HasMediaRuntime;
end;

procedure InitializeWizard;
begin
  Downloads := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID <> wpReady) or not WizardIsTaskSelected('remoteplay') then Exit;
  Downloads.Clear;
  Downloads.Add('{#MediaUrl}', 'gstreamer.msi', '{#MediaHash}');
  Downloads.Show;
  try
    try
      Downloads.Download;
    except
      Log('GStreamer download: ' + GetExceptionMessage);
      // Stay on this page so the user can retry or go back and clear the task.
      if not Downloads.AbortedByUser then
        SuppressibleMsgBox('Could not download GStreamer for Xbox Remote Play. Check your connection and try again, or go back and clear that option.' + #13#10#13#10 +
          GetExceptionMessage, mbError, MB_OK, IDOK);
      Result := False;
    end;
  finally
    Downloads.Hide;
  end;
end;

function RunPrerequisite(const Name, FileName, Options: String): Boolean;
var
  Code: Integer;
begin
  Result := Exec(FileName, Options, '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code) and ((Code = 0) or (Code = 3010));
  Log(Name + ' setup returned ' + IntToStr(Code));
  if Code = 3010 then RestartNeeded := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if StudioRunning(ExpandConstant('{app}')) then begin
    Result := 'Studio is open or finishing an update. Save your work, close Studio, then try again.';
    Exit;
  end;
  if not HasVisualCpp then begin
    if FromMsi then begin
      Result := 'Install the Microsoft Visual C++ x64 runtime first.';
      Exit;
    end;
    ExtractTemporaryFile('vc_redist.x64.exe');
    if not RunPrerequisite('Visual C++', ExpandConstant('{tmp}\vc_redist.x64.exe'), '/install /passive /norestart') and
      not HasVisualCpp then begin
      Result := 'The Microsoft Visual C++ runtime could not be installed. You can try again.';
      Exit;
    end;
  end;
  if not HasWebView then begin
    ExtractTemporaryFile('MicrosoftEdgeWebview2Setup.exe');
    if not RunPrerequisite('WebView2', ExpandConstant('{tmp}\MicrosoftEdgeWebview2Setup.exe'), '/silent /install') and
      not HasWebView then begin
      Result := 'Microsoft Edge WebView2 could not be installed. Check your internet connection and try again.';
      Exit;
    end;
  end;
  if WizardIsTaskSelected('remoteplay') and
    not RunPrerequisite('GStreamer', ExpandConstant('{sys}\msiexec.exe'),
      '/i "' + ExpandConstant('{tmp}\gstreamer.msi') + '" ADDLOCAL=ALL /passive /norestart') then
    // Everything except Xbox Remote Play works without it.
    SuppressibleMsgBox('GStreamer was not installed. Studio will still be installed, but Xbox Remote Play needs it. Run this installer again to retry.',
      mbInformation, MB_OK, IDOK);
end;

function NeedRestart: Boolean;
begin
  Result := RestartNeeded;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  // The MSI can take over a copy that the EXE installed. Leave one entry in Settings.
  if (CurStep = ssPostInstall) and FromMsi then
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#Id}' + '}_is1');
end;

function InitializeUninstall: Boolean;
begin
  Result := not StudioRunning(ExpandConstant('{app}'));
  if not Result then
    SuppressibleMsgBox('Studio is open or finishing an update. Save your work, close Studio, then uninstall it again.',
      mbError, MB_OK, IDOK);
end;
