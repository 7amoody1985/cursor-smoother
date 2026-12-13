@echo off
rem Builds out\CursorSmoother.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
rem Note: Windows may block unsigned .exe files when Smart App Control is on; use "Start Cursor Smoother.cmd" then.
setlocal
cd /d "%~dp0"
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
if not exist "%CSC%" set CSC=%WINDIR%\Microsoft.NET\Framework\v4.0.30319\csc.exe
if not exist out mkdir out
"%CSC%" /nologo /optimize+ /target:winexe /out:out\CursorSmoother.exe /r:System.Windows.Forms.dll /r:System.Drawing.dll src\Core.cs src\App.cs
if errorlevel 1 (echo Build failed. & exit /b 1)
echo Built out\CursorSmoother.exe
