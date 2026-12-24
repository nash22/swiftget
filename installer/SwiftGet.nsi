; SwiftGet 3 installer for Windows 10/11 (x64 or ARM64). Built by tools/build_installer.py, which lists the files:
;   makensis -DVERSION=3.0.0 -DARCH=x64 -DSTAGE=<publish folder> -DOUTFILE=<setup.exe> -DLISTS=<folder with *.nsh> SwiftGet.nsi
; Per-user install (no administrator rights) into %LOCALAPPDATA%\Programs\SwiftGet, the same place as SwiftGet 2,
; so it replaces SwiftGet 2. Settings and the download list live in %LOCALAPPDATA%\SwiftGet.

Unicode true
ManifestDPIAware true
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "x64.nsh"

!define APP "SwiftGet"
!define UNINST "Software\Microsoft\Windows\CurrentVersion\Uninstall\SwiftGet"
!define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define OPEN_CMD '"$INSTDIR\SwiftGet.exe" "%1"'
!define HOST "com.swiftget.host"

Name "${APP}"
Caption "${APP} ${VERSION} Setup"
OutFile "${OUTFILE}"
InstallDir "$LOCALAPPDATA\Programs\SwiftGet"
InstallDirRegKey HKCU "Software\SwiftGet" "InstallDir"
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetCompressorDictSize 64
BrandingText "${APP} ${VERSION} (${ARCH})"
ShowInstDetails nevershow
ShowUninstDetails nevershow

VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${APP}"
VIAddVersionKey "FileDescription" "${APP} Setup"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "CompanyName" "${APP}"
VIAddVersionKey "LegalCopyright" "${APP}"

!define MUI_ICON "${STAGE}\Assets\SwiftGet.ico"
!define MUI_UNICON "${STAGE}\Assets\SwiftGet.ico"
!define MUI_ABORTWARNING
!define MUI_COMPONENTSPAGE_SMALLDESC
!define MUI_WELCOMEPAGE_TITLE "Welcome to ${APP} ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "${APP} is a fast download manager for web and FTP links, whole folders, torrents and video pages, with queues, a scheduler and browser integration.$\r$\n$\r$\nIt installs for your Windows account only and does not need administrator rights. It replaces SwiftGet 2 if that is installed.$\r$\n$\r$\nClick Next to continue."
!define MUI_FINISHPAGE_RUN "$INSTDIR\SwiftGet.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Start ${APP}"
!define MUI_FINISHPAGE_TEXT "${APP} is installed.$\r$\n$\r$\nTo catch downloads in your browser, load the extension from $INSTDIR\Extension (Options › Browser integration in ${APP} shows how)."

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_COMPONENTS
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

; --------------------------------------------------------------------------------------------
; A running SwiftGet (2 or 3) holds the named mutex "SwiftGetRunning". Ask it to save and exit through its
; local API (swiftget-cli quit), then wait; if it is still running, ask the user.

!macro CLOSE_APP un
Function ${un}CloseSwiftGet
  StrCpy $2 0
  check:
    System::Call 'kernel32::OpenMutexW(i 0x00100000, i 0, w "SwiftGetRunning") p .r0'
    ${If} $0 == 0
      Return
    ${EndIf}
    System::Call 'kernel32::CloseHandle(p r0)'
    ${If} $2 == 0
    ${AndIf} ${FileExists} "$INSTDIR\swiftget-cli.exe"
      DetailPrint "Closing ${APP}…"
      nsExec::Exec '"$INSTDIR\swiftget-cli.exe" quit'
      Pop $1
    ${EndIf}
    IntOp $2 $2 + 1
    ${If} $2 < 30
      Sleep 500
      Goto check
    ${EndIf}
    IfSilent 0 +2
      Abort
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "${APP} is still running.$\r$\n$\r$\nExit it (right-click the tray icon › Exit), then click Retry." IDRETRY retry
    Abort
  retry:
    StrCpy $2 1
    Goto check
FunctionEnd
!macroend
!insertmacro CLOSE_APP ""
!insertmacro CLOSE_APP "un."

Function .onInit
  !if "${ARCH}" == "arm64"
    ${IfNot} ${IsNativeARM64}
      MessageBox MB_ICONSTOP "This is the ARM64 version of ${APP}. Please use the x64 setup on this PC."
      Abort
    ${EndIf}
  !else
    ${IfNot} ${RunningX64}
      MessageBox MB_ICONSTOP "${APP} needs 64-bit Windows 10 or 11."
      Abort
    ${EndIf}
  !endif
FunctionEnd

; --------------------------------------------------------------------------------------------

Section "${APP}" SecMain
  SectionIn RO
  Call CloseSwiftGet
  ; SwiftGet 2 leftovers (a Python runtime) and the previous extension copy.
  RMDir /r "$INSTDIR\python"
  RMDir /r "$INSTDIR\Extension"
  Delete "$INSTDIR\swiftget.ico"
  Delete "$INSTDIR\README.txt"
  !include "${LISTS}\main_install.nsh"
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"

  WriteRegStr HKCU "Software\SwiftGet" "InstallDir" "$INSTDIR"
  WriteRegStr HKCU "${UNINST}" "DisplayName" "${APP}"
  WriteRegStr HKCU "${UNINST}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${UNINST}" "Publisher" "${APP}"
  WriteRegStr HKCU "${UNINST}" "DisplayIcon" "$INSTDIR\SwiftGet.exe,0"
  WriteRegStr HKCU "${UNINST}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${UNINST}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${UNINST}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${UNINST}" "NoModify" 1
  WriteRegDWORD HKCU "${UNINST}" "NoRepair" 1

  CreateShortcut "$SMPROGRAMS\${APP}.lnk" "$INSTDIR\SwiftGet.exe" "" "$INSTDIR\SwiftGet.exe" 0 \
    SW_SHOWNORMAL "" "Fast download manager"
  ; Browsers find SwiftGet's native host by itself: SwiftGet registers it every time it starts.
SectionEnd

Section "Video downloads (yt-dlp and ffmpeg)" SecTools
  !include "${LISTS}\tools_install.nsh"
SectionEnd

Section "Desktop shortcut" SecDesktop
  CreateShortcut "$DESKTOP\${APP}.lnk" "$INSTDIR\SwiftGet.exe" "" "$INSTDIR\SwiftGet.exe" 0
SectionEnd

Section "Open magnet links and .torrent files" SecAssoc
  ; The same keys that Options › General › "Open .torrent files and magnet links" writes.
  WriteRegStr HKCU "Software\Classes\.torrent" "" "SwiftGet.torrent"
  WriteRegStr HKCU "Software\Classes\.torrent" "Content Type" "application/x-bittorrent"
  WriteRegStr HKCU "Software\Classes\.torrent\OpenWithProgids" "SwiftGet.torrent" ""
  WriteRegStr HKCU "Software\Classes\SwiftGet.torrent" "" "Torrent file"
  WriteRegStr HKCU "Software\Classes\SwiftGet.torrent\DefaultIcon" "" '"$INSTDIR\SwiftGet.exe",0'
  WriteRegStr HKCU "Software\Classes\SwiftGet.torrent\shell\open\command" "" '${OPEN_CMD}'
  WriteRegStr HKCU "Software\Classes\magnet" "" "URL:Magnet link"
  WriteRegStr HKCU "Software\Classes\magnet" "URL Protocol" ""
  WriteRegStr HKCU "Software\Classes\magnet\DefaultIcon" "" '"$INSTDIR\SwiftGet.exe",0'
  WriteRegStr HKCU "Software\Classes\magnet\shell\open\command" "" '${OPEN_CMD}'
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'
SectionEnd

Section /o "Start with Windows (in the notification area)" SecAutostart
  WriteRegStr HKCU "${RUNKEY}" "${APP}" '"$INSTDIR\SwiftGet.exe" --minimized'
SectionEnd

Section "-size"
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKCU "${UNINST}" "EstimatedSize" "$0"
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecMain} "The download manager, its console tool (swiftget-cli) and the browser extension."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecTools} "yt-dlp and ffmpeg, for downloading from video pages (about 150 MB)."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecDesktop} "A SwiftGet icon on the desktop."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecAssoc} "Open .torrent files and magnet links with SwiftGet. You can change this later in Options."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecAutostart} "Start SwiftGet in the notification area when you sign in, so scheduled queues and browser downloads always work."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

; --------------------------------------------------------------------------------------------

Section "un.${APP}" UnSecMain
  SectionIn RO
  Call un.CloseSwiftGet
  Delete "$SMPROGRAMS\${APP}.lnk"
  Delete "$DESKTOP\${APP}.lnk"
  ReadRegStr $0 HKCU "${RUNKEY}" "${APP}"
  ${If} $0 == '"$INSTDIR\SwiftGet.exe" --minimized'
    DeleteRegValue HKCU "${RUNKEY}" "${APP}"
  ${EndIf}

  ; File types: only what is still SwiftGet's.
  ReadRegStr $0 HKCU "Software\Classes\.torrent" ""
  ${If} $0 == "SwiftGet.torrent"
    DeleteRegValue HKCU "Software\Classes\.torrent" ""
  ${EndIf}
  DeleteRegValue HKCU "Software\Classes\.torrent\OpenWithProgids" "SwiftGet.torrent"
  DeleteRegKey HKCU "Software\Classes\SwiftGet.torrent"
  ReadRegStr $0 HKCU "Software\Classes\magnet\shell\open\command" ""
  ${If} $0 == '${OPEN_CMD}'
    DeleteRegKey HKCU "Software\Classes\magnet"
  ${EndIf}
  System::Call 'shell32::SHChangeNotify(i 0x08000000, i 0, p 0, p 0)'

  ; The browsers' entries for the native host.
  DeleteRegKey HKCU "Software\Google\Chrome\NativeMessagingHosts\${HOST}"
  DeleteRegKey HKCU "Software\Microsoft\Edge\NativeMessagingHosts\${HOST}"
  DeleteRegKey HKCU "Software\Chromium\NativeMessagingHosts\${HOST}"
  DeleteRegKey HKCU "Software\Mozilla\NativeMessagingHosts\${HOST}"

  DeleteRegKey HKCU "${UNINST}"
  DeleteRegKey HKCU "Software\SwiftGet"

  ; Only the files this setup put there: the folder may have been chosen by hand and hold other things.
  !include "${LISTS}\uninstall.nsh"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd

Section /o "un.Also delete my settings and download list" UnSecData
  RMDir /r "$LOCALAPPDATA\SwiftGet"
SectionEnd

!insertmacro MUI_UNFUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${UnSecMain} "Removes the program. Your downloaded files are never touched."
  !insertmacro MUI_DESCRIPTION_TEXT ${UnSecData} "Settings, queues, the download list and unfinished parts' bookkeeping in %LOCALAPPDATA%\SwiftGet."
!insertmacro MUI_UNFUNCTION_DESCRIPTION_END
