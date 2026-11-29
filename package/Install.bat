@echo off
rem Solasta DM Mod package - double-click this to install.
rem Runs Install.ps1 (which waits for Enter at the end) and keeps the window
rem open if PowerShell itself couldn't run the script.

if not exist "%~dp0Install.ps1" goto notunzipped
if not exist "%~dp0files\" goto notunzipped

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1" %*
set RC=%ERRORLEVEL%
if "%RC%"=="0" exit /b 0
if "%RC%"=="10" exit /b 10
if "%RC%"=="11" exit /b 11
echo.
echo The installer could not run (code %RC%).
echo Please follow MANUAL INSTALL.txt instead.
pause
exit /b %RC%

:notunzipped
echo.
echo Please unzip the WHOLE package first:
echo right-click the zip, choose "Extract All", then open the unzipped
echo folder and double-click Install.bat there.
echo.
pause
exit /b 1
