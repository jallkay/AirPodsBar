@echo off
rem One-time setup: Python venv with bleak, and compile btaudio.exe with the C# compiler built into Windows.
cd /d "%~dp0"
set VENV=%USERPROFILE%\.airpods-autoswitch
if not exist "%VENV%" python -m venv "%VENV%"
"%VENV%\Scripts\python" -m pip install -q bleak
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /platform:x64 /out:btaudio.exe btaudio.cs
echo Setup done.
