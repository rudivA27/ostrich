; Ostrich Historian installer (NSIS 3). Built by build-installer.sh from published
; .NET output; see installer/README.md.
Unicode true
ManifestDPIAware true
SetCompressor /SOLID lzma
SetCompressorDictSize 64

!ifndef VERSION
  !define VERSION "0.1.0"
!endif
!ifndef STAGE
  !define STAGE "stage"
!endif
!ifndef OUTFILE
  !define OUTFILE "OstrichSetup-${VERSION}.exe"
!endif

!define PRODUCT "Ostrich Historian"
!define UNINSTKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\OstrichHistorian"
!define DEFAULT_PG_INSTALLER "https://get.enterprisedb.com/postgresql/postgresql-17.12-1-windows-x64.exe"

Name "${PRODUCT} ${VERSION}"
OutFile "${OUTFILE}"
InstallDir "$PROGRAMFILES64\Ostrich"
InstallDirRegKey HKLM "${UNINSTKEY}" "InstallLocation"
RequestExecutionLevel admin
BrandingText "${PRODUCT} ${VERSION}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "ProductName" "${PRODUCT}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "FileDescription" "${PRODUCT} setup"
VIAddVersionKey "CompanyName" "Ostrich"
VIAddVersionKey "LegalCopyright" "Ostrich"

!include "MUI2.nsh"
!include "nsDialogs.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "Sections.nsh"
!include "FileFunc.nsh"

!define MUI_ICON "ostrich.ico"
!define MUI_UNICON "ostrich.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TEXT "This installs ${PRODUCT} ${VERSION}.$\r$\n$\r$\nOn the site server choose Ostrich Server: it installs PostgreSQL 17 with TimescaleDB (if needed), the Ostrich database and the configuration web interface.$\r$\n$\r$\nOn a SCADA or OPC UA server choose Ostrich Collector.$\r$\n$\r$\nSupported: Windows Server 2022, Windows Server 2025 and Windows 11 Pro (64-bit)."
!define MUI_FINISHPAGE_RUN
!define MUI_FINISHPAGE_RUN_TEXT "Open the Ostrich configuration page"
!define MUI_FINISHPAGE_RUN_FUNCTION OpenBrowser

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_COMPONENTS
!insertmacro MUI_PAGE_DIRECTORY
Page custom DatabasePage DatabasePageLeave
Page custom CollectorPage CollectorPageLeave
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"

Var PgPassword
Var PgInstaller
Var WebPort
Var PgFound
Var hPassword
Var hInstaller
Var hPort
Var PgRoot
Var ServerUrl
Var hServerUrl
Var SqlClients
Var hSqlClients

Section "-Stop running services"
  SetOutPath "$INSTDIR"
  nsExec::Exec 'powershell.exe -NoProfile -Command "Stop-Service OstrichServer,OstrichBackup,OstrichCollector -Force -ErrorAction SilentlyContinue"'
  Pop $0
SectionEnd

Section "Ostrich Server (database + configuration web interface)" SecServer
  SetOutPath "$INSTDIR\server"
  File /r "${STAGE}\server\*.*"
  SetOutPath "$INSTDIR\migrator"
  File /r "${STAGE}\migrator\*.*"
  SetOutPath "$INSTDIR\backup"
  File /r "${STAGE}\backup\*.*"
  SetOutPath "$INSTDIR\setup"
  File "${STAGE}\setup\timescaledb.zip"
  File "${STAGE}\setup\timescaledb.version"
  File "Setup-OstrichServer.ps1"
  File "Set-OstrichSqlAccess.ps1"

  DetailPrint "Setting up PostgreSQL, TimescaleDB, the Ostrich database and the Ostrich Server service..."
  DetailPrint "(Installing PostgreSQL can take several minutes. Log: $COMMONPROGRAMDATA\Ostrich\logs)"
  System::Call 'Kernel32::SetEnvironmentVariable(t "OSTRICH_PG_PASSWORD", t "$PgPassword")i'
  ${If} $PgFound == "1"
    StrCpy $1 ""
  ${Else}
    StrCpy $1 '-PostgresInstaller "$PgInstaller"'
  ${EndIf}
  StrCpy $2 $SqlClients
  ${If} $2 == ""
    StrCpy $2 "none"
  ${EndIf}
  nsExec::ExecToLog 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\setup\Setup-OstrichServer.ps1" -InstallDir "$INSTDIR" -WebPort $WebPort -PgRoot "$PgRoot" -SqlClients "$2" $1'
  Pop $0
  System::Call 'Kernel32::SetEnvironmentVariable(t "OSTRICH_PG_PASSWORD", p 0)i'
  ${If} $0 != "0"
    MessageBox MB_ICONSTOP|MB_OK "Ostrich Server setup failed (code $0).$\r$\n$\r$\nSee the details above and the log in $COMMONPROGRAMDATA\Ostrich\logs. You can run this installer again after fixing the problem." /SD IDOK
    Abort
  ${EndIf}

  CreateDirectory "$SMPROGRAMS\Ostrich"
  WriteINIStr "$SMPROGRAMS\Ostrich\Ostrich configuration.url" "InternetShortcut" "URL" "http://localhost:$WebPort/"
  WriteRegStr HKLM "Software\Ostrich" "WebPort" "$WebPort"
  WriteRegStr HKLM "Software\Ostrich" "SqlClients" "$SqlClients"
SectionEnd

Section "Ostrich Collector (on SCADA / OPC UA servers)" SecCollector
  SetOutPath "$INSTDIR\collector"
  File /r "${STAGE}\collector\*.*"
  SetOutPath "$INSTDIR\setup"
  File "Setup-OstrichCollector.ps1"
  DetailPrint "Installing the Ostrich Collector service..."
  ${If} ${SectionIsSelected} ${SecServer}
    StrCpy $ServerUrl "http://localhost:$WebPort/"
  ${EndIf}
  nsExec::ExecToLog 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\setup\Setup-OstrichCollector.ps1" -InstallDir "$INSTDIR" -ServerUrl "$ServerUrl"'
  Pop $0
  ${If} $0 != "0"
    MessageBox MB_ICONSTOP|MB_OK "Ostrich Collector setup failed (code $0). See $COMMONPROGRAMDATA\Ostrich\logs." /SD IDOK
    Abort
  ${EndIf}
  ${If} $ServerUrl != ""
    WriteRegStr HKLM "Software\Ostrich" "ServerUrl" "$ServerUrl"
  ${EndIf}
  ; Diagnostics: status (buffer, last upload, errors) and a step-by-step connection test.
  CreateDirectory "$SMPROGRAMS\Ostrich"
  CreateShortCut "$SMPROGRAMS\Ostrich\Ostrich Collector status.lnk" "$INSTDIR\collector\Ostrich.Collector.exe" "status --watch" "$INSTDIR\collector\Ostrich.Collector.exe"
  CreateShortCut "$SMPROGRAMS\Ostrich\Ostrich Collector connection test.lnk" "$SYSDIR\cmd.exe" '/k ""$INSTDIR\collector\Ostrich.Collector.exe" test"' "$INSTDIR\collector\Ostrich.Collector.exe"
  CreateShortCut "$SMPROGRAMS\Ostrich\Ostrich logs.lnk" "$COMMONPROGRAMDATA\Ostrich\logs"
SectionEnd

Section /o "OPC UA test server (simulated plant, for trials only)" SecSim
  SetOutPath "$INSTDIR\tools\opcua-sim"
  File /r "${STAGE}\opcua-sim\*.*"
  FileOpen $0 "$INSTDIR\tools\opcua-sim\Start OPC UA test server.cmd" w
  FileWrite $0 '@echo off$\r$\ntitle Ostrich OPC UA test server$\r$\n"%~dp0ostrich-opcua-sim.exe" %*$\r$\npause$\r$\n'
  FileClose $0
  CreateDirectory "$SMPROGRAMS\Ostrich"
  CreateShortcut "$SMPROGRAMS\Ostrich\OPC UA test server.lnk" "$INSTDIR\tools\opcua-sim\Start OPC UA test server.cmd"
SectionEnd

Section "-Uninstaller"
  SetOutPath "$INSTDIR\setup"
  File "Remove-OstrichServices.ps1"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayName" "${PRODUCT}"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKLM "${UNINSTKEY}" "Publisher" "Ostrich"
  WriteRegStr HKLM "${UNINSTKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINSTKEY}" "DisplayIcon" "$INSTDIR\Uninstall.exe"
  WriteRegStr HKLM "${UNINSTKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
SectionEnd

!insertmacro MUI_FUNCTION_DESCRIPTION_BEGIN
  !insertmacro MUI_DESCRIPTION_TEXT ${SecServer} "For the site server: PostgreSQL 17 + TimescaleDB, the Ostrich database, the web interface (reports, trends, configuration) and the backup service."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecCollector} "For SCADA or OPC UA servers (WinCC, Ignition): the collector Windows service. It can also run on the site server."
  !insertmacro MUI_DESCRIPTION_TEXT ${SecSim} "A simulated plant OPC UA server (opc.tcp://localhost:4841) for trying Ostrich without a SCADA. Started from the Start menu; not a service."
!insertmacro MUI_FUNCTION_DESCRIPTION_END

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "Ostrich needs 64-bit Windows."
    Abort
  ${EndIf}
  SetRegView 64
  StrCpy $WebPort "5080"
  ReadRegStr $0 HKLM "Software\Ostrich" "WebPort"
  ${If} $0 != ""
    StrCpy $WebPort $0
  ${EndIf}
  StrCpy $PgInstaller "${DEFAULT_PG_INSTALLER}"
  StrCpy $PgRoot "$PROGRAMFILES64\PostgreSQL\17"

  ; Unattended install: OstrichSetup.exe /S /PGPASSWORD=... [/PGINSTALLER=url-or-path] [/PGROOT=dir] [/WEBPORT=5080]
  ;   [/COLLECTORONLY /SERVERURL=http://site-server:5080/] [/SIMULATOR]
  ;   [/SQLCLIENTS="192.168.2.0/24,10.0.0.5"]  (quote the value: it contains slashes; "none" turns remote SQL off)
  ${GetParameters} $R0
  ClearErrors
  ${GetOptions} $R0 "/PGPASSWORD=" $0
  ${IfNot} ${Errors}
    StrCpy $PgPassword $0
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/PGINSTALLER=" $0
  ${IfNot} ${Errors}
    StrCpy $PgInstaller $0
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/PGROOT=" $0
  ${IfNot} ${Errors}
    StrCpy $PgRoot $0
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/WEBPORT=" $0
  ${IfNot} ${Errors}
    StrCpy $WebPort $0
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/COLLECTORONLY" $0
  ${IfNot} ${Errors}
    !insertmacro UnselectSection ${SecServer}
  ${EndIf}
  ClearErrors
  ${GetOptions} $R0 "/SIMULATOR" $0
  ${IfNot} ${Errors}
    !insertmacro SelectSection ${SecSim}
  ${EndIf}
  ReadRegStr $SqlClients HKLM "Software\Ostrich" "SqlClients"
  ClearErrors
  ${GetOptions} $R0 "/SQLCLIENTS=" $0
  ${IfNot} ${Errors}
    StrCpy $SqlClients $0
  ${EndIf}
  ${If} $SqlClients == "none"
    StrCpy $SqlClients ""
  ${EndIf}
  ReadRegStr $ServerUrl HKLM "Software\Ostrich" "ServerUrl"
  ClearErrors
  ${GetOptions} $R0 "/SERVERURL=" $0
  ${IfNot} ${Errors}
    StrCpy $ServerUrl $0
  ${EndIf}

  StrCpy $PgFound "0"
  ${If} ${FileExists} "$PgRoot\bin\postgres.exe"
    StrCpy $PgFound "1"
  ${EndIf}
FunctionEnd

Function DatabasePage
  ${IfNot} ${SectionIsSelected} ${SecServer}
    Abort
  ${EndIf}
  !insertmacro MUI_HEADER_TEXT "Database" "PostgreSQL 17 and the Ostrich web interface"
  nsDialogs::Create 1018
  Pop $0

  ${If} $PgFound == "1"
    ${NSD_CreateLabel} 0 0 100% 24u "PostgreSQL 17 is already installed. Enter its superuser (postgres) password. Ostrich adds TimescaleDB and its own database; other databases are not touched."
  ${Else}
    ${NSD_CreateLabel} 0 0 100% 24u "PostgreSQL 17 will be installed. Choose the password for its superuser (postgres) and keep it safe: you need it for upgrades."
  ${EndIf}
  Pop $0
  ${NSD_CreateLabel} 0 28u 100% 10u "PostgreSQL superuser password (at least 8 characters):"
  Pop $0
  ${NSD_CreatePassword} 0 40u 60% 12u "$PgPassword"
  Pop $hPassword

  ${If} $PgFound == "1"
    StrCpy $hInstaller ""
  ${Else}
    ${NSD_CreateLabel} 0 60u 100% 18u "PostgreSQL 17 Windows x64 installer: a download URL, or the path of an installer you downloaded from postgresql.org/download/windows:"
    Pop $0
    ${NSD_CreateText} 0 80u 80% 12u "$PgInstaller"
    Pop $hInstaller
    ${NSD_CreateBrowseButton} 82% 79u 18% 14u "Browse..."
    Pop $0
    ${NSD_OnClick} $0 BrowseInstaller
  ${EndIf}

  ${NSD_CreateLabel} 0 104u 30% 10u "Web interface port (http):"
  Pop $0
  ${NSD_CreateNumber} 0 116u 20% 12u "$WebPort"
  Pop $hPort
  ${NSD_CreateLabel} 32% 98u 68% 18u "SQL clients on other PCs (Ignition, Power BI): IP addresses or subnets, comma separated. Empty = none."
  Pop $0
  ${NSD_CreateText} 32% 116u 68% 12u "$SqlClients"
  Pop $hSqlClients
  nsDialogs::Show
FunctionEnd

; Collector-only installs ask where the Ostrich Server is. With the server on the same
; machine the collector uses http://localhost:<web port>/.
Function CollectorPage
  ${IfNot} ${SectionIsSelected} ${SecCollector}
    Abort
  ${EndIf}
  ${If} ${SectionIsSelected} ${SecServer}
    Abort
  ${EndIf}
  ${If} $ServerUrl == ""
    StrCpy $ServerUrl "http://ostrich-server:5080/"
  ${EndIf}
  !insertmacro MUI_HEADER_TEXT "Ostrich Server" "Where the collector sends its data"
  nsDialogs::Create 1018
  Pop $0
  ${NSD_CreateLabel} 0 0 100% 36u "The collector gets its configuration from the Ostrich Server and sends data there. Enter the address of the site server's Ostrich web interface. After installing, approve this collector on the server's Collectors page."
  Pop $0
  ${NSD_CreateLabel} 0 44u 100% 10u "Ostrich Server address:"
  Pop $0
  ${NSD_CreateText} 0 56u 80% 12u "$ServerUrl"
  Pop $hServerUrl
  nsDialogs::Show
FunctionEnd

Function CollectorPageLeave
  ${NSD_GetText} $hServerUrl $ServerUrl
  StrCpy $0 $ServerUrl 7
  StrCpy $1 $ServerUrl 8
  ${If} $0 != "http://"
  ${AndIf} $1 != "https://"
    MessageBox MB_ICONEXCLAMATION "Enter an address starting with http:// or https://, for example http://ostrich-server:5080/"
    Abort
  ${EndIf}
FunctionEnd

Function BrowseInstaller
  nsDialogs::SelectFileDialog open "" "Installer (*.exe)|*.exe"
  Pop $0
  ${If} $0 != ""
    ${NSD_SetText} $hInstaller $0
  ${EndIf}
FunctionEnd

Function DatabasePageLeave
  ${NSD_GetText} $hPassword $PgPassword
  ${NSD_GetText} $hPort $WebPort
  ${NSD_GetText} $hSqlClients $SqlClients
  ${If} $hInstaller != ""
    ${NSD_GetText} $hInstaller $PgInstaller
  ${EndIf}
  StrLen $0 $PgPassword
  ${If} $0 < 8
    MessageBox MB_ICONEXCLAMATION "Enter a PostgreSQL superuser password of at least 8 characters."
    Abort
  ${EndIf}
  ${If} $PgPassword != ""
    ; Quotes would break the command line handed to the PostgreSQL installer.
    Push $PgPassword
    Push '"'
    Call StrContains
    Pop $0
    ${If} $0 == "1"
      MessageBox MB_ICONEXCLAMATION "The password cannot contain double quotes."
      Abort
    ${EndIf}
  ${EndIf}
  Push $SqlClients
  Push '"'
  Call StrContains
  Pop $0
  ${If} $0 == "1"
    MessageBox MB_ICONEXCLAMATION "SQL clients: enter IP addresses or subnets such as 192.168.2.0/24, without quotes."
    Abort
  ${EndIf}
  ${If} $WebPort < 1
  ${OrIf} $WebPort > 65535
    MessageBox MB_ICONEXCLAMATION "Enter a port between 1 and 65535."
    Abort
  ${EndIf}
  ${If} $PgFound != "1"
  ${AndIf} $PgInstaller == ""
    MessageBox MB_ICONEXCLAMATION "Enter a download URL or the path of the PostgreSQL 17 installer."
    Abort
  ${EndIf}
FunctionEnd

; StrContains: pushes "1" if the needle (top of stack) is in the haystack, else "0".
Function StrContains
  Exch $R1 ; needle
  Exch
  Exch $R2 ; haystack
  Push $R3
  Push $R4
  Push $R5
  StrLen $R3 $R1
  StrCpy $R4 0
  StrCpy $R5 "0"
  loop:
    StrCpy $0 $R2 $R3 $R4
    StrCmp $0 "" done
    StrCmp $0 $R1 found
    IntOp $R4 $R4 + 1
    Goto loop
  found:
    StrCpy $R5 "1"
  done:
  StrCpy $0 $R5
  Pop $R5
  Pop $R4
  Pop $R3
  Pop $R2
  Pop $R1
  Push $0
FunctionEnd

Function OpenBrowser
  ${If} ${SectionIsSelected} ${SecServer}
    ExecShell "open" "http://localhost:$WebPort/"
  ${EndIf}
FunctionEnd

Section "Uninstall"
  SetRegView 64
  nsExec::ExecToLog 'powershell.exe -NoProfile -ExecutionPolicy Bypass -File "$INSTDIR\setup\Remove-OstrichServices.ps1"'
  Pop $0
  RMDir /r "$INSTDIR\server"
  RMDir /r "$INSTDIR\migrator"
  RMDir /r "$INSTDIR\backup"
  RMDir /r "$INSTDIR\collector"
  RMDir /r "$INSTDIR\tools"
  RMDir /r "$INSTDIR\setup"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
  RMDir /r "$SMPROGRAMS\Ostrich"
  DeleteRegKey HKLM "${UNINSTKEY}"
  DeleteRegKey HKLM "Software\Ostrich"
  MessageBox MB_ICONINFORMATION|MB_OK "Ostrich was removed. The database (with all history) and PostgreSQL were kept, as was $COMMONPROGRAMDATA\Ostrich. Remove them separately if you really want to." /SD IDOK
SectionEnd
