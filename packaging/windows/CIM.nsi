Unicode true
RequestExecutionLevel admin
ManifestDPIAware true
ManifestSupportedOS all
!ifdef FastPreview
SetCompressor /SOLID zlib
!else
SetCompressor /SOLID lzma
SetCompressorDictSize 16
!endif
CRCCheck force
AllowSkipFiles off
ShowInstDetails show
ShowUninstDetails show
!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "WordFunc.nsh"

!define App "CIM.Desktop.exe"
!define Arp "Software\Microsoft\Windows\CurrentVersion\Uninstall\CIM.Desktop"
Name "CIM"
OutFile "${Output}"
InstallDir "D:\CIM"
BrandingText "CIM   ${Version}   ·   Windows x64"
VIProductVersion "${Version}.0"
VIAddVersionKey /LANG=2052 "ProductName" "CIM"
VIAddVersionKey /LANG=2052 "FileDescription" "CIM 局域网聊天安装程序"
VIAddVersionKey /LANG=2052 "CompanyName" "CIM"
VIAddVersionKey /LANG=2052 "FileVersion" "${Version}.0"
VIAddVersionKey /LANG=2052 "ProductVersion" "${Version}"
VIAddVersionKey /LANG=2052 "LegalCopyright" "CIM contributors"

!define MUI_ICON "${Logo}"
!define MUI_UNICON "${Logo}"
!define MUI_WELCOMEFINISHPAGE_BITMAP "${Assets}\Dialog.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "${Assets}\Dialog.bmp"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP "${Assets}\Banner.bmp"
!define MUI_HEADERIMAGE_UNBITMAP "${Assets}\Banner.bmp"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "欢迎安装 CIM"
!define MUI_WELCOMEPAGE_TEXT "在同一局域网内聊天、传文件和开会。$\r$\n$\r$\n安装程序会为所有用户安装 CIM 和 .NET 11 运行时，无需联网。请先退出正在运行的 CIM。$\r$\n$\r$\n聊天记录和收发文件按 Windows 账户分别保存，升级和卸载都会保留。"
!insertmacro MUI_PAGE_WELCOME
!define MUI_DIRECTORYPAGE_TEXT_TOP "请选择 CIM 专用目录。默认在安装目录的 Data 文件夹内按账户保存本机资料。升级和卸载均保留资料及收发文件。"
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE CheckDestination
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "CIM 已安装"
!define MUI_FINISHPAGE_TEXT "点击“完成”即可开始使用。也可以稍后从桌面或开始菜单打开 CIM。$\r$\n$\r$\n首次运行后默认随 Windows 登录启动，可在个人设置中关闭。$\r$\n$\r$\n关闭聊天窗口会收起到系统托盘。右键点击托盘图标可以退出 CIM。"
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 CIM"
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchCIM
!insertmacro MUI_PAGE_FINISH
!define MUI_UNCONFIRMPAGE_TEXT_TOP "即将卸载 CIM。请先从系统托盘退出 CIM。只会移除程序、依赖和快捷方式，聊天记录和收发文件将保留。"
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!define MUI_FINISHPAGE_TEXT "已移除 CIM 程序。各用户的本机聊天记录和收发文件已保留。"
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "SimpChinese"

Var Previous
Var SetupMutex

; Ask the interactive desktop shell to open the client, instead of inheriting setup's admin token.
Function LaunchCIM
    ClearErrors
    Exec '"$WINDIR\explorer.exe" "$INSTDIR\${App}"'
    IfErrors 0 +2
    MessageBox MB_ICONINFORMATION|MB_OK "请从桌面快捷方式打开 CIM。"
FunctionEnd

!macro BeginSetup
    SetRegView 64
    SetShellVarContext all
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Global\CIM.Desktop.Setup") p.r0 ?e'
    StrCpy $SetupMutex $0
    Pop $1
    ${If} $1 == 183
        MessageBox MB_ICONINFORMATION|MB_OK "另一个 CIM 安装或卸载向导正在运行。请先完成该操作。" /SD IDOK
        Abort
    ${EndIf}
    ReadRegStr $Previous HKLM "${Arp}" "InstallLocation"
!macroend

Function .onInit
    ${IfNot} ${RunningX64}
        MessageBox MB_ICONSTOP|MB_OK "此版本需要 64 位 Windows。" /SD IDOK
        Abort
    ${EndIf}
    !insertmacro BeginSetup
    ${If} $Previous != ""
        StrCpy $INSTDIR "$Previous"
        ReadRegStr $0 HKLM "${Arp}" "DisplayVersion"
        ${VersionCompare} "$0" "${Version}" $1
        ${If} $1 == 1
            MessageBox MB_ICONSTOP|MB_OK "已安装较新版本的 CIM。" /SD IDOK
            Abort
        ${EndIf}
    ${ElseIf} $INSTDIR == "D:\CIM"
        System::Call 'kernel32::GetDriveTypeW(w "D:\") i.r0'
        ${If} $0 != 3
            StrCpy $INSTDIR "$PROGRAMFILES64\CIM"
        ${EndIf}
    ${EndIf}
FunctionEnd

Function un.onInit
    !insertmacro BeginSetup
    ${If} $Previous == ""
    ${OrIf} $Previous != $INSTDIR
        MessageBox MB_ICONSTOP|MB_OK "无法确认安装位置。请从 Windows 的“已安装的应用”中卸载 CIM。" /SD IDOK
        Abort
    ${EndIf}
FunctionEnd

; Never overwrite files managed by a different installer, or install to an unrelated directory.
Function CheckDestination
    ${If} $Previous != ""
        ${If} $INSTDIR != $Previous
            MessageBox MB_ICONSTOP|MB_OK "升级时请使用原目录 $Previous。如需移动，请先卸载原版。" /SD IDOK
            Abort
        ${EndIf}
        Return
    ${EndIf}
    IfFileExists "$INSTDIR\${App}" legacy 0
    IfFileExists "$INSTDIR\*.*" 0 valid
    FindFirst $0 $1 "$INSTDIR\*.*"
    loop:
        StrCmp $1 "" empty
        StrCmp $1 "." next
        StrCmp $1 ".." next
        ; A previous uninstall deliberately keeps the profiles and older chat attachments.
        StrCmp $1 "Data" 0 +2
        IfFileExists "$INSTDIR\Data\*.*" next 0
        StrCmp $1 "Files" 0 +2
        IfFileExists "$INSTDIR\Files\*.*" next 0
        FindClose $0
        MessageBox MB_ICONSTOP|MB_OK "这个目录里已有其他文件。请选择一个空的 CIM 专用目录。" /SD IDOK
        Abort
    next:
        FindNext $0 $1
        Goto loop
    empty:
        FindClose $0
    valid:
        Return
    legacy:
        MessageBox MB_ICONINFORMATION|MB_YESNO "该目录已有旧版 CIM。请在 Windows 的“已安装的应用”中卸载旧版，然后返回这里继续安装。卸载会保留聊天资料。$\r$\n$\r$\n现在打开应用管理页面吗？" /SD IDNO IDNO cancel
        ExecShell "open" "ms-settings:appsfeatures"
    cancel:
        Abort
FunctionEnd

!macro CheckClosed
    retry:
    IfFileExists "$INSTDIR\${App}" 0 ready
    System::Call 'kernel32::CreateFileW(w "$INSTDIR\${App}", i 0x80000000, i 0, p 0, i 3, i 128, p 0) p.r0'
    ${If} $0 == -1
        MessageBox MB_ICONEXCLAMATION|MB_RETRYCANCEL "CIM 正在运行或程序文件被占用。请右键点击托盘图标，选择“退出 CIM”，然后重试。" /SD IDCANCEL IDRETRY retry
        Abort
    ${EndIf}
    System::Call 'kernel32::CloseHandle(p r0)'
    ready:
!macroend

!macro CheckFolder Folder
    System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR\${Folder}") i.r0'
    ${If} $0 != -1
        IntOp $0 $0 & 0x400
        ${If} $0 != 0
            MessageBox MB_ICONSTOP|MB_OK "检测到目录链接，操作已停止。请检查 $INSTDIR\${Folder}。" /SD IDOK
            Abort
        ${EndIf}
    ${EndIf}
!macroend

; Create Data once. Local users may read/traverse this parent and create a directory
; there. Each client creates its own protected SID folder. Never reset existing ACLs.
Function PrepareData
    !insertmacro CheckFolder "Data"
    IfFileExists "$INSTDIR\Data\*.*" done 0
    System::Call 'advapi32::ConvertStringSecurityDescriptorToSecurityDescriptorW(w "D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;;0x1200ad;;;BU)", i 1, *p .r0, p 0) i.r1'
    StrCmp $1 0 failed
    System::Call '*(i 12, p r0, i 0) p.r1'
    System::Call 'kernel32::CreateDirectoryW(w "$INSTDIR\Data", p r1) i.r2'
    System::Free $1
    System::Call 'kernel32::LocalFree(p r0)'
    StrCmp $2 0 failed done
    failed:
        MessageBox MB_ICONSTOP|MB_OK "无法创建本机资料目录。请检查 $INSTDIR\Data 的访问权限。" /SD IDOK
        Abort
    done:
FunctionEnd

; Two runtime files shipped by 1.1.6 no longer exist on .NET 11. Leaving them
; behind blocks a later reinstall into the directory that still contains Data.
!macro RetireNet10 File
    ClearErrors
    GetDLLVersion "$INSTDIR\${File}" $0 $1
    ${IfNot} ${Errors}
        ${If} $0 == 0x000A0000
            Delete "$INSTDIR\${File}"
        ${EndIf}
    ${EndIf}
    ClearErrors
!macroend

Section "CIM" SecMain
    Call CheckDestination
    !insertmacro CheckClosed
    SetOutPath "$INSTDIR"
    !include "${Assets}\CheckFolders.nsh"
    Call PrepareData
    SetOverwrite on
    DetailPrint "正在安装 CIM 和 .NET 运行时…"
    !include "${Assets}\InstallFiles.nsh"
    File /oname=LICENSE.txt "${LicenseFile}"
    ${If} $Previous == $INSTDIR
        !insertmacro RetireNet10 "mscorrc.dll"
        !insertmacro RetireNet10 "mscordaccore_amd64_amd64_10.0.1626.57010.dll"
    ${EndIf}
    ClearErrors
    WriteUninstaller "$INSTDIR\Uninstall.exe"
    WriteRegStr HKLM "${Arp}" "DisplayName" "CIM 局域网聊天"
    WriteRegStr HKLM "${Arp}" "DisplayIcon" "$INSTDIR\${App}"
    WriteRegStr HKLM "${Arp}" "DisplayVersion" "${Version}"
    WriteRegStr HKLM "${Arp}" "Publisher" "CIM"
    WriteRegStr HKLM "${Arp}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKLM "${Arp}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegDWORD HKLM "${Arp}" "EstimatedSize" ${InstalledKB}
    WriteRegDWORD HKLM "${Arp}" "NoModify" 1
    WriteRegDWORD HKLM "${Arp}" "NoRepair" 1
    IfErrors 0 shortcuts
        MessageBox MB_ICONSTOP|MB_OK "无法注册卸载程序，请检查安装目录和管理员权限。" /SD IDOK
        Abort
    shortcuts:
    CreateShortcut "$DESKTOP\CIM.lnk" "$INSTDIR\${App}"
    CreateDirectory "$SMPROGRAMS\CIM"
    CreateShortcut "$SMPROGRAMS\CIM\CIM.lnk" "$INSTDIR\${App}"
    CreateShortcut "$SMPROGRAMS\CIM\卸载 CIM.lnk" "$INSTDIR\Uninstall.exe"
SectionEnd

Section "Uninstall"
    !insertmacro CheckClosed
    SetOutPath "$TEMP"
    !include "${Assets}\CheckFolders.nsh"
    ClearErrors
    ; Exact build-time names only. No recursive removal and no runtime input from disk.
    !include "${Assets}\UninstallFiles.nsh"
    IfErrors 0 deregister
        MessageBox MB_ICONEXCLAMATION|MB_OK "有程序文件仍在使用。请关闭 CIM 后再次运行卸载程序。" /SD IDOK
        Abort
    deregister:
    !include "${Assets}\RemoveFolders.nsh"
    ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "CIM"
    ${If} $0 == '"$INSTDIR\${App}" --startup'
        DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "CIM"
    ${EndIf}
    Delete "$DESKTOP\CIM.lnk"
    Delete "$SMPROGRAMS\CIM\CIM.lnk"
    Delete "$SMPROGRAMS\CIM\卸载 CIM.lnk"
    RMDir "$SMPROGRAMS\CIM"
    DeleteRegKey HKLM "${Arp}"
    Delete "$INSTDIR\LICENSE.txt"
    Delete "$INSTDIR\Uninstall.exe"
    RMDir "$INSTDIR"
SectionEnd
