@echo off
rem Builds LarpLauncher.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
cd /d "%~dp0"
"%CSC%" /nologo /target:winexe /optimize+ /utf8output /codepage:65001 /out:LarpLauncher.exe ^
  /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll ^
  /r:"%FW%\System.IO.Compression.dll" /r:"%FW%\System.IO.Compression.FileSystem.dll" ^
  /r:System.Web.Extensions.dll /r:System.Management.dll LarpLauncher.cs
if errorlevel 1 (echo BUILD FAILED & exit /b 1)
echo OK: %~dp0LarpLauncher.exe
