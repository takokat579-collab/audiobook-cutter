@echo off
cd /d "%~dp0"
set "fx=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
"%fx%\csc.exe" /nologo /codepage:65001 /platform:x64 /optimize+ /target:winexe /win32icon:Cutter.ico /r:"%fx%\netstandard.dll" /r:NAudio.Core.dll /r:NAudio.Wasapi.dll /out:"AudioBook Cutter.exe" Program.cs




