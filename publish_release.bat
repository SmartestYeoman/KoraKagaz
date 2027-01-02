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
echo  KoraKagaz v2.3.2 - Production Release Publish (win-x64 Self-Contained)
echo ============================================================================
echo.
if exist "%~dp0QA\SelfTest.cs" (
    echo [1/5] Running automated self-test ^& torture gate...
    "%DOTNET%" build "%~dp0KoraKagaz.csproj" -c Release -p:IncludeQaTools=true --no-restore >nul
    if errorlevel 1 (
        echo [ERROR] QA Release build failed. Aborting release publish.
        exit /b 1
    )
    "%DOTNET%" exec "%~dp0bin\Release\net10.0-windows10.0.19041.0\win-x64\KoraKagaz.dll" --self-test
    if errorlevel 1 (
        echo [ERROR] Self-test failed. Aborting release publish.
        exit /b 1
    )
) else (
    echo [1/5] Public release source detected ^(QA suite excluded^) - proceeding to Release publish ^& smoke test...
)

echo.
echo [2/5] Cleaning previous publish output...
if exist "%OUT_DIR%" rmdir /s /q "%OUT_DIR%"

echo.
echo [3/5] Publishing standalone Release binary (ReadyToRun, zero PDBs)...
"%DOTNET%" publish "%~dp0KoraKagaz.csproj" ^
    -c Release ^
    -r win-x64 ^
    --self-contained true ^
    -p:PublishSingleFile=false ^
    -p:PublishReadyToRun=true ^
    -p:DebugType=none ^
    -p:DebugSymbols=false ^
    -p:IncludeQaTools=false ^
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

REM Guarantee QPDF 11.9 native library + MinGW runtime DLLs are right beside KoraKagaz.exe
for %%D in (qpdf29.dll libgcc_s_seh-1.dll libstdc++-6.dll libwinpthread-1.dll) do (
    if not exist "%OUT_DIR%\%%D" (
        if exist "%OUT_DIR%\runtimes\win-x64\native\%%D" (
            copy /y "%OUT_DIR%\runtimes\win-x64\native\%%D" "%OUT_DIR%\%%D" >nul
        ) else if exist "%OUT_DIR%\x64\%%D" (
            copy /y "%OUT_DIR%\x64\%%D" "%OUT_DIR%\%%D" >nul
        )
    )
    if not exist "%OUT_DIR%\%%D" (
        echo [ERROR] Native QPDF runtime %%D was not found in "%OUT_DIR%"!
        exit /b 1
    )
)

echo.
if defined KORAKAGAZ_SIGN_THUMBPRINT (
    echo [4/5] Signing KoraKagaz.exe ^& KoraKagaz.dll...
    powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0sign_build.ps1" -TargetFiles "%OUT_DIR%\KoraKagaz.exe;%OUT_DIR%\KoraKagaz.dll" -Thumbprint "%KORAKAGAZ_SIGN_THUMBPRINT%"
    if errorlevel 1 exit /b 1
) else (
    echo [4/5] Not signed: KORAKAGAZ_SIGN_THUMBPRINT is not set.
)

echo.
echo [5/5] Smoke-testing KoraKagaz.exe...
"%OUT_DIR%\KoraKagaz.exe" --smoke-test
if errorlevel 1 (
    echo [ERROR] Published KoraKagaz.exe failed standalone self-test!
    exit /b 1
)

echo.
echo [OK] Standalone Release build verified at:
echo      %OUT_DIR%\KoraKagaz.exe
exit /b 0
