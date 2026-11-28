@echo off
chcp 65001 >nul
title Space Engineers 2 - 4-Spieler Co-op Mod Installer
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Install.ps1"
echo.
pause
