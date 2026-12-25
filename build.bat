@echo off
setlocal EnableExtensions DisableDelayedExpansion
cd /d "%~dp0" || exit /b 1

rem The C# compiler comes with Windows 10 and 11, so nothing has to be installed or downloaded.
set "csc=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if not exist "%csc%" set "csc=%SystemRoot%\Microsoft.NET\Framework\v4.0.30319\csc.exe"
if not exist "%csc%" (
    echo The .NET Framework 4 compiler was not found.
    exit /b 1
)

if not exist output mkdir output
set "shared=src\AssemblyInfo.cs src\Converter.cs src\ScriptRewriter.cs src\IconFile.cs"
set "options=/noconfig /nologo /codepage:65001 /platform:anycpu /optimize+ /debug- /warn:4 /warnaserror+ /win32icon:assets\app.ico /win32manifest:src\app.manifest"
set "resources=/resource:src\Runner.cs,Runner.cs /resource:src\runner.manifest,runner.manifest /resource:assets\app.ico,app.ico"
set "references=/reference:System.dll /reference:System.Core.dll /reference:System.Drawing.dll /reference:System.IO.Compression.dll"

"%csc%" %options% %resources% %references% /reference:System.Windows.Forms.dll /target:winexe /out:output\BatToExe.exe %shared% src\MainForm.cs || exit /b 1
"%csc%" %options% %resources% %references% /target:exe /out:output\bat2exe.exe %shared% src\CommandLine.cs || exit /b 1
echo Built output\BatToExe.exe and output\bat2exe.exe
