@echo off
setlocal
set "TARGET=%~dp0web\index.html"
if not exist "%TARGET%" (
    echo ERROR: Could not find web\index.html next to this launcher.
    pause
    exit /b 1
)

set "URL=file:///%TARGET:\=/%"

for %%B in (
    "%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe"
    "%ProgramFiles%\Microsoft\Edge\Application\msedge.exe"
    "%ProgramFiles%\Google\Chrome\Application\chrome.exe"
    "%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe"
) do (
    if exist "%%~B" (
        start "" "%%~B" --app="%URL%" --window-size=1220,840
        exit /b 0
    )
)

start "" "%TARGET%"
exit /b 0
