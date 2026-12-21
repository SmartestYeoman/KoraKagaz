@echo off
setlocal EnableDelayedExpansion
cd /d "%~dp0"

set "DOTNET=dotnet"
where dotnet >nul 2>nul
if errorlevel 1 (
    if exist "%ProgramFiles%\dotnet\dotnet.exe" (
        set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
    ) else (
        echo [ERROR] .NET 10 SDK was not found.
        echo Install it in PowerShell with:  winget install Microsoft.DotNet.SDK.10
        exit /b 1
    )
)

set "OUT_DIR=%~dp0dist\KoraKagaz_win-x64"

echo ============================================================================
echo  KoraKagaz v2.0.5 - Production Release Publish (win-x64 Self-Contained)
echo ============================================================================
echo.
echo [1/4] Cleaning previous publish output...
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%"

echo.
echo [2/4] Publishing standalone Release binary (ReadyToRun, zero PDBs)...
"%DOTNET%" publish "%~dp0KoraKagaz.csproj" ^
    -c Release ^
    -r win-x64 ^
    --self-contained true ^
    -p:PublishSingleFile=false ^
    -p:PublishReadyToRun=true ^
    -p:DebugType=none ^
    -p:DebugSymbols=false ^
    -o "%OUT_DIR%"
if errorlevel 1 (
    echo [ERROR] dotnet publish failed.
    exit /b 1
)

if not exist "%OUT_DIR%\KoraKagaz.exe" (
    echo [ERROR] KoraKagaz.exe missing from publish output!
    exit /b 1
)
if not exist "%OUT_DIR%\KoraKagaz_Doc.ico" (
    if exist "%~dp0KoraKagaz_Doc.ico" copy /y "%~dp0KoraKagaz_Doc.ico" "%OUT_DIR%\KoraKagaz_Doc.ico" >nul
)
if not exist "%OUT_DIR%\KoraKagaz_Doc.ico" (
    echo [ERROR] KoraKagaz_Doc.ico missing from publish output!
    exit /b 1
)
if not exist "%OUT_DIR%\tessdata\hin.traineddata" (
    echo [ERROR] Offline Hindi OCR model tessdata\hin.traineddata missing from publish output!
    exit /b 1
)
if not exist "%OUT_DIR%\tessdata\eng.traineddata" (
    echo [ERROR] Offline English OCR model tessdata\eng.traineddata missing from publish output!
    exit /b 1
)

REM Guarantee pdfium.dll is right beside KoraKagaz.exe (covers all NuGet native layouts)
if not exist "%OUT_DIR%\pdfium.dll" (
    if exist "%OUT_DIR%\runtimes\win-x64\native\pdfium.dll" (
        copy /y "%OUT_DIR%\runtimes\win-x64\native\pdfium.dll" "%OUT_DIR%\pdfium.dll" >nul
    ) else if exist "%OUT_DIR%\x64\pdfium.dll" (
        copy /y "%OUT_DIR%\x64\pdfium.dll" "%OUT_DIR%\pdfium.dll" >nul
    )
)
if not exist "%OUT_DIR%\pdfium.dll" (
    echo [ERROR] pdfium.dll was not found in "%OUT_DIR%"!
    exit /b 1
)

echo.
echo [3/4] Digitally signing KoraKagaz.exe ^& KoraKagaz.dll (SmartestYeoman / Contributor: Gemini)...
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0sign_build.ps1" ^
    -TargetFiles "%OUT_DIR%\KoraKagaz.exe;%OUT_DIR%\KoraKagaz.dll" ^
    -ExportCerPath "%~dp0dist\SmartestYeoman_KoraKagaz_CodeSign.cer"
if errorlevel 1 (
    echo [ERROR] Code signing failed.
    exit /b 1
)

echo.
echo [4/4] Smoke-testing signed standalone KoraKagaz.exe...
"%OUT_DIR%\KoraKagaz.exe" --smoke-test
if errorlevel 1 (
    echo [ERROR] Published KoraKagaz.exe failed standalone self-test!
    exit /b 1
)

echo.
echo [OK] Standalone Release build verified at:
echo      %OUT_DIR%\KoraKagaz.exe
exit /b 0
