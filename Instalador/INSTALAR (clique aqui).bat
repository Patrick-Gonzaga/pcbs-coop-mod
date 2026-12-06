@echo off
title PCBS Coop - Instalador
if "%~1"=="" (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0instalar.ps1"
) else (
  powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0instalar.ps1" -GameDir "%~1"
)
pause
