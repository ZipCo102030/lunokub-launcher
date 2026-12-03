#ifndef AppVersion
  #error AppVersion must be supplied by Build-Installer.ps1
#endif
#ifndef PayloadDir
  #error PayloadDir must be supplied by Build-Installer.ps1
#endif

[Setup]
AppId={{70390EE2-6ADB-4AF5-A370-9B22D578BD14}
AppName=Lunokub
AppVersion={#AppVersion}
AppPublisher=Lunokub
AppPublisherURL=https://github.com/Zxc88882763551/lunokub-launcher
AppUpdatesURL=https://github.com/Zxc88882763551/lunokub-launcher/releases
DefaultDirName={localappdata}\Programs\Lunokub
DefaultGroupName=Lunokub
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.17763
UninstallDisplayIcon={app}\Lunokub.exe
UninstallDisplayName=Lunokub
OutputBaseFilename=Lunokub-Setup-{#AppVersion}-Windows-x64
VersionInfoVersion={#AppVersion}
SetupIconFile=Lunokub.ico
DisableWelcomePage=no
WizardStyle=modern dark polar hidebevels includetitlebar
WizardSizePercent=116
WizardBackColor=#151A21
WizardImageFile=Lunokub-Wizard.png
WizardImageBackColor=#141B25
WizardSmallImageFile=..\Assets\moon-island.png
WizardSmallImageBackColor=#151A21
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Messages]
russian.SetupWindowTitle=Lunokub · Установка
russian.WelcomeLabel1=Lunokub
russian.WelcomeLabel2=Установка лаунчера Minecraft Java Edition для Windows.%n%nВыбери папку и ярлыки. Игровые профили и миры хранятся отдельно.
russian.SelectDirDesc=Выбери папку для файлов лаунчера.
russian.SelectDirLabel3=Файлы Lunokub будут установлены сюда.
russian.SelectDirBrowseLabel=Нажми «Обзор…», чтобы выбрать другую папку.
russian.SelectTasksDesc=Выбери, где нужен ярлык.
russian.StatusExtractFiles=Устанавливаем файлы Lunokub…
russian.FinishedHeadingLabel=Lunokub готов к запуску
russian.FinishedLabel=Открой Lunokub из меню «Пуск» или запусти его прямо сейчас.
english.SetupWindowTitle=Lunokub · Setup
english.WelcomeLabel1=Lunokub
english.WelcomeLabel2=Install the Minecraft Java Edition launcher for Windows.%n%nChoose a location and shortcuts. Game profiles and worlds are stored separately.
english.SelectDirDesc=Choose where to install the launcher files.
english.SelectDirLabel3=Lunokub files will go into this folder.
english.SelectDirBrowseLabel=Click Browse to choose a different folder.
english.SelectTasksDesc=Choose where to add a shortcut.
english.StatusExtractFiles=Installing Lunokub files…
english.FinishedHeadingLabel=Lunokub is ready to launch
english.FinishedLabel=Open Lunokub from the Start menu or launch it now.

[CustomMessages]
russian.LaunchProgram=Открыть %1
english.LaunchProgram=Open %1

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\Lunokub"; Filename: "{app}\Lunokub.exe"; WorkingDir: "{app}"
Name: "{userdesktop}\Lunokub"; Filename: "{app}\Lunokub.exe"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\Lunokub.exe"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,Lunokub}"; Flags: postinstall nowait skipifsilent unchecked

[Code]
procedure InitializeWizard;
begin
  WizardForm.WelcomeLabel1.Font.Size := 23;
end;
