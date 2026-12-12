@echo off
rem Stops the Gradle daemon (frees the project folder, e.g. before moving or renaming it).
set "JAVA_HOME=C:\Program Files\Android\Android Studio\jbr"
cd /d "%~dp0.."
call .\gradlew.bat --stop
