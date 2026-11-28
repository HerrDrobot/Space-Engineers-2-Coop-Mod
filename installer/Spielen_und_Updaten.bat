@echo off
chcp 65001 >nul
title Space Engineers 2 Co-op Mod - Spielen & Auto-Update
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0Update-And-Play.ps1"
if errorlevel 1 (
    echo.
    pause
)
