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
echo ============================================================================
echo  Compiling Windows Installer with Inno Setup 6...
echo ============================================================================
"%ISCC%" "%~dp0KoraKagaz_Setup.iss"
set "RC=%errorlevel%"
echo.
if not "%RC%"=="0" (
    echo [ERROR] Inno Setup failed with exit code %RC%.
    pause
    exit /b %RC%
)

set "SETUP=%~dp0dist\installer\KoraKagaz_Setup_2.3.0_x64.exe"
if defined KORAKAGAZ_SIGN_THUMBPRINT (
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0sign_build.ps1" -TargetFiles "%SETUP%" -Thumbprint "%KORAKAGAZ_SIGN_THUMBPRINT%"
    if errorlevel 1 exit /b 1
) else (
    echo Not signed: KORAKAGAZ_SIGN_THUMBPRINT is not set.
)
echo [OK] Installer ready: %SETUP%
exit /b 0

:no_iscc

echo.
echo ============================================================================
echo  Compiling Windows Installer with Inno Setup 6...
echo ============================================================================
"%ISCC%" "%~dp0KoraKagaz_Setup.iss"
set "RC=%errorlevel%"
echo.
if not "%RC%"=="0" (
    echo [ERROR] Inno Setup failed with exit code %RC%.
    pause
    exit /b %RC%
)

echo.
echo ============================================================================
echo  Digitally signing Windows Installer (SmartestYeoman / Contributor: Gemini)...
echo ============================================================================
if not defined KORAKAGAZ_SIGN_THUMBPRINT goto :unsigned
set "PSModulePath="
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0sign_build.ps1" -TargetFiles "%~dp0dist\installer\KoraKagaz_Setup_2.3.0_x64.exe" -ExportCerPath "%~dp0dist\SmartestYeoman_KoraKagaz_CodeSign.cer"
set "RC=%errorlevel%"
echo.
if "%RC%"=="0" (
    echo [SUCCESS] Signed Installer ready:
    echo           %~dp0dist\installer\KoraKagaz_Setup_2.3.0_x64.exe
    echo [INFO]    Public cert exported to:
    echo           %~dp0dist\SmartestYeoman_KoraKagaz_CodeSign.cer
) else (
    echo [ERROR] Installer signing failed with exit code %RC%.
)
pause
exit /b %RC%

:no_iscc
echo.
echo [ERROR] Inno Setup 6 (ISCC.exe) was not found.
echo Install it in PowerShell with:
echo     winget install JRSoftware.InnoSetup
echo Then close/reopen the terminal and run:
echo     build_installer.bat --skip-publish
pause
exit /b 1
