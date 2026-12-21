@echo off
setlocal
set "DOTNET=dotnet"
where dotnet >nul 2>nul
if errorlevel 1 (
    if exist "%ProgramFiles%\dotnet\dotnet.exe" (
        set "DOTNET=%ProgramFiles%\dotnet\dotnet.exe"
    ) else (
        echo .NET 10 SDK was not found.
        echo Install it in PowerShell with:  winget install Microsoft.DotNet.SDK.10
        pause
        exit /b 1
    )
)

echo Building and launching KoraKagaz...
"%DOTNET%" run -c Release --project "%~dp0KoraKagaz.csproj"
set "RC=%errorlevel%"
if not "%RC%"=="0" (
    echo.
    echo KoraKagaz exited with error code %RC%.
    pause
)
exit /b %RC%
