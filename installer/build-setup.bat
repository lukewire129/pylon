@echo off
setlocal enabledelayedexpansion

REM ============================================================================
REM Grove Full Build & Inno Setup Installer Packager
REM
REM Version is tracked by an empty marker file in this folder: <last>.version
REM   e.g. installer\0.0.1.version  = last released build was 0.0.1
REM
REM Usage:
REM   build-setup.bat                  (auto: last patch + 1, e.g. 0.0.1 -> 0.0.2)
REM   build-setup.bat 0.1.0            (explicit version, must be > last)
REM   build-setup.bat 0.1.0 --self-contained
REM   build-setup.bat --self-contained
REM   build-setup.bat --dry-run        (print the version that would be built, then exit)
REM
REM The marker file is renamed to the new version ONLY after the installer
REM is built successfully. Commit the renamed marker file afterwards.
REM ============================================================================

pushd "%~dp0.."
set "REPO_ROOT=%CD%"
set "INSTALLER_DIR=%REPO_ROOT%\installer"
set "APP_VERSION="
set "SELF_CONTAINED=false"
set "DRY_RUN=false"

for %%A in (%*) do (
    if /I "%%~A"=="--self-contained" (
        set "SELF_CONTAINED=true"
    ) else if /I "%%~A"=="--dry-run" (
        set "DRY_RUN=true"
    ) else (
        set "APP_VERSION=%%~A"
    )
)

REM ---------------------------------------------------------------------------
REM 0. Resolve version from marker file
REM ---------------------------------------------------------------------------
set "LAST_FILE="
set "LAST_VERSION="
set "MARKER_COUNT=0"
for %%F in ("%INSTALLER_DIR%\*.version") do (
    set /a MARKER_COUNT+=1
    set "LAST_FILE=%%~fF"
    set "LAST_VERSION=%%~nF"
)

if %MARKER_COUNT% GTR 1 (
    echo [ERROR] More than one .version marker file found in %INSTALLER_DIR%:
    for %%F in ("%INSTALLER_DIR%\*.version") do echo           %%~nxF
    echo         Keep only the last released version and retry.
    goto :fail
)

if defined LAST_VERSION (
    call :parse_version "!LAST_VERSION!" LAST
    if errorlevel 1 (
        echo [ERROR] Invalid marker file name: !LAST_VERSION!.version  ^(expected X.Y.Z.version^)
        goto :fail
    )
)

if defined APP_VERSION (
    call :parse_version "!APP_VERSION!" NEXT
    if errorlevel 1 (
        echo [ERROR] Invalid version argument: !APP_VERSION!  ^(expected X.Y.Z, each part 0-999^)
        goto :fail
    )
    if defined LAST_VERSION (
        if !NEXT_KEY! LEQ !LAST_KEY! (
            echo [ERROR] Version !APP_VERSION! must be greater than last released version !LAST_VERSION!.
            goto :fail
        )
    )
) else (
    if defined LAST_VERSION (
        set /a NEXT_PAT=LAST_PAT+1
        if !NEXT_PAT! GTR 999 (
            echo [ERROR] Patch number overflow from !LAST_VERSION!. Pass the next version explicitly.
            goto :fail
        )
        set "APP_VERSION=!LAST_MAJ!.!LAST_MIN!.!NEXT_PAT!"
    ) else (
        set "APP_VERSION=0.0.1"
    )
)

if defined LAST_VERSION (
    set "VERSION_NOTE=last !LAST_VERSION! -> !APP_VERSION!"
) else (
    set "VERSION_NOTE=no marker file, first build !APP_VERSION!"
)

if "%DRY_RUN%"=="true" (
    echo Next version: !APP_VERSION!  ^(!VERSION_NOTE!^)
    popd
    exit /b 0
)

set "PUBLISH_ROOT=%REPO_ROOT%\dist\publish"
set "PUBLISH_APP=%PUBLISH_ROOT%\app"
set "PUBLISH_CLI=%PUBLISH_ROOT%\cli"
set "INSTALLER_OUT=%REPO_ROOT%\dist\installer"
set "ISS_FILE=%INSTALLER_DIR%\Grove.iss"
set "VERSION_PROPS=-p:Version=%APP_VERSION%"

echo.
echo ============================================================================
echo  Grove Full Build ^& Installer Packaging (v%APP_VERSION%)
echo  Version: !VERSION_NOTE!
echo  Self-Contained: %SELF_CONTAINED%
echo ============================================================================
echo.

REM 1. Stop running daemon if present (non-fatal)
where grove >nul 2>nul
if %errorlevel%==0 (
    echo [1/6] Stopping running Grove daemon ^(if any^)...
    grove --daemon stop >nul 2>nul
) else (
    echo [1/6] Checking daemon... skipped
)

REM 2. Clean previous publish output
echo [2/6] Cleaning previous publish artifacts...
if exist "%PUBLISH_ROOT%" rmdir /s /q "%PUBLISH_ROOT%"
mkdir "%PUBLISH_APP%" >nul 2>nul
mkdir "%PUBLISH_CLI%" >nul 2>nul
mkdir "%INSTALLER_OUT%" >nul 2>nul

REM 3. Full solution build (Release)
echo [3/6] Building Grove.sln (Release, v%APP_VERSION%)...
dotnet build "%REPO_ROOT%\Grove.sln" -c Release --nologo %VERSION_PROPS%
if errorlevel 1 (
    echo [ERROR] Solution build failed.
    goto :fail
)

REM 4. Publish Desktop App (WPF) and CLI/TUI
echo [4/6] Publishing Desktop App (Grove.exe) and CLI (grove.exe)...
dotnet publish "%REPO_ROOT%\src\Grove\Grove.csproj" -c Release -r win-x64 --self-contained %SELF_CONTAINED% -o "%PUBLISH_APP%" --nologo %VERSION_PROPS%
if errorlevel 1 (
    echo [ERROR] Desktop app publish failed.
    goto :fail
)

dotnet publish "%REPO_ROOT%\src\Grove.Cli\Grove.Cli.csproj" -c Release -r win-x64 --self-contained %SELF_CONTAINED% -o "%PUBLISH_CLI%" --nologo %VERSION_PROPS%
if errorlevel 1 (
    echo [ERROR] CLI publish failed.
    goto :fail
)

REM 5. Compile Inno Setup installer
echo [5/6] Building Inno Setup installer...
set "ISCC_EXE="
for /f "delims=" %%I in ('where ISCC.exe 2^>nul') do set "ISCC_EXE=%%I"
if not defined ISCC_EXE if exist "%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe" set "ISCC_EXE=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe"
if not defined ISCC_EXE if exist "%ProgramFiles%\Inno Setup 6\ISCC.exe" set "ISCC_EXE=%ProgramFiles%\Inno Setup 6\ISCC.exe"
if not defined ISCC_EXE if exist "%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe" set "ISCC_EXE=%LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe"
if not defined ISCC_EXE if exist "%ProgramFiles(x86)%\Inno Setup 5\ISCC.exe" set "ISCC_EXE=%ProgramFiles(x86)%\Inno Setup 5\ISCC.exe"

if not defined ISCC_EXE (
    echo.
    echo [ERROR] Inno Setup compiler ^(ISCC.exe^) not found!
    echo         Install Inno Setup 6 from https://jrsoftware.org/isdl.php
    echo         Publish outputs are ready at:
    echo           - %PUBLISH_APP%
    echo           - %PUBLISH_CLI%
    echo         Version marker NOT updated.
    goto :fail
)

"%ISCC_EXE%" /DMyAppVersion=%APP_VERSION% "%ISS_FILE%"
if errorlevel 1 (
    echo [ERROR] Inno Setup compilation failed. Version marker NOT updated.
    goto :fail
)

REM 6. Update version marker file (only on success)
echo [6/6] Updating version marker -^> %APP_VERSION%.version
if defined LAST_FILE (
    ren "%LAST_FILE%" "%APP_VERSION%.version"
) else (
    type nul > "%INSTALLER_DIR%\%APP_VERSION%.version"
)
if errorlevel 1 (
    echo [WARN] Installer built, but failed to update the version marker file.
    echo        Rename it manually to: installer\%APP_VERSION%.version
)

echo.
echo ============================================================================
echo  SUCCESS! Installer created:
echo    %INSTALLER_OUT%\GroveSetup-%APP_VERSION%.exe
echo  Version marker: installer\%APP_VERSION%.version  ^(commit this change^)
echo ============================================================================
echo.

popd
exit /b 0

:fail
popd
exit /b 1

REM ---------------------------------------------------------------------------
REM :parse_version "<X.Y.Z>" <PREFIX>
REM   Sets <PREFIX>_MAJ, <PREFIX>_MIN, <PREFIX>_PAT, <PREFIX>_KEY (comparable int).
REM   Returns errorlevel 1 if not strictly X.Y.Z with parts 0-999, no leading zeros.
REM ---------------------------------------------------------------------------
:parse_version
setlocal enabledelayedexpansion
set "PV_IN=%~1"
set "PV_A=" & set "PV_B=" & set "PV_C="
for /f "tokens=1-3 delims=." %%a in ("%PV_IN%") do (
    set "PV_A=%%a"
    set "PV_B=%%b"
    set "PV_C=%%c"
)
if not defined PV_A (endlocal & exit /b 1)
if not defined PV_B (endlocal & exit /b 1)
if not defined PV_C (endlocal & exit /b 1)
set /a PV_NA=PV_A 2>nul || (endlocal & exit /b 1)
set /a PV_NB=PV_B 2>nul || (endlocal & exit /b 1)
set /a PV_NC=PV_C 2>nul || (endlocal & exit /b 1)
if not "!PV_NA!.!PV_NB!.!PV_NC!"=="%PV_IN%" (endlocal & exit /b 1)
if !PV_NA! LSS 0 (endlocal & exit /b 1)
if !PV_NB! LSS 0 (endlocal & exit /b 1)
if !PV_NC! LSS 0 (endlocal & exit /b 1)
if !PV_NA! GTR 999 (endlocal & exit /b 1)
if !PV_NB! GTR 999 (endlocal & exit /b 1)
if !PV_NC! GTR 999 (endlocal & exit /b 1)
set /a PV_KEY=PV_NA*1000000 + PV_NB*1000 + PV_NC
endlocal & (
    set "%~2_MAJ=%PV_NA%"
    set "%~2_MIN=%PV_NB%"
    set "%~2_PAT=%PV_NC%"
    set "%~2_KEY=%PV_KEY%"
)
exit /b 0
