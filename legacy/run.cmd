@echo off
rem Auto-switch AirPods Pro 3 between iPhone and this PC. Close the window to stop.
cd /d "%~dp0"
"%USERPROFILE%\.airpods-autoswitch\Scripts\python" autoswitch.py --mac %1 --release-after 60
