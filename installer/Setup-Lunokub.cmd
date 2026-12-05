@echo off
setlocal
set "LUNOKUB_INSTALL_FOLDER=%LOCALAPPDATA%\Programs\Lunokub\Preview-%RANDOM%-%RANDOM%"
set "LUNOKUB_APP_ARCHIVE=%~dp0Lunokub-App.zip"
if not exist "%LUNOKUB_APP_ARCHIVE%" set "LUNOKUB_APP_ARCHIVE=%~dp0..\Lunokub-App.zip"
if not exist "%LUNOKUB_APP_ARCHIVE%" (
    echo Extract both files from the Windows download before running Setup.
    exit /b 1
)
if exist "%LUNOKUB_INSTALL_FOLDER%" exit /b 1
mkdir "%LUNOKUB_INSTALL_FOLDER%" || exit /b 1
"%SystemRoot%\System32\tar.exe" -xf "%LUNOKUB_APP_ARCHIVE%" -C "%LUNOKUB_INSTALL_FOLDER%" || exit /b 1
if not exist "%LUNOKUB_INSTALL_FOLDER%\Lunokub.exe" exit /b 1
powershell.exe -NoProfile -NonInteractive -Command "$shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\Lunokub.lnk')); $shortcut.TargetPath = Join-Path $env:LUNOKUB_INSTALL_FOLDER 'Lunokub.exe'; $shortcut.WorkingDirectory = $env:LUNOKUB_INSTALL_FOLDER; $shortcut.Save()"
if errorlevel 1 (
    echo Start menu shortcut could not be created.
    echo Run "%LUNOKUB_INSTALL_FOLDER%\Lunokub.exe".
    exit /b 1
)
echo Lunokub is installed. Open it from the Windows Start menu.
exit /b 0
