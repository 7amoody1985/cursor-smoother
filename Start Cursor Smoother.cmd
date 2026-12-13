@echo off
rem Starts Cursor Smoother in the tray with no console window.
rem conhost --headless is used because Windows Terminal ignores -WindowStyle Hidden.
start "" conhost.exe --headless powershell.exe -NoProfile -STA -WindowStyle Hidden -ExecutionPolicy RemoteSigned -File "%~dp0CursorSmoother.ps1" %*
