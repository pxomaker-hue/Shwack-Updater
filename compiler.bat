@echo off
rem ============================================================
rem  Shwack Updater - compilation automatique
rem  Double-clic : met a jour le code, compile, teste, publie.
rem  Option : compiler.bat nopull   (ne fait pas de git pull)
rem ============================================================
setlocal
title Shwack Updater - compilation
cd /d "%~dp0"

echo.
echo === Shwack Updater : compilation ===
echo.

rem --- 1. Outils necessaires ---
where dotnet >nul 2>&1
if errorlevel 1 goto :no_dotnet

rem --- 2. Shwack doit etre ferme (sinon l'exe est verrouille) ---
:check_running
tasklist /FI "IMAGENAME eq Shwack.App.exe" 2>nul | find /I "Shwack.App.exe" >nul
if errorlevel 1 goto :pull
echo Shwack est ouvert. Ferme-le, puis appuie sur une touche pour continuer.
pause >nul
goto :check_running

rem --- 3. Recuperer la derniere version du code ---
:pull
if /I "%~1"=="nopull" goto :build
where git >nul 2>&1
if errorlevel 1 goto :no_git
if not exist ".git" goto :no_git
for /f "delims=" %%b in ('git rev-parse --abbrev-ref HEAD') do set "BRANCH=%%b"
echo [1/4] Mise a jour du code - branche %BRANCH%
git pull --ff-only
if errorlevel 1 goto :pull_failed
goto :build

:no_git
echo [1/4] Pas de git ici : compilation du code tel quel.

rem --- 4. Compiler ---
:build
echo.
echo [2/4] Compilation...
dotnet build ShwackUpdater.sln -c Release --nologo -v minimal
if errorlevel 1 goto :fail

rem --- 5. Tester ---
echo.
echo [3/4] Tests...
dotnet test tests\Shwack.Core.Tests -c Release --no-build --nologo -v minimal
if errorlevel 1 goto :fail

rem --- 6. Publier l'exe autonome ---
echo.
echo [4/4] Publication de publish\Shwack.App.exe...
dotnet publish src\Shwack.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish --nologo -v minimal
if errorlevel 1 goto :fail

echo.
echo ============================================================
echo  OK : publish\Shwack.App.exe est a jour.
echo ============================================================
pause
exit /b 0

:no_dotnet
echo [ERREUR] Le SDK .NET est introuvable.
echo Installe le SDK .NET 10 depuis https://dotnet.microsoft.com/download puis relance.
goto :end_fail

:pull_failed
echo.
echo [ERREUR] git pull a echoue : modifications locales ou conflit.
echo Regarde "git status", ou relance avec : compiler.bat nopull
goto :end_fail

:fail
echo.
echo [ERREUR] L'etape ci-dessus a echoue : lis le message juste au-dessus.

:end_fail
echo.
pause
exit /b 1
