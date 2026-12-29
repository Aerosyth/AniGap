@echo off
setlocal
echo ============================================
echo   AniGap v2 - Zero-Dependency EXE Builder
echo ============================================
echo.

set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" (
    set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
)
if not exist "%CSC%" (
    echo ERROR: Could not find Windows .NET C# compiler ^(csc.exe^).
    exit /b 1
)

if not exist "dist" mkdir "dist"

echo [1/2] Compiling single-file native executable...
"%CSC%" ^
  /nologo ^
  /target:winexe ^
  /optimize+ ^
  /platform:anycpu ^
  /out:"dist\AniGap.exe" ^
  /win32icon:"icon.ico" ^
  /r:System.dll ^
  /r:System.Core.dll ^
  /r:System.Web.Extensions.dll ^
  /resource:"web\index.html",AniGap.index.html ^
  /resource:"web\styles.css",AniGap.styles.css ^
  /resource:"web\engine.js",AniGap.engine.js ^
  /resource:"web\app.js",AniGap.app.js ^
  /resource:"icon.ico",AniGap.icon.ico ^
  "src\AniGap.cs"

if errorlevel 1 (
    echo.
    echo ERROR: Compilation failed!
    exit /b 1
)

echo [2/2] Build complete!
for %%F in ("dist\AniGap.exe") do echo   Output: %%~fF ^(%%~zF bytes^)
echo.
exit /b 0
