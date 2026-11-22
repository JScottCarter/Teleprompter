@echo off
rem Teleprompter: double-click, or drag a script .txt onto this file.
start "" powershell.exe -NoProfile -STA -WindowStyle Hidden -ExecutionPolicy Bypass -File "%~dp0Teleprompter.ps1" %1
