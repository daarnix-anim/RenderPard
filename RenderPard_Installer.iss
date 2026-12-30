[Setup]
; App Information
AppName=RenderPard
AppVersion=1.8.4
AppPublisher=RenderPard
AppPublisherURL=https://anipard.ru
AppSupportURL=https://anipard.ru
AppUpdatesURL=https://anipard.ru

; Default installation directory
DefaultDirName={autopf}\RenderPard

; Start Menu folder name
DefaultGroupName=RenderPard

; Force close applications during silent update
CloseApplications=force

; Output settings
OutputDir=Output
OutputBaseFilename=RenderPard_Setup_v1.8.4

; Compression
Compression=lzma2/ultra64
SolidCompression=yes

; Architecture (64-bit app)
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Use a clean win-x64 publish. Do not ship debug symbols or legacy AnyCPU assets.
Source: "PublishOutput\*"; Excludes: "*.pdb,runtimes\*,PdfiumViewer.dll,PdfiumViewer.resources.dll"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Registry]
Root: HKLM; Subkey: "Software\Google\Chrome\NativeMessagingHosts\ru.anipard.renderpard"; ValueType: string; ValueName: ""; ValueData: "{app}\ru.anipard.renderpard.json"; Flags: uninsdeletekey
Root: HKLM; Subkey: "Software\Chromium\NativeMessagingHosts\ru.anipard.renderpard"; ValueType: string; ValueName: ""; ValueData: "{app}\ru.anipard.renderpard.json"; Flags: uninsdeletekey

[InstallDelete]
; Only obsolete files shipped by the previous AnyCPU installer.
Type: files; Name: "{app}\runtimes\linux-arm64\native\Magick.Native-Q16-arm64.dll.so"
Type: files; Name: "{app}\runtimes\linux-musl-x64\native\Magick.Native-Q16-x64.dll.so"
Type: files; Name: "{app}\runtimes\linux-x64\native\Magick.Native-Q16-x64.dll.so"
Type: files; Name: "{app}\runtimes\osx-arm64\native\Magick.Native-Q16-arm64.dll.dylib"
Type: files; Name: "{app}\runtimes\osx-x64\native\Magick.Native-Q16-x64.dll.dylib"
Type: files; Name: "{app}\runtimes\win-arm64\native\Magick.Native-Q16-arm64.dll"
Type: files; Name: "{app}\runtimes\win-x64\native\Magick.Native-Q16-x64.dll"
Type: files; Name: "{app}\runtimes\win-x86\native\Magick.Native-Q16-x86.dll"
Type: files; Name: "{app}\PdfiumViewer.dll"
Type: files; Name: "{app}\nl\PdfiumViewer.resources.dll"

[Icons]
; Start Menu Icon
Name: "{group}\RenderPard"; Filename: "{app}\RenderPard.UI.exe"
; Desktop Icon
Name: "{autodesktop}\RenderPard"; Filename: "{app}\RenderPard.UI.exe"; Tasks: desktopicon
; Uninstall Icon
Name: "{group}\{cm:UninstallProgram,RenderPard}"; Filename: "{uninstallexe}"

[Run]
; Option to launch after setup
Filename: "{app}\RenderPard.UI.exe"; Description: "{cm:LaunchProgram,RenderPard}"; Flags: nowait postinstall skipifsilent
