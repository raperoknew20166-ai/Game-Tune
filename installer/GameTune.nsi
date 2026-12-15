; GameTune — установщик (NSIS 3, Modern UI 2)
;
; Сборка:  makensis -DVERSION=0.5.0-preview.5 -DVIVERSION=0.5.0.5 -DSRC=<папка сборки> -DOUTFILE=<setup.exe> installer/GameTune.nsi
; В папке SRC должны лежать GameTune.exe, PresentMon\ и notices\ (как в artifacts\win-x64-<версия>).
;
; Правила (см. AGENTS.md): ставим только в собственную папку GameTune, удаляем только свои файлы,
; данные пользователя (настройки, журнал изменений) по умолчанию сохраняем — по журналу GameTune
; откатывает применённые изменения Windows.

Unicode true
Target amd64-unicode
ManifestDPIAware true
ManifestSupportedOS all
RequestExecutionLevel admin
SetCompressor /SOLID lzma
SetCompressorDictSize 64

!ifndef VERSION
  !error "Передайте -DVERSION=..."
!endif
!ifndef VIVERSION
  !error "Передайте -DVIVERSION=x.x.x.x"
!endif
!ifndef SRC
  !error "Передайте -DSRC=<папка с GameTune.exe>"
!endif
!ifndef OUTFILE
  !define OUTFILE "GameTune-Setup-${VERSION}.exe"
!endif

!define APP        "GameTune"
!define EXE        "GameTune.exe"
!define UNINST     "Uninstall.exe"
!define UNINSTKEY  "Software\Microsoft\Windows\CurrentVersion\Uninstall\GameTune"
!define ROOT       "${__FILEDIR__}/.."

Name "${APP}"
Caption "$(SetupCaption)"
UninstallCaption "$(UninstallCaption)"
OutFile "${OUTFILE}"
InstallDir "$PROGRAMFILES64\${APP}"
InstallDirRegKey HKLM "${UNINSTKEY}" "InstallLocation"
BrandingText "${APP} ${VERSION}"
SetFont "Segoe UI" 9
ShowInstDetails nevershow
ShowUninstDetails nevershow

VIProductVersion "${VIVERSION}"
VIFileVersion "${VIVERSION}"
VIAddVersionKey /LANG=1033 "ProductName" "${APP}"
VIAddVersionKey /LANG=1033 "FileDescription" "${APP} Setup"
VIAddVersionKey /LANG=1033 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=1033 "FileVersion" "${VERSION}"
VIAddVersionKey /LANG=1033 "CompanyName" "${APP}"
VIAddVersionKey /LANG=1033 "LegalCopyright" "${APP} contributors"

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "StrFunc.nsh"
!include "nsDialogs.nsh"
${StrStr}
${UnStrStr}

; ───── Оформление ─────
!define MUI_ICON   "${ROOT}/src/GameTune.App/Assets/gametune.ico"
!define MUI_UNICON "${ROOT}/src/GameTune.App/Assets/gametune.ico"
!define MUI_BGCOLOR   "101113"
!define MUI_TEXTCOLOR "F4F2EF"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_RIGHT
!define MUI_HEADERIMAGE_BITMAP   "${__FILEDIR__}/art/header.bmp"
!define MUI_HEADERIMAGE_UNBITMAP "${__FILEDIR__}/art/header.bmp"
!define MUI_HEADERIMAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_WELCOMEFINISHPAGE_BITMAP   "${__FILEDIR__}/art/welcome.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "${__FILEDIR__}/art/welcome.bmp"
!define MUI_WELCOMEFINISHPAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_UNWELCOMEFINISHPAGE_BITMAP_STRETCH AspectFitHeight
!define MUI_ABORTWARNING
!define MUI_UNABORTWARNING

; ───── Страницы установки ─────
!define MUI_WELCOMEPAGE_TITLE "$(WelcomeTitle)"
!define MUI_WELCOMEPAGE_TEXT  "$(WelcomeText)"
!insertmacro MUI_PAGE_WELCOME

!define MUI_DIRECTORYPAGE_TEXT_TOP "$(DirText)"
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE DirLeave
!insertmacro MUI_PAGE_DIRECTORY

!insertmacro MUI_PAGE_INSTFILES

!define MUI_FINISHPAGE_TITLE "$(FinishTitle)"
!define MUI_FINISHPAGE_TEXT  "$(FinishText)"
!define MUI_FINISHPAGE_RUN "$INSTDIR\${EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "$(RunApp)"
; Второй флажок финальной страницы — ярлык на рабочем столе (включён по умолчанию).
!define MUI_FINISHPAGE_SHOWREADME ""
!define MUI_FINISHPAGE_SHOWREADME_TEXT "$(DesktopShortcut)"
!define MUI_FINISHPAGE_SHOWREADME_FUNCTION CreateDesktopShortcut
!define MUI_FINISHPAGE_NOREBOOTSUPPORT
!insertmacro MUI_PAGE_FINISH

; ───── Страницы удаления ─────
UninstPage custom un.OptionsPage un.OptionsLeave
!insertmacro MUI_UNPAGE_INSTFILES
!define MUI_FINISHPAGE_TITLE "$(UnFinishTitle)"
!define MUI_FINISHPAGE_TEXT  "$(UnFinishText)"
!insertmacro MUI_UNPAGE_FINISH

; ───── Языки: язык Windows выбирается сам, английский — запасной ─────
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "Russian"
!insertmacro MUI_LANGUAGE "Ukrainian"

LangString SetupCaption ${LANG_ENGLISH}   "${APP} ${VERSION} Setup"
LangString SetupCaption ${LANG_RUSSIAN}   "Установка ${APP} ${VERSION}"
LangString SetupCaption ${LANG_UKRAINIAN} "Встановлення ${APP} ${VERSION}"
LangString UninstallCaption ${LANG_ENGLISH}   "Uninstall ${APP}"
LangString UninstallCaption ${LANG_RUSSIAN}   "Удаление ${APP}"
LangString UninstallCaption ${LANG_UKRAINIAN} "Видалення ${APP}"

LangString WelcomeTitle ${LANG_ENGLISH}   "Welcome to ${APP}"
LangString WelcomeTitle ${LANG_RUSSIAN}   "Добро пожаловать в ${APP}"
LangString WelcomeTitle ${LANG_UKRAINIAN} "Ласкаво просимо до ${APP}"
LangString WelcomeText ${LANG_ENGLISH}   "This wizard will install ${APP} ${VERSION} on your computer.$\r$\n$\r$\n${APP} is a free, open-source PC optimizer: Defender scan, Windows settings, drivers, BIOS and memory advice, hardware monitoring and in-game FPS.$\r$\n$\r$\nEvery change is reversible and recorded in a journal.$\r$\n$\r$\nClick Next to continue."
LangString WelcomeText ${LANG_RUSSIAN}   "Мастер установит ${APP} ${VERSION} на этот компьютер.$\r$\n$\r$\n${APP} — бесплатный оптимизатор ПК с открытым кодом: проверка Defender, настройки Windows, драйверы, советы по BIOS и памяти, мониторинг железа и FPS в играх.$\r$\n$\r$\nКаждое изменение обратимо и записывается в журнал.$\r$\n$\r$\nНажмите «Далее», чтобы продолжить."
LangString WelcomeText ${LANG_UKRAINIAN} "Майстер встановить ${APP} ${VERSION} на цей комп’ютер.$\r$\n$\r$\n${APP} — безплатний оптимізатор ПК з відкритим кодом: перевірка Defender, налаштування Windows, драйвери, поради щодо BIOS і пам’яті, моніторинг заліза та FPS в іграх.$\r$\n$\r$\nКожна зміна оборотна й записується в журнал.$\r$\n$\r$\nНатисніть «Далі», щоб продовжити."

LangString DirText ${LANG_ENGLISH}   "${APP} will be installed into the folder below. To use another folder, click Browse. The app takes about 150 MB."
LangString DirText ${LANG_RUSSIAN}   "${APP} будет установлен в указанную папку. Чтобы выбрать другую, нажмите «Обзор». Программа занимает около 150 МБ."
LangString DirText ${LANG_UKRAINIAN} "${APP} буде встановлено в зазначену папку. Щоб обрати іншу, натисніть «Огляд». Програма займає близько 150 МБ."

LangString FinishTitle ${LANG_ENGLISH}   "${APP} is installed"
LangString FinishTitle ${LANG_RUSSIAN}   "${APP} установлен"
LangString FinishTitle ${LANG_UKRAINIAN} "${APP} встановлено"
LangString FinishText ${LANG_ENGLISH}   "You can find ${APP} in the Start menu.$\r$\n$\r$\n${APP} works with administrator rights, so Windows will ask for permission each time it starts."
LangString FinishText ${LANG_RUSSIAN}   "${APP} появился в меню «Пуск».$\r$\n$\r$\n${APP} работает с правами администратора, поэтому Windows будет спрашивать разрешение при каждом запуске."
LangString FinishText ${LANG_UKRAINIAN} "${APP} з’явився в меню «Пуск».$\r$\n$\r$\n${APP} працює з правами адміністратора, тому Windows питатиме дозвіл під час кожного запуску."
LangString RunApp ${LANG_ENGLISH}   "Launch ${APP}"
LangString RunApp ${LANG_RUSSIAN}   "Запустить ${APP}"
LangString RunApp ${LANG_UKRAINIAN} "Запустити ${APP}"
LangString DesktopShortcut ${LANG_ENGLISH}   "Create a desktop shortcut"
LangString DesktopShortcut ${LANG_RUSSIAN}   "Создать ярлык на рабочем столе"
LangString DesktopShortcut ${LANG_UKRAINIAN} "Створити ярлик на робочому столі"
LangString ShortcutDesc ${LANG_ENGLISH}   "PC optimizer, drivers and FPS monitoring"
LangString ShortcutDesc ${LANG_RUSSIAN}   "Оптимизация ПК, драйверы и мониторинг FPS"
LangString ShortcutDesc ${LANG_UKRAINIAN} "Оптимізація ПК, драйвери та моніторинг FPS"

LangString AppRunning ${LANG_ENGLISH}   "${APP} is running.$\r$\n$\r$\nClose it (including the tray icon: right-click → Exit) and click Retry."
LangString AppRunning ${LANG_RUSSIAN}   "${APP} сейчас запущен.$\r$\n$\r$\nЗакройте его (и значок в трее: правый клик → «Выход») и нажмите «Повтор»."
LangString AppRunning ${LANG_UKRAINIAN} "${APP} зараз запущено.$\r$\n$\r$\nЗакрийте його (і значок у треї: правий клік → «Вихід») та натисніть «Повторити»."

LangString UnOptTitle ${LANG_ENGLISH}   "Uninstall ${APP}"
LangString UnOptTitle ${LANG_RUSSIAN}   "Удаление ${APP}"
LangString UnOptTitle ${LANG_UKRAINIAN} "Видалення ${APP}"
LangString UnOptSub ${LANG_ENGLISH}   "Choose what to remove together with the app."
LangString UnOptSub ${LANG_RUSSIAN}   "Выберите, что удалить вместе с программой."
LangString UnOptSub ${LANG_UKRAINIAN} "Оберіть, що видалити разом із програмою."
LangString UnOptText ${LANG_ENGLISH}   "${APP} will be removed from:$\r$\n$INSTDIR$\r$\n$\r$\nRemoving the app does not undo changes it made to Windows. If you want Windows back the way it was, open ${APP} first and use “Undo all GameTune changes”."
LangString UnOptText ${LANG_RUSSIAN}   "${APP} будет удалён из папки:$\r$\n$INSTDIR$\r$\n$\r$\nУдаление программы не отменяет изменений, которые она внесла в Windows. Если хотите вернуть всё как было, сначала откройте ${APP} и нажмите «Откатить все изменения GameTune»."
LangString UnOptText ${LANG_UKRAINIAN} "${APP} буде видалено з папки:$\r$\n$INSTDIR$\r$\n$\r$\nВидалення програми не скасовує змін, які вона внесла в Windows. Якщо хочете повернути все як було, спершу відкрийте ${APP} і натисніть «Скасувати всі зміни GameTune»."
LangString UnOptData ${LANG_ENGLISH}   "Also delete settings, history, the change journal and downloaded files"
LangString UnOptData ${LANG_RUSSIAN}   "Удалить также настройки, историю, журнал изменений и загруженные файлы"
LangString UnOptData ${LANG_UKRAINIAN} "Видалити також налаштування, історію, журнал змін і завантажені файли"
LangString UnOptDataNote ${LANG_ENGLISH}   "Without the journal, changes can no longer be undone automatically. Your BIOS files in Downloads are kept."
LangString UnOptDataNote ${LANG_RUSSIAN}   "Без журнала изменения уже нельзя будет откатить автоматически. Файлы BIOS в «Загрузках» останутся."
LangString UnOptDataNote ${LANG_UKRAINIAN} "Без журналу зміни вже не можна буде скасувати автоматично. Файли BIOS у «Завантаженнях» залишаться."
LangString UnFinishTitle ${LANG_ENGLISH}   "${APP} has been removed"
LangString UnFinishTitle ${LANG_RUSSIAN}   "${APP} удалён"
LangString UnFinishTitle ${LANG_UKRAINIAN} "${APP} видалено"
LangString UnFinishText ${LANG_ENGLISH}   "Thank you for using ${APP}."
LangString UnFinishText ${LANG_RUSSIAN}   "Спасибо, что пользовались ${APP}."
LangString UnFinishText ${LANG_UKRAINIAN} "Дякуємо, що користувалися ${APP}."

; ───── Проверка: GameTune не должен быть запущен (иначе файлы заняты) ─────
!macro CHECK_RUNNING_FN UN
Function ${UN}CheckRunning
  retry:
    nsExec::ExecToStack '"$SYSDIR\tasklist.exe" /FI "IMAGENAME eq ${EXE}" /NH /FO CSV'
    Pop $0
    Pop $1
    !if "${UN}" == "un."
      ${UnStrStr} $2 $1 '"${EXE}"'
    !else
      ${StrStr} $2 $1 '"${EXE}"'
    !endif
    ${If} $2 != ""
      IfSilent 0 +3
        SetErrorLevel 2
        Quit
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "$(AppRunning)" IDRETRY retry
      Quit
    ${EndIf}
FunctionEnd
!macroend
!insertmacro CHECK_RUNNING_FN ""
!insertmacro CHECK_RUNNING_FN "un."

; Установщик 64-битный (Target amd64-unicode): на 32-битной Windows он не запустится вовсе.
Function .onInit
  SetShellVarContext all
FunctionEnd

; Ставим только в собственную папку: «D:\Games» превращается в «D:\Games\GameTune».
Function DirLeave
  StrCpy $0 "$INSTDIR" "" -1
  ${If} $0 == "\"
    StrCpy $INSTDIR "$INSTDIR" -1
  ${EndIf}
  ${GetFileName} "$INSTDIR" $0
  ${If} $0 != "${APP}"
    StrCpy $INSTDIR "$INSTDIR\${APP}"
  ${EndIf}
FunctionEnd

Function CreateDesktopShortcut
  CreateShortcut "$DESKTOP\${APP}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0 SW_SHOWNORMAL "" "$(ShortcutDesc)"
FunctionEnd

Section "${APP}" SecMain
  SectionIn RO
  Call CheckRunning
  SetShellVarContext all

  SetOutPath "$INSTDIR"
  File "${SRC}/${EXE}"
  File "/oname=README.md" "${ROOT}/README.md"
  File "/oname=PRIVACY.md" "${ROOT}/PRIVACY.md"
  File "/oname=THIRD_PARTY_NOTICES.md" "${ROOT}/THIRD_PARTY_NOTICES.md"
  SetOutPath "$INSTDIR\PresentMon"
  File "${SRC}/PresentMon/PresentMon-2.6.0-x64.exe"
  File "${SRC}/PresentMon/LICENSE-PresentMon.txt"
  SetOutPath "$INSTDIR\notices"
  File "${SRC}/notices/*.*"
  SetOutPath "$INSTDIR"

  WriteUninstaller "$INSTDIR\${UNINST}"
  CreateShortcut "$SMPROGRAMS\${APP}.lnk" "$INSTDIR\${EXE}" "" "$INSTDIR\${EXE}" 0 SW_SHOWNORMAL "" "$(ShortcutDesc)"

  ; «Установленные приложения» в Параметрах Windows
  WriteRegStr   HKLM "${UNINSTKEY}" "DisplayName"          "${APP}"
  WriteRegStr   HKLM "${UNINSTKEY}" "DisplayVersion"       "${VERSION}"
  WriteRegStr   HKLM "${UNINSTKEY}" "Publisher"            "${APP}"
  WriteRegStr   HKLM "${UNINSTKEY}" "DisplayIcon"          "$INSTDIR\${EXE},0"
  WriteRegStr   HKLM "${UNINSTKEY}" "InstallLocation"      "$INSTDIR"
  WriteRegStr   HKLM "${UNINSTKEY}" "UninstallString"      '"$INSTDIR\${UNINST}"'
  WriteRegStr   HKLM "${UNINSTKEY}" "QuietUninstallString" '"$INSTDIR\${UNINST}" /S'
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINSTKEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKLM "${UNINSTKEY}" "EstimatedSize" "$0"
SectionEnd

; ───── Удаление ─────
Var RemoveData
Var RemoveDataBox

Function un.onInit
  SetShellVarContext all
  StrCpy $RemoveData 0
FunctionEnd

Function un.OptionsPage
  !insertmacro MUI_HEADER_TEXT "$(UnOptTitle)" "$(UnOptSub)"
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}
  ${NSD_CreateLabel} 0 0 100% 88u "$(UnOptText)"
  Pop $0
  ${NSD_CreateCheckbox} 0 96u 100% 12u "$(UnOptData)"
  Pop $RemoveDataBox
  ${NSD_CreateLabel} 12u 111u -12u 24u "$(UnOptDataNote)"
  Pop $0
  SetCtlColors $0 "808080" "transparent"
  ${If} $RemoveData == 1
    ${NSD_Check} $RemoveDataBox
  ${EndIf}
  nsDialogs::Show
FunctionEnd

Function un.OptionsLeave
  ${NSD_GetState} $RemoveDataBox $RemoveData
  ${If} $RemoveData == ${BST_CHECKED}
    StrCpy $RemoveData 1
  ${Else}
    StrCpy $RemoveData 0
  ${EndIf}
FunctionEnd

Section "Uninstall"
  Call un.CheckRunning
  SetShellVarContext all

  ; Только свои файлы — никаких RMDir /r по папке установки.
  Delete "$INSTDIR\${EXE}"
  Delete "$INSTDIR\README.md"
  Delete "$INSTDIR\PRIVACY.md"
  Delete "$INSTDIR\THIRD_PARTY_NOTICES.md"
  Delete "$INSTDIR\PresentMon\PresentMon-2.6.0-x64.exe"
  Delete "$INSTDIR\PresentMon\LICENSE-PresentMon.txt"
  RMDir  "$INSTDIR\PresentMon"
  Delete "$INSTDIR\notices\*.*"
  RMDir  "$INSTDIR\notices"
  Delete "$INSTDIR\${UNINST}"
  RMDir  "$INSTDIR"

  Delete "$SMPROGRAMS\${APP}.lnk"
  Delete "$DESKTOP\${APP}.lnk"
  DeleteRegKey HKLM "${UNINSTKEY}"

  ${If} $RemoveData == 1
    ; %ProgramData%\GameTune — загрузки драйверов и общие данные
    RMDir /r "$APPDATA\${APP}"
    ; %LOCALAPPDATA%\GameTune — настройки, история и журнал изменений текущего пользователя
    SetShellVarContext current
    RMDir /r "$LOCALAPPDATA\${APP}"
    SetShellVarContext all
  ${EndIf}
SectionEnd
