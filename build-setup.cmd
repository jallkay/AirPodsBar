@echo off
rem Builds PodPCSetup.exe (the setup program) and, when Inno Setup 6 is installed, dist\PodPCSetup.exe:
rem the single file people download, with everything inside.
rem Uses the C# compiler that ships with Windows (no SDK needed). Runs build.cmd and build-hci.cmd first.
call "%~dp0build.cmd" || exit /b 1
call "%~dp0build-hci.cmd" || exit /b 1
cd /d "%~dp0"
set F=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%F%\csc.exe" /nologo /nowarn:1701,1702,618 /target:winexe /platform:x64 /optimize /out:PodPCSetup.exe ^
 /win32manifest:installer\setup.manifest /win32icon:installer\podpc.ico ^
 /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll ^
 /r:System.ServiceProcess.dll /r:Microsoft.CSharp.dll ^
 installer\Setup.cs
if errorlevel 1 exit /b 1
set ISCC=%ProgramFiles(x86)%\Inno Setup 6\ISCC.exe
if not exist "%ISCC%" set ISCC=%ProgramFiles%\Inno Setup 6\ISCC.exe
if not exist "%ISCC%" ( echo Inno Setup 6 isn't installed: built the setup program, but not the single-file download. & exit /b 0 )
"%ISCC%" /Q installer\podpc.iss
exit /b %ERRORLEVEL%
