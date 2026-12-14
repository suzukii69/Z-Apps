@echo off
rem Builds the SyncSamurai Pro Android agent. Usage: tools\build.bat [gradle tasks...]  (default: assembleDebug testDebugUnitTest)
rem Version comes from version.txt (e.g. 1.0.0). Full Gradle output goes to build.log.
rem The APK is copied to dist\v<version>\SyncSamuraiPro-Agent-Android_v<version>.apk; every version keeps its own folder and
rem older ones are never deleted.
set "JAVA_HOME=C:\Program Files\Android\Android Studio\jbr"
cd /d "%~dp0.."
set TASKS=%*
if "%TASKS%"=="" set TASKS=assembleDebug testDebugUnitTest
set /p VER=<version.txt
call .\gradlew.bat %TASKS% > build.log 2>&1
set RC=%ERRORLEVEL%
if not %RC%==0 goto done
if not exist app\build\outputs\apk\debug\app-debug.apk goto done
if not exist "dist\v%VER%" mkdir "dist\v%VER%"
copy /y app\build\outputs\apk\debug\app-debug.apk "dist\v%VER%\SyncSamuraiPro-Agent-Android_v%VER%.apk" > nul
echo APK: dist\v%VER%\SyncSamuraiPro-Agent-Android_v%VER%.apk
:done
echo BUILD_EXIT=%RC% >> build.log
echo BUILD_EXIT=%RC%
