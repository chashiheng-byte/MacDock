@echo off
setlocal
rem Removes MacDock: stops it, restores the taskbar, removes the sign-in entry, the shortcut and the install folder.
set "DEST=%LOCALAPPDATA%\MacDock"
rem Remove scheduled tasks first so they cannot relaunch the dock during uninstall.
schtasks /Delete /TN MacDockGuard /F >nul 2>&1
schtasks /Delete /TN MacDockLogon /F >nul 2>&1
set "DOCK_EXE="
if exist "%DEST%\bin\MacDock.exe" (
    set "DOCK_EXE=%DEST%\bin\MacDock.exe"
) else if exist "%DEST%\MacDock.exe" (
    set "DOCK_EXE=%DEST%\MacDock.exe"
)
rem 1) Ask the running instance to quit gracefully, wait until it exits, then force-kill any survivor.
if defined DOCK_EXE start "" /wait "%DOCK_EXE%" --quit
for /L %%I in (1,1,4) do (
    tasklist /FI "IMAGENAME eq MacDock.exe" 2>nul | find /I "MacDock.exe" >nul || goto :stopped
    timeout /t 1 /nobreak >nul 2>&1
)
taskkill /f /im MacDock.exe >nul 2>&1
for /L %%I in (1,1,5) do (
    tasklist /FI "IMAGENAME eq MacDock.exe" 2>nul | find /I "MacDock.exe" >nul || goto :stopped
    timeout /t 1 /nobreak >nul 2>&1
)
:stopped
rem 2) Only after all resident MacDock processes have exited, run a short-lived /restore and wait for it to finish.
if defined DOCK_EXE start "" /wait "%DOCK_EXE%" /restore
rem Downloaded Siri models are never removed: any left in the install folder move out first.
if exist "%DEST%\ai" (
    robocopy "%DEST%\ai" "%LOCALAPPDATA%\MacDockModels" /E /MOVE /XC /XN /XO /R:1 /W:1 >nul
    if errorlevel 8 goto keepfail
)
rem Settings, wallpapers and captures that older versions kept in the install folder are copied out, never over newer files.
if not exist "%APPDATA%\MacDock" mkdir "%APPDATA%\MacDock"
for %%F in (dock iconmap docksize fanstyle foldercolors itemnames launchpad-categories launchpad-folders launchpad-order launchpad-pins launchpad-sort) do (
    for %%D in ("%DEST%" "%DEST%\bin") do if exist "%%~D\%%F.txt" if not exist "%APPDATA%\MacDock\%%F.txt" (
        copy "%%~D\%%F.txt" "%APPDATA%\MacDock\" >nul || goto keepfail
    )
)
set "WALLS=%USERPROFILE%\Pictures\MacDock Wallpapers"
for %%D in ("%DEST%" "%DEST%\bin") do (
    call :keep "%%~D\online-wallpapers" "%APPDATA%\MacDock\online-wallpapers" || goto keepfail
    call :keep "%%~D\wallpapers" "%WALLS%" || goto keepfail
    call :keep "%%~D\aerial" "%WALLS%\aerial" || goto keepfail
    call :keepphotos "%%~D\photos" "%WALLS%\photos" || goto keepfail
    call :keep "%%~D\Recordings" "%USERPROFILE%\Videos\MacDock Recordings" || goto keepfail
    call :keep "%%~D\Screenshots" "%USERPROFILE%\Pictures\MacDock Screenshots" || goto keepfail
)
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Run" /v MacDock /f >nul 2>&1
set "SELF_IN_DEST=0"
call :is_under "%~f0" "%DEST%" && set "SELF_IN_DEST=1"
cd /d "%TEMP%" >nul 2>&1
if "%SELF_IN_DEST%"=="1" goto :remove_self
for /L %%I in (1,1,5) do (
    if not exist "%DEST%" goto :removed
    rmdir /s /q "%DEST%" >nul 2>&1
    if not exist "%DEST%" goto :removed
    ping -n 2 127.0.0.1 >nul
)
if exist "%DEST%" goto :rmfail
goto :removed
:remove_self
for /L %%I in (1,1,5) do (
    call :clean_except_self "%DEST%" "%~f0" && goto :self_cleaned
    ping -n 2 127.0.0.1 >nul
)
goto :rmfail
:self_cleaned
call :cleanup_entries
echo MacDock removed. Your pins and settings remain in %APPDATA%\MacDock, and downloaded Siri models in %LOCALAPPDATA%\MacDockModels (delete those folders to remove them).
pause
start "" /b cmd /c "ping -n 3 127.0.0.1 >nul & rmdir /s /q "%%DEST%%" >nul 2>&1"
exit /b 0
:removed
call :cleanup_entries
echo MacDock removed. Your pins and settings remain in %APPDATA%\MacDock, and downloaded Siri models in %LOCALAPPDATA%\MacDockModels (delete those folders to remove them).
pause
exit /b 0
:rmfail
echo MacDock could not be completely removed: some files in "%DEST%" are still in use. Close programs using them and try again.
pause
exit /b 1
:keepfail
echo MacDock files were left in place: your files or Siri models in "%DEST%" could not be copied out.
pause
exit /b 1
:cleanup_entries
reg delete "HKCU\Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDock" /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\DirectX\UserGpuPreferences" /v "%DEST%\bin\MacDock.exe" /f >nul 2>&1
reg delete "HKCU\Software\Microsoft\DirectX\UserGpuPreferences" /v "%DEST%\MacDock.exe" /f >nul 2>&1
del "%APPDATA%\Microsoft\Windows\Start Menu\Programs\MacDock.lnk" >nul 2>&1
exit /b 0
:is_under
setlocal
set "P=%~f1"
:is_under_loop
for %%A in ("%P%") do set "PAR=%%~dpA"
if /I "%PAR%"=="%~f2\" exit /b 0
if "%PAR:~-1%"=="\" if not "%PAR:~1,2%"==":\" set "PAR=%PAR:~0,-1%"
if /I "%PAR%"=="%P%" exit /b 1
set "P=%PAR%"
goto :is_under_loop
:clean_except_self
set "CLEAN_OK=1"
for /d %%S in ("%~1\*") do (
    call :is_under "%~2" "%%~fS" || (
        rmdir /s /q "%%~fS" >nul 2>&1
        if exist "%%~fS" set "CLEAN_OK=0"
    )
)
for %%F in ("%~1\*") do (
    if /I not "%%~fF"=="%~2" (
        del /f /a /q "%%~fF" >nul 2>&1
        if exist "%%~fF" set "CLEAN_OK=0"
    )
)
if "%CLEAN_OK%"=="0" exit /b 1
exit /b 0
:keep
if not exist "%~1" exit /b 0
robocopy "%~1" "%~2" /E /XC /XN /XO /R:1 /W:1 >nul
if errorlevel 8 exit /b 1
exit /b 0
:keepphotos
if not exist "%~1\*.jpg" exit /b 0
robocopy "%~1" "%~2" *.jpg /XC /XN /XO /R:1 /W:1 >nul
if errorlevel 8 exit /b 1
exit /b 0
