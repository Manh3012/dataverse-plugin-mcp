@echo off
rem Starts the MCP server on loopback for a ChatGPT Secure MCP Tunnel connection.
setlocal
set "SERVER="
for /f "usebackq delims=" %%a in (`powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" ^<nul`) do (
    set "SERVER=%%a"
)
if not defined SERVER exit /b 1
"%SERVER%" --http
