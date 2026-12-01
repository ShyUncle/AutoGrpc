@echo off
setlocal EnableDelayedExpansion

set "ROOT=%~dp0"
set "OUT=%ROOT%artifacts\nuget"
set "SOURCE=https://api.nuget.org/v3/index.json"

rem API key comes from env var or first argument; never hard-code it in this file.
rem Usage:
rem   set NUGET_API_KEY=<key> && push.bat
rem   push.bat <api-key>

set "API_KEY=%NUGET_API_KEY%"
if "%~1" NEQ "" set "API_KEY=%~1"

if "%API_KEY%"=="" (
  echo ERROR: Missing NuGet API key.
  echo Usage: set NUGET_API_KEY=^<key^> ^&^& push.bat
  echo    or: push.bat ^<api-key^>
  exit /b 1
)

if not exist "%OUT%" (
  echo ERROR: Output folder not found: %OUT%
  echo Run pack.sh first to generate packages.
  exit /b 1
)

set "FOUND=0"
for %%p in ("%OUT%\*.nupkg" "%OUT%\*.snupkg") do (
  if exist "%%~p" (
    set "FOUND=1"
    echo ==^> Pushing %%~nxp
    dotnet nuget push "%%~p" --api-key "%API_KEY%" --source "%SOURCE%" --skip-duplicate
    if errorlevel 1 (
      echo ERROR: Push failed for %%~nxp
      exit /b 1
    )
  )
)

if "!FOUND!"=="0" (
  echo ERROR: No packages found in %OUT%
  exit /b 1
)

echo All packages pushed successfully.
endlocal
