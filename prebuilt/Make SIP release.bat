@echo off
rem For server owners: turns your edited .sip into a small signed patch release for the launcher.
setlocal
cd /d "%~dp0"
set TOOL=patchtool\Bifrost.PatchTool.exe
if not exist "%TOOL%" (
  echo %TOOL% was not found. Run "Build and test.bat" first.
  pause
  exit /b 1
)
echo.
echo Drag files into this window or type the paths.
echo.
set /p ORIG=The UNMODIFIED .sip (the game's original, for example Calligraphy.sip): 
set /p MOD=Your EDITED .sip (saved by OpenCalligraphy): 
set /p KEY=Your private signing key [C:\mho-keys\patch-private-key.pem]: 
if "%KEY%"=="" set KEY=C:\mho-keys\patch-private-key.pem
set ORIG=%ORIG:"=%
set MOD=%MOD:"=%
set KEY=%KEY:"=%
echo.
"%TOOL%" sipdiff "%ORIG%" "%MOD%" "%~dp0sip-release" --key "%KEY%"
echo.
if errorlevel 1 (
  echo That did not work. Read the message above.
) else (
  echo Upload everything in "%~dp0sip-release" to your patch address.
)
pause
