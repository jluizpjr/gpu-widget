@echo off
rem ---------------------------------------------------------------------
rem Build GpuWidget.exe with the C# compiler built into .NET Framework 4.
rem No dotnet SDK, no NuGet, no Python needed. Just double-click this file
rem (or run it from a terminal) after editing gpu_widget.cs.
rem ---------------------------------------------------------------------
setlocal
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
set HTTP=C:\Windows\Microsoft.NET\assembly\GAC_MSIL\System.Net.Http\v4.0_4.0.0.0__b03f5f7f11d50a3a\System.Net.Http.dll

cd /d "%~dp0"
if not exist dist_native mkdir dist_native

"%CSC%" /nologo /target:winexe /codepage:65001 ^
  /out:dist_native\GpuWidget.exe ^
  gpu_widget.cs ^
  /reference:System.dll ^
  /reference:System.Core.dll ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Drawing.dll ^
  /reference:"%HTTP%"

if errorlevel 1 (
  echo BUILD FAILED
  exit /b 1
)
echo BUILD OK: dist_native\GpuWidget.exe