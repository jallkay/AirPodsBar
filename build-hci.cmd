@echo off
rem Builds PodPCProxy.exe (the PodPC HCI proxy service) with the C# compiler that ships with Windows.
rem Sources: hci\*.cs (Contracts, DriverSwap, HciService, L2capMitm, SdpDid, UsbIpServer, WinUsbHost).
cd /d "%~dp0"
set F=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
for %%f in (Contracts DriverSwap HciService L2capMitm Pairings SdpDid UsbIpServer WinUsbHost) do (
  if not exist "hci\%%f.cs" ( echo missing hci\%%f.cs & exit /b 1 )
)
"%F%\csc.exe" /nologo /nowarn:1701,1702,618 /target:exe /platform:x64 /unsafe /optimize /main:HciProgram /win32icon:installer\podpc.ico /out:PodPCProxy.exe ^
 /r:System.dll /r:System.Core.dll /r:System.ServiceProcess.dll /r:System.Security.dll ^
 hci\*.cs
exit /b %ERRORLEVEL%
