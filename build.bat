@echo off
setlocal
cd /d "%~dp0"

rem Builds NetSwitchTray.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
set "CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%CSC%" set "CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%CSC%" (
  echo csc.exe not found. .NET Framework 4.x is required ^(built into Windows 10/11^).
  if not defined CI pause
  exit /b 1
)

"%CSC%" /nologo /codepage:65001 /target:winexe /optimize+ /platform:anycpu ^
  /out:NetSwitchTray.exe /win32manifest:app.manifest ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  NetSwitchTray.cs

if errorlevel 1 (
  echo.
  echo Build failed. ^(If NetSwitchTray.exe is running, exit it from the tray first.^)
  if not defined CI pause
  exit /b 1
)

echo.
echo Done: NetSwitchTray.exe is ready. Double-click to run ^(asks for admin^).
if not defined CI pause
