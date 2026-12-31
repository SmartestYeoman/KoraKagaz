@echo off
setlocal
cd /d "%~dp0"

if /i not "%~1"=="--skip-publish" (
    call "%~dp0publish_release.bat"
    if errorlevel 1 (
        echo.
        echo [ERROR] Release publish failed. Installer was not built.
        pause
        exit /b 1
    )
)

set "ISCC="
for /f "delims=" %%W in ('where ISCC.exe 2^>nul') do if not defined ISCC set "ISCC=%%W"
if not defined ISCC if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC if exist "%LocalAppData%\Programs\Inno Setup 6\ISCC.exe" set "ISCC=%LocalAppData%\Programs\Inno Setup 6\ISCC.exe"

if not defined ISCC goto :no_iscc
echo.
echo [ERROR] Inno Setup 6 (ISCC.exe) was not found.
echo Install it in PowerShell with:
echo     winget install JRSoftware.InnoSetup
echo Then close/reopen the terminal and run:
echo     build_installer.bat --skip-publish
pause
exit /b 1
