@echo off
chcp 65001 >nul
title Space Engineers 2 - 4-Spieler Co-op Mod Deinstaller
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Uninstall.ps1"
echo.
pause
