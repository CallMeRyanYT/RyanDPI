; RyanPrivacy Windows Installer Script (EN / TR / PT-BR / RU / AR)
; Requires Inno Setup 6

#define MyAppName "RyanPrivacy"
#ifndef MyAppVersion
  #define MyAppVersion "4.4.2"
#endif
#define MyAppPublisher "RyanPrivacy"
#define MyAppURL "https://github.com/CallMeRyanYT/RyanDPI"
#define MyAppExeName "RyanPrivacy.exe"

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"
Name: "brazilianportuguese"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "arabic"; MessagesFile: "compiler:Languages\Arabic.isl"

[CustomMessages]
english.WelcomeLabel2=This wizard will install [name/ver] (Self-Contained — No .NET Install Needed) on your computer.%n%n[name] unlocks blocked apps and websites worldwide (Turkey, Russia, Brazil Discord Screen Share, and global DPI ISPs) with zero gaming lag, plus built-in multi-profile RyanVPN.%n%nClick Next to continue.
english.LaunchAfterInstall=Launch RyanPrivacy now
english.CreateDesktopShortcut=Create a desktop shortcut
english.UninstallProgress=Stopping RyanPrivacy services and restoring network settings...

turkish.WelcomeLabel2=Bu sihirbaz bilgisayarınıza [name/ver] sürümünü (.NET 8.0 dahili) kuracaktır.%n%n[name], Türkiye, Rusya, Brezilya ve dünya genelinde engelli tüm uygulama ve siteleri oyun pingini artırmadan açar.%n%nDevam etmek için İleri'ye tıklayın.
turkish.LaunchAfterInstall=RyanPrivacy'yi şimdi başlat
turkish.CreateDesktopShortcut=Masaüstü kısayolu oluştur
turkish.UninstallProgress=RyanPrivacy hizmetleri durduruluyor ve ağ ayarları geri yükleniyor...

brazilianportuguese.WelcomeLabel2=Este assistente instalará o [name/ver] (.NET 8.0 incluso) no seu computador.%n%nO [name] desbloqueia o Compartilhamento de Tela e Vídeo do Discord no Brasil (0 ms de lag em jogos) e contorna bloqueios DPI no mundo todo.%n%nClique em Avançar para continuar.
brazilianportuguese.LaunchAfterInstall=Iniciar o RyanPrivacy agora
brazilianportuguese.CreateDesktopShortcut=Criar atalho na área de trabalho
brazilianportuguese.UninstallProgress=Parando os serviços do RyanPrivacy e restaurando a rede...

russian.WelcomeLabel2=Этот мастер установит [name/ver] (.NET 8.0 уже встроен) на ваш компьютер.%n%n[name] разблокирует YouTube, Discord, Instagram, Roblox и заблокированные сайты по всему миру без задержек в играх.%n%nНажмите Далее, чтобы продолжить.
russian.LaunchAfterInstall=Запустить RyanPrivacy сейчас
russian.CreateDesktopShortcut=Создать ярлык на рабочем столе
russian.UninstallProgress=Остановка служб RyanPrivacy и восстановление настроек сети...

arabic.WelcomeLabel2=سيقوم هذا المعالج بتثبيت [name/ver] (يتضمن .NET 8.0 مدمجاً) على جهازك.%n%nيقوم [name] بفتح التطبيقات والمواقع المحجوبة عالمياً بدون أي زيادة في البنق أثناء اللعب.%n%nانقر التالي للمتابعة.
arabic.LaunchAfterInstall=تشغيل RyanPrivacy الآن
arabic.CreateDesktopShortcut=إنشاء اختصار على سطح المكتب
arabic.UninstallProgress=إيقاف خدمات RyanPrivacy واستعادة إعدادات الشبكة...

[Setup]
ShowLanguageDialog=auto
ChangesAssociations=yes
AppId={{8D4F62C9-1A7B-4C94-9E35-72A8B1F4209E}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
AppMutex=Global\RyanPrivacy_SingleInstance_Mutex
CloseApplications=yes
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
UsePreviousAppDir=no
DirExistsWarning=no
OutputDir=..\dist
OutputBaseFilename=RyanPrivacy-Setup-Windows-{#MyAppVersion}
SetupIconFile=RyanDPI\Resources\ryanprivacy.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/fast
LZMANumBlockThreads=8
LZMABlockSize=16384
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
DisableProgramGroupPage=yes

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopShortcut}"; GroupDescription: "Additional shortcuts:"

[Files]
; Full self-contained win-x64 .NET 8.0 Desktop Runtime + RyanPrivacy + res\ + Prerequisites\
; Official Microsoft-signed .NET runtime DLLs ship beside RyanPrivacy.exe (no single-file %TEMP% unpacker, zero external .NET install required!)
Source: "..\dist\stage-win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[InstallDelete]
; Clean up legacy RyanDPI executables and duplicate/uninstall Start Menu clutter so ONLY RyanPrivacy appears
Type: files; Name: "{app}\RyanDPI.exe"
Type: files; Name: "{app}\RyanDPI.dll"
Type: files; Name: "{app}\RyanDPI.deps.json"
Type: files; Name: "{app}\RyanDPI.runtimeconfig.json"
Type: files; Name: "{autodesktop}\RyanDPI.lnk"
Type: files; Name: "{group}\RyanDPI.lnk"
Type: files; Name: "{group}\Uninstall RyanDPI.lnk"
Type: files; Name: "{group}\Uninstall {#MyAppName}.lnk"
Type: files; Name: "{commonprograms}\RyanDPI\RyanDPI.lnk"
Type: files; Name: "{commonprograms}\RyanDPI\Uninstall RyanDPI.lnk"
Type: files; Name: "{commonprograms}\RyanDPI\Uninstall {#MyAppName}.lnk"
Type: dirifempty; Name: "{commonprograms}\RyanDPI"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\{#MyAppExeName}"; IconIndex: 0; Tasks: desktopicon

[Registry]
Root: HKLM; Subkey: "SOFTWARE\RyanPrivacy"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\RyanPrivacy"; ValueType: string; ValueName: "Version"; ValueData: "{#MyAppVersion}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\RyanDPI"; ValueType: string; ValueName: "InstallPath"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKLM; Subkey: "SOFTWARE\RyanDPI"; ValueType: string; ValueName: "Version"; ValueData: "{#MyAppVersion}"; Flags: uninsdeletekey

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent runascurrentuser
; During /VERYSILENT auto-updates, explicitly launch the newly installed RyanPrivacy.exe (never rely on Windows Restart Manager!)
Filename: "{app}\{#MyAppExeName}"; Parameters: "--updated {#MyAppVersion}"; Flags: nowait skipifnotsilent runascurrentuser

[Code]
procedure StopAndDeleteService(ServiceName: String);
var
  ResultCode: Integer;
begin
  Exec('sc.exe', 'stop ' + ServiceName, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);
  Exec('sc.exe', 'delete ' + ServiceName, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  // Pause 24/7 RyanVPN service cleanly before replacing RyanPrivacy.exe binaries
  Exec('sc.exe', 'stop RyanPrivacyVpn', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(500);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  LegacyDir: String;
  AppDir: String;
begin
  if CurStep = ssPostInstall then
  begin
    // Remove stale legacy GUI executables from C:\Program Files\RyanDPI\ when migrating to C:\Program Files\RyanPrivacy\
    // so Windows Restart Manager or old shortcuts can NEVER relaunch an outdated v4.4.0 binary in an update loop!
    LegacyDir := ExpandConstant('{autopf}\RyanDPI');
    AppDir := ExpandConstant('{app}');
    if DirExists(LegacyDir) and (CompareText(LegacyDir, AppDir) <> 0) then
    begin
      DeleteFile(LegacyDir + '\RyanPrivacy.exe');
      DeleteFile(LegacyDir + '\RyanPrivacy.dll');
      DeleteFile(LegacyDir + '\RyanPrivacy.deps.json');
      DeleteFile(LegacyDir + '\RyanPrivacy.runtimeconfig.json');
      DeleteFile(LegacyDir + '\RyanDPI.exe');
      DeleteFile(LegacyDir + '\RyanDPI.dll');
      DeleteFile(LegacyDir + '\RyanDPI.deps.json');
      DeleteFile(LegacyDir + '\RyanDPI.runtimeconfig.json');
    end;

    // Flush Windows Explorer shell icon cache so Taskbar, Desktop & Start Menu show the latest icon immediately
    Exec(ExpandConstant('{sys}\ie4uinit.exe'), '-show', '', SW_HIDE, ewNoWait, ResultCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  EngineDir: String;
  LocalAppDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    if Assigned(WizardForm) and Assigned(WizardForm.StatusLabel) then
      WizardForm.StatusLabel.Caption := CustomMessage('UninstallProgress');

    // Run native RyanPrivacy --uninstall-prep FIRST: stops/deletes ONLY RyanPrivacy-owned services,
    // closes WinDivert handles safely (never touching foreign zapret/GoodbyeDPI), clears own firewall rules
    // via COM API, and restores original Windows DNS + Secure DNS (DoH) snapshot cleanly (zero taskkill/PowerShell!).
    if FileExists(ExpandConstant('{app}\{#MyAppExeName}')) then
    begin
      Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--uninstall-prep', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end
    else
    begin
      StopAndDeleteService('RyanPrivacyVpn');
      StopAndDeleteService('ProxiFyreService');
      StopAndDeleteService('RyanDpiEngine');
      StopAndDeleteService('RyanDPI');
      StopAndDeleteService('dnscrypt-proxy');
    end;

    // Clean up engine and local app data
    EngineDir := ExpandConstant('{app}\engine');
    if DirExists(EngineDir) then
      DelTree(EngineDir, True, True, True);

    LocalAppDir := ExpandConstant('{localappdata}\RyanDPI');
    if DirExists(LocalAppDir) then
      DelTree(LocalAppDir, True, True, True);

    if DirExists(ExpandConstant('{commonappdata}\RyanDPI')) then
      DelTree(ExpandConstant('{commonappdata}\RyanDPI'), True, True, True);
  end;
end;
