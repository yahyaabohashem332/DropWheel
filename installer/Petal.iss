; DropWheel installer (Inno Setup 6). Built by tools\scripts\build.ps1.
; Per-user install: no admin rights needed, like Petal's own settings and context-menu entry.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\Petal"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif
#ifndef Arch
  #define Arch "x64"
#endif

[Setup]
AppId={{6F1E3C2A-8B7D-4E59-9A41-5C0D2B7E9F13}
AppName=DropWheel
AppVersion={#AppVersion}
AppVerName=DropWheel {#AppVersion}
AppPublisher=DropWheel
; Updates keep the folder an earlier version was installed in (Programs\Petal before the new name).
DefaultDirName={localappdata}\Programs\DropWheel
DefaultGroupName=DropWheel
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
#if Arch == "arm64"
; Windows 11 on ARM: Petal itself runs natively, its x64 helpers (FFmpeg, ExifTool) through Windows' emulation.
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
MinVersion=10.0.22621
OutputBaseFilename=DropWheel-Setup-{#AppVersion}-arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputBaseFilename=DropWheel-Setup-{#AppVersion}
#endif
OutputDir={#OutputDir}
SetupIconFile=..\src\Petal.App\Assets\Petal.ico
UninstallDisplayIcon={app}\Petal.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=force
RestartApplications=no
ChangesEnvironment=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "arabic"; MessagesFile: "compiler:Languages\Arabic.isl"
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "french"; MessagesFile: "compiler:Languages\French.isl"
Name: "spanish"; MessagesFile: "compiler:Languages\Spanish.isl"

[CustomMessages]
english.Options=Options:
english.TaskDesktop=Put a DropWheel shortcut on the desktop
english.TaskStartup=Start DropWheel when I sign in to Windows
english.TaskMenu=Add "Convert with DropWheel" to File Explorer's right-click menu
english.TaskPath=Add the "petal" command to the command line (PATH)
english.StartNow=Start DropWheel now
arabic.Options=الخيارات:
arabic.TaskDesktop=وضع اختصار لـ DropWheel على سطح المكتب
arabic.TaskStartup=تشغيل DropWheel عند تسجيل الدخول إلى Windows
arabic.TaskMenu=إضافة «التحويل بـ DropWheel» إلى قائمة النقر الأيمن في مستكشف الملفات
arabic.TaskPath=إضافة الأمر «petal» إلى سطر الأوامر (PATH)
arabic.StartNow=تشغيل DropWheel الآن
turkish.Options=Seçenekler:
turkish.TaskDesktop=Masaüstüne DropWheel kısayolu koy
turkish.TaskStartup=Windows'ta oturum açtığımda DropWheel'i başlat
turkish.TaskMenu=Dosya Gezgini'nin sağ tık menüsüne "DropWheel ile dönüştür" ekle
turkish.TaskPath="petal" komutunu komut satırına ekle (PATH)
turkish.StartNow=DropWheel'i şimdi başlat
french.Options=Options :
french.TaskDesktop=Placer un raccourci DropWheel sur le Bureau
french.TaskStartup=Démarrer DropWheel à l'ouverture de ma session Windows
french.TaskMenu=Ajouter « Convertir avec DropWheel » au menu contextuel de l'Explorateur de fichiers
french.TaskPath=Ajouter la commande « petal » à la ligne de commande (PATH)
french.StartNow=Démarrer DropWheel maintenant
spanish.Options=Opciones:
spanish.TaskDesktop=Poner un acceso directo de DropWheel en el escritorio
spanish.TaskStartup=Iniciar DropWheel al iniciar sesión en Windows
spanish.TaskMenu=Añadir «Convertir con DropWheel» al menú contextual del Explorador de archivos
spanish.TaskPath=Añadir el comando «petal» a la línea de comandos (PATH)
spanish.StartNow=Iniciar DropWheel ahora
english.DeleteOwn=Also delete your Recording Studio projects that were never saved as videos, and the Time Tracker's log?%n%nChoose No to keep them, for when DropWheel is installed again.
arabic.DeleteOwn=هل تحذف أيضاً مشاريع استوديو التسجيل التي لم تُحفظ فيديو بعد، وسجلّ متتبّع الوقت؟%n%nاختر «لا» للاحتفاظ بها إلى أن تثبّت DropWheel من جديد.
turkish.DeleteOwn=Henüz video olarak kaydedilmemiş Kayıt Stüdyosu projeleriniz ve Zaman Takibi kayıtları da silinsin mi?%n%nDropWheel'i yeniden kurduğunuzda kullanmak üzere saklamak için Hayır'ı seçin.
french.DeleteOwn=Supprimer aussi vos projets du Studio d'enregistrement jamais enregistrés en vidéo, et le journal du Suivi du temps ?%n%nChoisissez Non pour les garder, au cas où DropWheel serait réinstallé.
spanish.DeleteOwn=¿Eliminar también los proyectos del Estudio de grabación que nunca se guardaron como vídeo y el registro del Registro de tiempo?%n%nElige No para conservarlos por si vuelves a instalar DropWheel.

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktop}"; GroupDescription: "{cm:Options}"
Name: "startup"; Description: "{cm:TaskStartup}"; GroupDescription: "{cm:Options}"
Name: "contextmenu"; Description: "{cm:TaskMenu}"; GroupDescription: "{cm:Options}"
Name: "path"; Description: "{cm:TaskPath}"; GroupDescription: "{cm:Options}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\DropWheel"; Filename: "{app}\Petal.exe"
; On the desktop as soon as DropWheel is installed; an update made later doesn't put back one the user deleted.
Name: "{autodesktop}\DropWheel"; Filename: "{app}\Petal.exe"; WorkingDir: "{app}"; Tasks: desktopicon; Check: DesktopShortcutWanted
; In File Explorer's Send to, which hands over every selected file at once (the right-click entry takes up to 15).
Name: "{usersendto}\DropWheel"; Filename: "{app}\Petal.exe"; WorkingDir: "{app}"; Tasks: contextmenu

[InstallDelete]
; The Start menu shortcut from before the new name.
Type: files; Name: "{autoprograms}\Petal.lnk"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Petal"; ValueData: """{app}\Petal.exe"" --background"; Tasks: startup; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\*\shell\Petal"; ValueType: string; ValueName: "MUIVerb"; ValueData: "Convert with DropWheel"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\Petal"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Petal.exe"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\*\shell\Petal\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Petal.exe"" --wheel ""%1"""; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\Petal"; ValueType: string; ValueName: "MUIVerb"; ValueData: "DropWheel actions"; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Directory\shell\Petal"; ValueType: string; ValueName: "Icon"; ValueData: """{app}\Petal.exe"",0"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\Petal\command"; ValueType: string; ValueName: ""; ValueData: """{app}\Petal.exe"" --wheel ""%1"""; Tasks: contextmenu
Root: HKCU; Subkey: "Environment"; ValueType: expandsz; ValueName: "Path"; ValueData: "{olddata};{app}"; Tasks: path; Check: NeedsAddPath(ExpandConstant('{app}'))
; The choices above, for DropWheel's first start: its own settings would otherwise turn both on again.
Root: HKCU; Subkey: "Software\Petal"; Flags: uninsdeletekeyifempty
Root: HKCU; Subkey: "Software\Petal\Setup"; ValueType: dword; ValueName: "Startup"; ValueData: 1; Tasks: startup; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Petal\Setup"; ValueType: dword; ValueName: "Startup"; ValueData: 0; Tasks: not startup; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Petal\Setup"; ValueType: dword; ValueName: "ContextMenu"; ValueData: 1; Tasks: contextmenu; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Petal\Setup"; ValueType: dword; ValueName: "ContextMenu"; ValueData: 0; Tasks: not contextmenu; Flags: uninsdeletekey

[Run]
; "--installed": Petal shows its window, so it is plain that it is installed and running.
Filename: "{app}\Petal.exe"; Parameters: "--installed"; Description: "{cm:StartNow}"; Flags: nowait postinstall skipifsilent
; Updates install silently from inside Petal: start it again afterwards.
Filename: "{app}\Petal.exe"; Parameters: "--background"; Flags: nowait; Check: WizardSilent

[UninstallRun]
Filename: "{cmd}"; Parameters: "/c taskkill /im Petal.exe /f"; Flags: runhidden; RunOnceId: "StopPetal"
; Takes File Explorer's thumbnails for design files back out (only what Petal added).
Filename: "{app}\Petal.exe"; Parameters: "--unregister-shell"; Flags: runhidden waituntilterminated; RunOnceId: "PetalShell"

[UninstallDelete]
; Only what DropWheel can download or make again. The Recording Studio's projects and the Time Tracker's log
; are the user's own: the uninstaller asks about them (see CurUninstallStepChanged).
Type: filesandordirs; Name: "{localappdata}\Petal\models"
Type: filesandordirs; Name: "{localappdata}\Petal\cache"
Type: filesandordirs; Name: "{localappdata}\Petal\updates"
Type: filesandordirs; Name: "{localappdata}\Petal\Samples"
Type: files; Name: "{localappdata}\Petal\search.db*"
Type: files; Name: "{localappdata}\Petal\rates.json"
Type: files; Name: "{localappdata}\Petal\petal.log*"
Type: dirifempty; Name: "{localappdata}\Petal"
; Put there by DropWheel itself when its right-click switch was turned on later.
Type: files; Name: "{usersendto}\DropWheel.lnk"

[Code]
var
  HadDesktopShortcut: Boolean;

{ Whether an earlier install already made the desktop shortcut: read before this install records its own tasks. }
function InitializeSetup(): Boolean;
var
  Tasks: string;
begin
  HadDesktopShortcut := RegQueryStringValue(HKEY_CURRENT_USER,
    'Software\Microsoft\Windows\CurrentVersion\Uninstall\{6F1E3C2A-8B7D-4E59-9A41-5C0D2B7E9F13}_is1',
    'Inno Setup: Selected Tasks', Tasks) and (Pos(',desktopicon,', ',' + Lowercase(Tasks) + ',') > 0);
  Result := True;
end;

{ Made when DropWheel is installed, or updated from a version that hadn't made it; an update DropWheel runs by }
{ itself (silent) leaves the desktop as the user left it. }
function DesktopShortcutWanted(): Boolean;
begin
  Result := not (WizardSilent and HadDesktopShortcut);
end;

function NeedsAddPath(Dir: string): Boolean;
var
  Current: string;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', Current) then
    Result := True
  else
    Result := Pos(';' + Uppercase(Dir) + ';', ';' + Uppercase(Current) + ';') = 0;
end;

function IsOurs(Command: string): Boolean;
begin
  Result := Pos(Uppercase(ExpandConstant('{app}\Petal.exe')), Uppercase(Command)) > 0;
end;

{ DropWheel writes these itself when its switches are turned on in Settings, so the setup's own entries }
{ aren't all of them: take out every one that starts this copy. }
procedure RemoveOwnEntries();
var
  Command: string;
begin
  if RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Classes\*\shell\Petal\command', '', Command) and IsOurs(Command) then
    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\*\shell\Petal');
  if RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Classes\Directory\shell\Petal\command', '', Command) and IsOurs(Command) then
    RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\Classes\Directory\shell\Petal');
  if RegQueryStringValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Petal', Command) and IsOurs(Command) then
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'Petal');
end;

{ Take Petal's folder back out of the user's PATH. }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Current, Dir: string;
  P: Integer;
begin
  if CurUninstallStep <> usPostUninstall then
    exit;
  RemoveOwnEntries();
  Dir := ExpandConstant('{localappdata}\Petal');
  if (DirExists(Dir + '\studio') or DirExists(Dir + '\time')) and not UninstallSilent then
    if MsgBox(CustomMessage('DeleteOwn'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    begin
      DelTree(Dir + '\studio', True, True, True);
      DelTree(Dir + '\time', True, True, True);
      RemoveDir(Dir);
    end;
  if not RegQueryStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', Current) then
    exit;
  Dir := ExpandConstant('{app}');
  P := Pos(';' + Uppercase(Dir) + ';', ';' + Uppercase(Current) + ';');
  if P = 0 then
    exit;
  Delete(Current, P, Length(Dir) + 1);
  if (Length(Current) > 0) and (Current[Length(Current)] = ';') then
    Delete(Current, Length(Current), 1);
  RegWriteExpandStringValue(HKEY_CURRENT_USER, 'Environment', 'Path', Current);
end;
