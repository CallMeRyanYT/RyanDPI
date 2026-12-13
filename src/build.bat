@echo off
setlocal

pushd "%~dp0"

set "APP_VER=4.0.0"
if exist "..\VERSION" (
    set /p APP_VER=<"..\VERSION"
)
set "APP_VER=%APP_VER: =%"

echo ============================================
echo   Building RyanPrivacy v%APP_VER% (Release - net8.0-windows)
echo ============================================
echo.

where dotnet >nul 2>&1
if errorlevel 1 (
    echo [ERROR] .NET SDK not found. Please install .NET 8.0 SDK or newer.
    popd
    exit /b 1
)

if not exist "RyanDPI\Resources\singbox\sing-box.exe" (
    echo [INFO] sing-box.exe missing - running setup_deps.ps1...
    powershell -NoProfile -ExecutionPolicy Bypass -File "..\setup_deps.ps1"
)

if exist "RyanDPI\bin" rmdir /s /q "RyanDPI\bin"
if exist "RyanDPI\obj" rmdir /s /q "RyanDPI\obj"

dotnet build "RyanDPI\RyanDPI.csproj" -c Release
if errorlevel 1 (
    echo.
    echo [ERROR] Build failed!
    popd
    exit /b 1
)

set "OUT_DIR=RyanDPI\bin\Release\net8.0-windows"
if not exist "%OUT_DIR%\RyanPrivacy.exe" (
    echo [ERROR] RyanPrivacy.exe not found in %OUT_DIR%
    popd
    exit /b 1
)

if exist "%OUT_DIR%\RyanPrivacy.pdb" del /q "%OUT_DIR%\RyanPrivacy.pdb"

set "DIST_DIR=..\dist\RyanPrivacy"
if exist "%DIST_DIR%" rmdir /s /q "%DIST_DIR%"
mkdir "%DIST_DIR%"
xcopy "%OUT_DIR%\*" "%DIST_DIR%\" /E /I /Y /Q >nul

echo.
echo [OK] Build complete!
echo      Portable folder ready at: dist\RyanPrivacy\RyanPrivacy.exe
echo.

echo [INFO] Packaging portable ZIP archive...
powershell -NoProfile -Command "if (Test-Path '..\dist\RyanPrivacy-Portable-Windows-%APP_VER%.zip') { Remove-Item '..\dist\RyanPrivacy-Portable-Windows-%APP_VER%.zip' -Force }; Compress-Archive -Path '..\dist\RyanPrivacy\*' -DestinationPath '..\dist\RyanPrivacy-Portable-Windows-%APP_VER%.zip' -CompressionLevel Optimal"
if not errorlevel 1 (
    echo [OK] Portable ZIP created at: dist\RyanPrivacy-Portable-Windows-%APP_VER%.zip
)

set "ISCC_EXE="
for /f "delims=" %%I in ('where iscc 2^>nul') do if not defined ISCC_EXE set "ISCC_EXE=%%I"
if not defined ISCC_EXE if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC_EXE=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC_EXE if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC_EXE=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC_EXE if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC_EXE=%ProgramFiles%\Inno Setup 6\ISCC.exe"

if defined ISCC_EXE (
    echo.
    echo [INFO] Compiling Windows Installer using "%ISCC_EXE%"...
    "%ISCC_EXE%" /DMyAppVersion=%APP_VER% "RyanDPI-Setup.iss"
    if errorlevel 1 (
        echo [ERROR] Installer compilation failed!
        popd
        exit /b 1
    )
    echo [OK] Installer ready at: dist\RyanPrivacy-Setup-Windows-%APP_VER%.exe
) else (
    echo [INFO] Inno Setup 6 not found. To build the Windows Setup .exe, install Inno Setup 6 and run:
    echo        iscc /DMyAppVersion=%APP_VER% "src\RyanDPI-Setup.iss"
)

popd
echo.
echo Done!
endlocal
