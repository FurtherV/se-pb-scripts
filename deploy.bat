@echo off
setlocal
if not defined APPDATA (
    echo ERROR: APPDATA is not set.
    exit /b 1
)
set "LIBRARY=%APPDATA%\SpaceEngineers\IngameScripts\local"
set "FAILED="
set "FOUND="
for /d %%D in ("%~dp0*") do (
    if exist "%%~fD\Script.cs" (
        set "FOUND=1"
        if not exist "%LIBRARY%\%%~nxD\" mkdir "%LIBRARY%\%%~nxD"
        copy /Y "%%~fD\Script.cs" "%LIBRARY%\%%~nxD\Script.cs" >nul
        if errorlevel 1 (
            echo ERROR: %%~nxD deployment failed.
            set "FAILED=1"
        ) else (
            echo Deployed %%~nxD
        )
    )
)
if not defined FOUND exit /b 1
if defined FAILED exit /b 1
exit /b 0
