!include "MUI2.nsh"

Name "PriorityKeeper"
OutFile "Release\PriorityKeeperSetup.exe"
InstallDir "$PROGRAMFILES64\PriorityKeeper"
InstallDirRegKey HKLM "Software\PriorityKeeper" "InstallDir"
RequestExecutionLevel admin
SetCompressor /SOLID lzma

!define MUI_ABORTWARNING
!define MUI_ICON "app.ico"
!define MUI_UNICON "app.ico"
!define MUI_FINISHPAGE_RUN "$INSTDIR\PriorityKeeper.exe"
!define MUI_FINISHPAGE_RUN_TEXT "Launch PriorityKeeper"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_LICENSE "LICENSE"
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "English"

Section "PriorityKeeper" SecMain
    SetOutPath "$INSTDIR"
    File "Release\PriorityKeeper.exe"

    WriteRegStr HKLM "Software\PriorityKeeper" "InstallDir" "$INSTDIR"

    ; Start Menu shortcuts
    CreateDirectory "$SMPROGRAMS\PriorityKeeper"
    CreateShortcut "$SMPROGRAMS\PriorityKeeper\PriorityKeeper.lnk" "$INSTDIR\PriorityKeeper.exe"
    CreateShortcut "$SMPROGRAMS\PriorityKeeper\Uninstall PriorityKeeper.lnk" "$INSTDIR\Uninstall.exe"

    ; Desktop shortcut
    CreateShortcut "$DESKTOP\PriorityKeeper.lnk" "$INSTDIR\PriorityKeeper.exe"

    ; Uninstaller
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper" "DisplayName" "PriorityKeeper"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper" "InstallLocation" "$INSTDIR"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper" "DisplayVersion" "1.0"
    WriteRegStr HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper" "Publisher" "PriorityKeeper"
    WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper" "NoModify" 1
    WriteRegDWORD HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper" "NoRepair" 1
SectionEnd

Section "Uninstall"
    Delete "$INSTDIR\PriorityKeeper.exe"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"

    Delete "$DESKTOP\PriorityKeeper.lnk"
    Delete "$SMPROGRAMS\PriorityKeeper\PriorityKeeper.lnk"
    Delete "$SMPROGRAMS\PriorityKeeper\Uninstall PriorityKeeper.lnk"
    RMDir "$SMPROGRAMS\PriorityKeeper"

    DeleteRegKey HKLM "Software\Microsoft\Windows\CurrentVersion\Uninstall\PriorityKeeper"
    DeleteRegKey HKLM "Software\PriorityKeeper"
SectionEnd
