@echo off
rem Builds PodPCSetup.exe: the one-click installer, with the app, the proxy service and hfp.exe inside.
rem Uses the C# compiler that ships with Windows (no SDK needed). Runs build.cmd and build-hci.cmd first.
call "%~dp0build.cmd" || exit /b 1
call "%~dp0build-hci.cmd" || exit /b 1
cd /d "%~dp0"
set F=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
"%F%\csc.exe" /nologo /nowarn:1701,1702,618 /target:winexe /platform:x64 /optimize /out:PodPCSetup.exe ^
 /win32manifest:installer\setup.manifest ^
 /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Management.dll ^
 /r:System.ServiceProcess.dll /r:Microsoft.CSharp.dll ^
 /resource:PodPC.exe,PodPC.exe /resource:PodPCProxy.exe,PodPCProxy.exe /resource:hfp.exe,hfp.exe ^
 /resource:README.md,README.md /resource:LICENSE,LICENSE /resource:THIRD-PARTY-NOTICES.md,THIRD-PARTY-NOTICES.md ^
 installer\Setup.cs
exit /b %ERRORLEVEL%
