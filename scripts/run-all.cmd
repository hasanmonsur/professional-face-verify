@echo off
rem Convenience wrapper so the full build/test/run script can be started from cmd.exe.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run-all.ps1" %*
exit /b %ERRORLEVEL%
