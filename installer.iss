; Bộ cài KittyDy0 Launcher - giao diện tối hiện đại, tiếng Việt
[Setup]
AppName=KittyDy0 Launcher
AppVersion=6.1.7
AppPublisher=KittyDy0 Network
AppPublisherURL=https://kittydy0.online/
AppSupportURL=https://kittydy0.online/
AppUpdatesURL=https://kittydy0.online/
AppVerName=KittyDy0 Launcher 6.1.7
VersionInfoVersion=6.1.7.0
VersionInfoCompany=KittyDy0 Network
VersionInfoDescription=Trinh cai dat KittyDy0 Launcher
VersionInfoProductName=KittyDy0 Launcher
VersionInfoProductVersion=6.1.7
VersionInfoCopyright=Copyright (C) KittyDy0 Network
DefaultDirName={autopf}\KittyDy0 Launcher
DefaultGroupName=KittyDy0 Launcher
UninstallDisplayName=KittyDy0 Launcher
OutputDir=Output
OutputBaseFilename=KittyDy0Launcher-Setup-6.1.7
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
WizardStyle=modern dark windows11 hidebevels
WizardBackColor=#21171B
SetupIconFile=Assets\icon.ico
UninstallDisplayIcon={app}\icon.ico
DisableProgramGroupPage=yes
SetupLogging=yes
UninstallLogging=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "vietnamese"; MessagesFile: "Languages\Vietnamese.isl"

[Messages]
WelcomeLabel1=Chào mừng bạn đến với [name]
WelcomeLabel2=Bộ cài sẽ cài đặt [name/ver] trên máy tính của bạn.%n%nBạn có thể chọn thư mục cài đặt và tạo lối tắt trên màn hình.
FinishedHeadingLabel=Đã cài đặt xong [name]
FinishedLabel=[name] đã được cài đặt thành công.%n%nChọn Hoàn tất để mở KittyDy0 Launcher.

[Tasks]
Name: "desktopicon"; Description: "Tạo biểu tượng trên màn hình nền"; GroupDescription: "Lối tắt:"

[Files]
Source: "publish\KittyDy0Launcher.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "publish\sunrise-cli.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "THIRD_PARTY_NOTICES.md"; DestDir: "{app}"; Flags: ignoreversion
Source: "Assets\icon.ico"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\KittyDy0 Launcher"; Filename: "{app}\KittyDy0Launcher.exe"; IconFilename: "{app}\icon.ico"
Name: "{autodesktop}\KittyDy0 Launcher"; Filename: "{app}\KittyDy0Launcher.exe"; IconFilename: "{app}\icon.ico"; Tasks: desktopicon

[Run]
Filename: "{app}\KittyDy0Launcher.exe"; Description: "Mở KittyDy0 Launcher"; Flags: nowait postinstall skipifsilent


