@echo off
setlocal EnableDelayedExpansion
cd /d "%~dp0"

set "VERSION=2.2.0"
set "PUB_DIR=%~dp0dist\KoraKagaz_win-x64"
set "STAGE_DIR=%~dp0dist\KoraKagaz_v%VERSION%_Portable_win-x64"
set "ZIP_PATH=%~dp0dist\KoraKagaz_v%VERSION%_Portable_win-x64.zip"

if /i not "%~1"=="--skip-publish" (
    call "%~dp0publish_release.bat"
    if errorlevel 1 (
        echo [ERROR] Release publish failed. Portable ZIP was not built.
        exit /b 1
    )
)

if not exist "%PUB_DIR%\KoraKagaz.exe" (
    echo [ERROR] "%PUB_DIR%\KoraKagaz.exe" not found. Run publish_release.bat first.
    exit /b 1
)

echo.
echo ============================================================================
echo  KoraKagaz v%VERSION% - Portable ZIP Packaging (Zero-Install win-x64)
echo ============================================================================
if exist "%STAGE_DIR%" rmdir /s /q "%STAGE_DIR%"
if exist "%ZIP_PATH%" del /f /q "%ZIP_PATH%"
mkdir "%STAGE_DIR%"

robocopy "%PUB_DIR%" "%STAGE_DIR%" /E /NFL /NDL /NJH /NJS /NC /NS >nul
if %errorlevel% GEQ 8 (
    echo [ERROR] Failed to stage portable directory.
    exit /b 1
)

copy /y "%~dp0LICENSE" "%STAGE_DIR%\LICENSE" >nul
copy /y "%~dp0THIRD_PARTY_NOTICES.md" "%STAGE_DIR%\THIRD_PARTY_NOTICES.md" >nul
if exist "%~dp0LICENSES" (
    robocopy "%~dp0LICENSES" "%STAGE_DIR%\LICENSES" /E /NFL /NDL /NJH /NJS /NC /NS >nul
    if %errorlevel% GEQ 8 (
        echo [ERROR] Failed to stage LICENSES folder.
        exit /b 1
    )
)

REM Enable true zero-trace portable storage (all settings, logs, stamps & recent files live in .\Data\)
echo KoraKagaz Portable Mode enabled. Remove this file to use %%LocalAppData%%\KoraKagaz.>"%STAGE_DIR%\portable.flag"
mkdir "%STAGE_DIR%\Data" 2>nul

(
    echo KoraKagaz v%VERSION% Portable ^(win-x64^)
    echo ==========================================
    echo 1. Run KoraKagaz.exe directly - no installer or Administrator rights required.
    echo 2. Because portable.flag sits next to KoraKagaz.exe, all settings, recent files,
    echo    redaction profiles, saved stamps, and logs are stored locally inside .\Data\.
    echo 3. Delete portable.flag if you prefer standard Windows %%LocalAppData%%\KoraKagaz storage.
)>"%STAGE_DIR%\PORTABLE_README.txt"

echo [1/2] Smoke-testing staged portable KoraKagaz.exe...
"%STAGE_DIR%\KoraKagaz.exe" --smoke-test
if errorlevel 1 (
    echo [ERROR] Staged portable KoraKagaz.exe failed --smoke-test!
    exit /b 1
)

echo [2/2] Compressing portable ZIP archive...
powershell -NoProfile -ExecutionPolicy Bypass -Command "Compress-Archive -Path '%STAGE_DIR%\*' -DestinationPath '%ZIP_PATH%' -CompressionLevel Optimal -Force; $sha=[System.Security.Cryptography.SHA256]::Create(); $fs=[System.IO.File]::OpenRead('%ZIP_PATH%'); try { $h=[System.BitConverter]::ToString($sha.ComputeHash($fs)).Replace('-','') } finally { $fs.Dispose(); $sha.Dispose() }; Write-Host ('[OK] Portable ZIP ready: ' + '%ZIP_PATH%'); Write-Host ('     SHA-256: ' + $h)"
if errorlevel 1 (
    echo [ERROR] Portable ZIP compression failed.
    exit /b 1
)

exit /b 0
