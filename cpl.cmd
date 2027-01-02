@echo off
rem ============================================================
rem  cpl.cmd - wrapper for scripts and automation.
rem
rem  ASCII ONLY on purpose: cmd.exe reads .cmd files in the OEM codepage, so any
rem  UTF-8 comment here would be mangled and could break parsing. Human-readable
rem  docs for this wrapper are in README.md / GUIDE.md.
rem
rem  Why it exists: ClubPortableLinker.exe is a WinExe (GUI subsystem) so that a
rem  console window does not flash on normal use. PowerShell does NOT wait for a
rem  GUI process: "& .\ClubPortableLinker.exe --apply-package ..." returns at once,
rem  $LASTEXITCODE stays empty, and "if ($LASTEXITCODE -ne 0)" never fires - the
rem  next step of a deploy script starts while the move is still running.
rem  cmd.exe DOES wait for a GUI process, so this wrapper waits and forwards the
rem  real exit code: 0 = ok, 2 = done with problems, 1 = bad args / start failure.
rem
rem  Usage:
rem      cpl.cmd --verify-package --package "D:\Programs\Steam"
rem      cpl.cmd --apply-package  --package "D:\Programs\Steam" --plan
rem  From PowerShell:
rem      & .\cpl.cmd --verify-package --package "D:\Programs\Steam"
rem      if ($LASTEXITCODE -ne 0) { throw "package is broken" }
rem ============================================================

setlocal
set "CPL_EXE=%~dp0ClubPortableLinker.exe"
if not exist "%CPL_EXE%" (
  echo [ERROR] ClubPortableLinker.exe not found next to cpl.cmd: "%CPL_EXE%"
  exit /b 1
)

rem With no arguments the app would open its window and this wrapper would block
rem until the window is closed - a hang for a script. Require arguments.
if "%~1"=="" (
  echo cpl.cmd is a wrapper for scripts: command line arguments are required.
  echo Command list:   cpl.cmd --help
  echo GUI window:     run ClubPortableLinker.exe directly.
  exit /b 1
)

"%CPL_EXE%" %*
exit /b %ERRORLEVEL%
