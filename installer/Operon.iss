#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#ifndef TagName
  #define TagName "v" + AppVersion
#endif

#ifndef PublishDir
  #define PublishDir "..\publish\win-x64"
#endif

#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif

[Setup]
AppId={{7D3B9E21-4B7C-4A4E-8F1B-9A4E8C5B6D21}
AppName=Operon
AppVersion={#AppVersion}
AppVerName=Operon {#TagName}
AppPublisher=Operon
DefaultDirName={localappdata}\Programs\Operon
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir={#OutputDir}
OutputBaseFilename=OperonSetup-{#TagName}-win-x64
SetupIconFile=..\src\Operon.Desktop\Assets\operon.ico
UninstallDisplayIcon={app}\Operon.exe
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "firewall"; Description: "Добавить правило Брандмауэра Windows для приёма файлов в частной сети"; GroupDescription: "Сеть:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; Ярлык в меню Пуск — обеспечивает поиск Windows и закрепление на панели/в Пуск
Name: "{userprograms}\Operon"; Filename: "{app}\Operon.exe"; IconFilename: "{app}\Operon.exe"
Name: "{autodesktop}\Operon"; Filename: "{app}\Operon.exe"; IconFilename: "{app}\Operon.exe"; Tasks: desktopicon

[Run]
Filename: "netsh"; Parameters: "advfirewall firewall delete rule name=""Operon"""; Flags: runhidden; Tasks: firewall
Filename: "netsh"; Parameters: "advfirewall firewall add rule name=""Operon"" dir=in action=allow program=""{app}\Operon.exe"" enable=yes profile=private"; Flags: runhidden; Tasks: firewall
Filename: "{app}\Operon.exe"; Description: "{cm:LaunchProgram,Operon}"; Flags: nowait postinstall
