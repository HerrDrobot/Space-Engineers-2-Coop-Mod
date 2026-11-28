@echo off
chcp 65001 >nul
title SE2 Co-op Mod - 1-Klick Release Veroeffentlichen
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Publish-Release.ps1"
echo.
pause
