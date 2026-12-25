# Converts real scripts, runs the .bat and the .exe the same way, and compares what they do.
# Run build.bat first. No administrator rights are needed, and only temporary folders are used.
$ErrorActionPreference = 'Stop'
$tool = Join-Path (Split-Path $PSScriptRoot) 'output\bat2exe.exe'
if (-not (Test-Path -LiteralPath $tool)) { throw 'Run build.bat first.' }
$root = Join-Path ([IO.Path]::GetTempPath()) ('BatToExe tests ' + [guid]::NewGuid().ToString('N').Substring(0, 8))
$temp = Join-Path $root 'temp'
New-Item -ItemType Directory -Path $temp | Out-Null
$oldTemp = $env:TEMP, $env:TMP
$oldInput = [Console]::InputEncoding
[Console]::InputEncoding = New-Object Text.UTF8Encoding $false   # Otherwise .NET can add a marker to the typed input.
$env:TEMP = $env:TMP = $temp   # The converted exes unpack here, so leftovers are easy to see.
$ansi = [Text.Encoding]::GetEncoding(28591)
$elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
# With administrator rights the exes unpack to the protected Windows temp folder instead.
$unpackRoots = @($temp) + $(if ($elevated) { "$env:SystemRoot\Temp" })
$script:passed = 0
$script:failed = @()

function Check([string]$name, [bool]$ok, $detail) {
    if ($ok) { $script:passed++; "PASS  $name" }
    else { $script:failed += $name; "FAIL  $name"; if ($null -ne $detail) { ($detail | Out-String).TrimEnd() -replace '(?m)^', '      ' } }
}
function Start-Raw([string]$file, [string]$arguments, [string]$folder) {
    $info = New-Object Diagnostics.ProcessStartInfo $file, $arguments
    $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $info.RedirectStandardOutput = $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $info.StandardErrorEncoding = $ansi
    if ($folder) { $info.WorkingDirectory = $folder }
    [Diagnostics.Process]::Start($info)
}
function Invoke-Raw([string]$file, [string]$arguments, [string]$typed, [string]$folder) {
    $process = Start-Raw $file $arguments $folder
    $errors = $process.StandardError.ReadToEndAsync()
    $process.StandardInput.Write($typed); $process.StandardInput.Close()
    $text = $process.StandardOutput.ReadToEnd(); $process.WaitForExit()
    [pscustomobject]@{ Out = $text; Err = $errors.Result; Code = $process.ExitCode }
}
function Invoke-Any([string]$file, [string]$arguments, [string]$typed, [string]$folder) {
    if ($file -match '\.(bat|cmd)$') { Invoke-Raw "$env:SystemRoot\System32\cmd.exe" "/d /s /c `"`"$file`" $arguments`"" $typed $folder }
    else { Invoke-Raw $file $arguments $typed $folder }
}
function New-Script([string]$path, [string]$text) {
    New-Item -ItemType Directory -Path (Split-Path $path) -Force | Out-Null
    [IO.File]::WriteAllBytes($path, $ansi.GetBytes(($text -replace "`r?`n", "`r`n")))
    $path
}
function Convert-Script([string]$path, [string]$options) {
    $run = Invoke-Raw $tool "`"$path`" --force $options"
    if ($run.Code -ne 0) { throw "Conversion failed: $($run.Out)$($run.Err)" }
    $script:lastMessages = $run.Out
    [IO.Path]::ChangeExtension($path, '.exe')
}
function Get-Unpacked { @(Get-ChildItem -LiteralPath $unpackRoots -Force -Directory -ErrorAction SilentlyContinue | Where-Object Name -Match '^(b2e-|BatToExe-build-)') }
$existing = @(Get-Unpacked | ForEach-Object FullName)
function Get-Leftovers { @(Get-Unpacked | Where-Object { $existing -notcontains $_.FullName }) }

try {
    # Output, exit code, blocks, subroutines
    $bat = New-Script "$root\basic\basic.bat" @'
@echo off
setlocal EnableDelayedExpansion
set count=0
for /l %%i in (1,1,3) do ( set /a count+=%%i & echo step %%i total !count! )
call :work one "two words"
echo back 100%% done
echo to stderr 1>&2
exit /b 7
:work
echo in %0 with %1 and %~2
goto :eof
'@
    $exe = Convert-Script $bat
    $a = Invoke-Any $bat; $b = Invoke-Any $exe
    # %0 inside a subroutine is the label in a .bat; see "Known differences" in the README.
    $sameOut = ($a.Out -replace 'in :work', 'in X') -eq ($b.Out -replace 'in "[^"]+"', 'in X')
    Check 'Same output, errors and exit code' ($sameOut -and $a.Err -eq $b.Err -and $a.Code -eq 7 -and $b.Code -eq 7) @($a, $b)

    # Arguments
    $bat = New-Script "$root\arguments\arguments.bat" @'
@echo off
set "one=%~1"
set "two=%~2"
set "three=%~3"
set one & set two & set three
echo 4[%4] 5[%5] 6[%6] 7[%7] 8[%8] 9[%9]
if not "%~1"=="stop" echo all[%*]
'@
    $exe = Convert-Script $bat
    $driver = New-Script "$root\arguments\driver.cmd" @'
@"%~1" "a & b" "50%% off %%USERNAME%%" "x^y|z<w>" foo=bar "" /flag:"quoted value" "ends with \" 100%%
'@
    $a = Invoke-Any $driver "`"$bat`""; $b = Invoke-Any $driver "`"$exe`""
    Check 'Arguments with spaces, symbols and percent signs' ($a.Out -eq $b.Out -and $a.Err -eq $b.Err -and $b.Out -match '50% off %USERNAME%') @($a, $b)
    $driver = New-Script "$root\arguments\driver2.cmd" '@"%~1" stop a^&b c^|d "e"^^f'
    $bat2 = New-Script "$root\arguments\plain.bat" "@set `"v=%~1,%~4`"`r`n@set v`r`n@set `"w=%2`"`r`n@set w"
    $exe2 = Convert-Script $bat2
    $a = Invoke-Any $driver "`"$bat2`""; $b = Invoke-Any $driver "`"$exe2`""
    Check 'Unquoted symbols in arguments' ($a.Out -eq $b.Out -and $a.Err -eq $b.Err) @($a, $b)
    $a = Invoke-Any $bat; $b = Invoke-Any $exe
    Check 'No arguments' ($a.Out -eq $b.Out) @($a, $b)

    # Locations: every form of %~0, compared with the .bat after swapping the extension
    $bat = New-Script "$root\Program Files (x86) & more\paths.bat" @'
@echo off
setlocal
set "v=%~dp0" & set v
set "v=%~d0" & set v
set "v=%~p0" & set v
set "v=%~n0" & set v
set "v=%~x0" & set v
set "v=%~nx0" & set v
set "v=%~f0" & set v
set "v=%~dpnx0" & set v
set "v=%~dpn0.log" & set v
set "v=%~0" & set v
set "v=%~sdp0" & set v
set "v=%~s0" & set v
set v=%0
set v
if exist "%~dp0paths.bat" (
  set "v=in block %~dp0"
  set v
)
for %%I in ("%~dp0.") do set "v=%%~fI" & set v
echo literal %%~dp0 and %%~f0
set "x=1"
set "v=%x%%~n0%x%" & set v
set "v=%x%%~dp0" & set v
cd /d "%~dp0" && cd
call :sub
exit /b
:sub
set "v=sub %~dp0" & set v
goto :eof
'@
    $exe = Convert-Script $bat
    $a = Invoke-Any $bat; $b = Invoke-Any $exe
    Check 'Every form of %~dp0 and %~f0 in a folder with spaces, & and ()' ($a.Out.Replace('paths.bat', 'paths.exe').Replace('v=.bat', 'v=.exe').Replace('PATHS.BAT', 'PATHS.EXE') -eq $b.Out -and $b.Err -eq '') @($a, $b)
    $unicode = "$root\caf$([char]0xE9) $([char]0x65E5)$([char]0x672C)"
    New-Item -ItemType Directory -Path $unicode | Out-Null
    Copy-Item -LiteralPath $exe -Destination "$unicode\100% & done!.exe"
    $b = Invoke-Any "$unicode\100% & done!.exe" '' '' $unicode
    Check 'Renamed and moved exe with a Unicode folder and symbols in its name' ($b.Code -eq 0 -and $b.Err -eq '' -and $b.Out -match 'v=100% & done!\.exe') $b
    $where = New-Script "$root\where\where.bat" '@cd'
    $b = Invoke-Any (Convert-Script $where) '' '' $env:SystemRoot
    Check "Keeps the caller's current folder" ($b.Out.Trim() -eq $env:SystemRoot) $b

    # Scripts that read, restart or delete themselves
    $bat = New-Script "$root\self\read.bat" @'
@echo off
for /f "tokens=2 delims=:" %%a in ('findstr /b "::data" "%~f0"') do echo found %%a
for /f "usebackq skip=5 delims=" %%a in ("%~f0") do echo line %%a
exit /b
::data:alpha
::data:beta
'@
    $exe = Convert-Script $bat
    $a = Invoke-Any $bat; $b = Invoke-Any $exe
    Check 'Script that reads its own text' ($a.Out -eq $b.Out -and $b.Out -match 'found beta') @($a, $b)
    $bat = New-Script "$root\self\restart.bat" @'
@echo off
if "%~1"=="again" ( echo second run %~nx0 & exit /b 3 )
powershell -NoProfile -Command "exit (Start-Process -FilePath '%~f0' -ArgumentList 'again' -WorkingDirectory '%~dp0' -NoNewWindow -Wait -PassThru).ExitCode"
echo first run got %errorlevel%
"%~f0" again
'@
    $b = Invoke-Any (Convert-Script $bat)
    Check 'Script that restarts itself (the pattern used to ask for administrator rights)' (([regex]::Matches($b.Out, 'second run restart\.exe')).Count -eq 2 -and $b.Out -match 'first run got 3' -and $b.Code -eq 3) $b
    $bat = New-Script "$root\self\call.bat" @'
@echo off
if "%~1"=="set" ( set "got=%got%%~2" & exit /b 4 )
call "%~f0" set a
echo code %errorlevel%
call %0 set b
if 1==1 ( call "%~dp0%~nx0" set c )
echo got %got%
'@
    $a = Invoke-Any $bat; $b = Invoke-Any (Convert-Script $bat)
    Check 'Script that calls itself keeps the variables it sets' ($a.Out -eq $b.Out -and $b.Out -match 'got abc') @($a, $b)
    $bat = New-Script "$root\self\delete.bat" "@echo off`r`necho working`r`n(goto) 2>nul & del `"%~f0`""
    $exe = Convert-Script $bat
    $b = Invoke-Any $exe
    Check 'Script that deletes itself leaves the exe alone' ($b.Out.Trim() -eq 'working' -and $b.Err -eq '' -and (Test-Path -LiteralPath $exe)) $b

    # Typed input and redirection
    $bat = New-Script "$root\input\input.cmd" "@echo off`r`nset /p name=Name: `r`necho Hello %name%`r`nfindstr x"
    $exe = Convert-Script $bat
    $a = Invoke-Any $bat '' "Sam`r`nxyz`r`nabc`r`n"; $b = Invoke-Any $exe '' "Sam`r`nxyz`r`nabc`r`n"
    Check 'Typed or piped input' ($a.Out -eq $b.Out -and $b.Out -match 'Hello Sam') @($a, $b)
    $driver = New-Script "$root\input\pipe.cmd" "@echo Ann| `"%~1`" > `"%~dp0out.txt`"`r`n@type `"%~dp0out.txt`""
    $b = Invoke-Any $driver "`"$exe`""
    Check 'Pipes and redirects to a file' ($b.Out -match 'Hello Ann') $b

    # Included files
    New-Script "$root\files\data\one.txt" 'packed one' | Out-Null
    New-Script "$root\files\data\sub\two words.txt" 'packed two' | Out-Null
    New-Script "$root\files\helper.bat" "@echo helper %~1 from %~n0" | Out-Null
    (Get-Item -LiteralPath "$root\files\data\one.txt").IsReadOnly = $true
    $bat = New-Script "$root\files\files.bat" @'
@echo off
type "%~dp0data\one.txt"
echo.
type "%~dp0data\sub\two words.txt"
echo.
for %%F in ("%~dp0data\*.txt") do echo saw %%~nxF
call "%~dp0helper.bat" hello
echo note>"%~dp0data-result.txt"
if exist "%~dp0data-result.txt" echo wrote beside exe
'@
    $exe = Convert-Script $bat "--include `"$root\files\data`" --include `"$root\files\helper.bat`""
    $quiet = $script:lastMessages -notmatch 'may not find'
    New-Item -ItemType Directory -Path "$root\alone" | Out-Null
    Copy-Item -LiteralPath $exe -Destination "$root\alone\files.exe"
    $b = Invoke-Any "$root\alone\files.exe"
    Check 'Included files and folders work without the originals' ($quiet -and $b.Err -eq '' -and $b.Out -match 'packed one' -and $b.Out -match 'packed two' -and $b.Out -match 'saw one\.txt' -and $b.Out -match 'helper hello from helper') $b
    Check 'New files are written beside the exe' (Test-Path -LiteralPath "$root\alone\data-result.txt")
    $null = New-Script "$root\mention\settings.ini" 'a'
    $null = New-Script "$root\mention\tools\zip.cmd" '@rem'
    $null = New-Script "$root\mention\unrelated.txt" 'b'
    $null = Convert-Script (New-Script "$root\mention\mention.bat" "@set tool=zip.cmd`r`n@call `"%~dp0tools\%tool%`"`r`n@type `"%~dp0settings.ini`"")
    Check 'Names the files that must stay beside the exe' ($script:lastMessages -match 'mentions them: settings\.ini, tools\\zip\.cmd\.') $script:lastMessages
    $bat = New-Script "$root\files\folder.bat" "@echo off`r`npushd %~dp0`r`ntype data\one.txt`r`npopd"
    $null = Convert-Script $bat "--include `"$root\files\data`""
    Check 'Warns when an included file may not be found' ($script:lastMessages -match 'may not find the packed copy') $script:lastMessages
    $exe = Convert-Script $bat "--include `"$root\files\data`" --use-included-folder"
    Move-Item -LiteralPath $exe -Destination "$root\alone\folder.exe"
    $b = Invoke-Any "$root\alone\folder.exe"
    Check 'Included folder as the script folder' ($b.Out -match 'packed one' -and $b.Err -eq '') $b
    Check 'Temporary files are removed' ((Get-Leftovers).Count -eq 0) (Get-Leftovers).FullName

    # A program that outlives the script, a killed run, and runs at the same time
    $late = Convert-Script (New-Script "$root\late\late.bat" "@echo off`r`nping -n 4 127.0.0.1 >nul`r`ntype `"%~dp0late.txt`" > `"%~1`"")
    New-Script "$root\late\late.txt" 'still here' | Out-Null
    $bat = New-Script "$root\late\starter.bat" "@start `"`" /b `"%~dp0late.exe`" `"%~1`" >nul 2>&1 <nul"
    $exe = Convert-Script $bat "--include `"$late`" --include `"$root\late\late.txt`""
    Start-Process -FilePath $exe -ArgumentList "`"$root\late\result.txt`"" -WindowStyle Hidden -Wait
    $deadline = (Get-Date).AddSeconds(20)
    while (-not ((Test-Path "$root\late\result.txt") -and (Get-Item "$root\late\result.txt").Length) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 200 }
    Check 'Included program keeps its files after the script ends' ((Get-Content "$root\late\result.txt" -ErrorAction SilentlyContinue) -eq 'still here')
    # Without administrator rights the next run removes that folder. With them it stays, as the README says.
    if ($elevated) { $existing += @(Get-Leftovers | ForEach-Object FullName) }

    $exe = Convert-Script (New-Script "$root\slow\slow.bat" "@echo off`r`necho started`r`nping -n %1 127.0.0.1 >nul`r`necho finished")
    $quick = Convert-Script (New-Script "$root\slow\quick.bat" '@echo quick')
    if ($elevated) { 'SKIP  Cleaning up after a killed run (only done without administrator rights)' }
    else {
        $killed = Start-Raw $exe '30'
        $null = $killed.StandardOutput.ReadLine()
        $steady = Start-Raw $exe '6'
        $null = $steady.StandardOutput.ReadLine()
        $before = (Get-Leftovers).Count
        & "$env:SystemRoot\System32\taskkill.exe" /pid $killed.Id /t /f | Out-Null
        $killed.WaitForExit()
        Start-Sleep -Milliseconds 500
        $null = Invoke-Any $quick
        $during = (Get-Leftovers).Count
        $rest = $steady.StandardOutput.ReadToEnd(); $steady.WaitForExit()
        Check 'Next run cleans up after a killed run and leaves a running one alone' ($before -ge 2 -and $during -eq 1 -and $rest.Trim() -eq 'finished') "before $before, during $during, rest '$rest'"
    }
    $null = Invoke-Any $quick
    # An administrator script must run from a folder that other programs cannot change.
    $where = Convert-Script (New-Script "$root\slow\where.bat" '@icacls "%BATEXE_UNPACKED%.." & echo %BATEXE_UNPACKED%')
    $b = Invoke-Any $where
    $expected = if ($elevated) { "$env:SystemRoot\Temp\b2e-" } else { "$temp\b2e-" }
    $private = -not $elevated -or ($b.Out -match 'BUILTIN\\Users:\(OI\)\(CI\)\(RX\)' -and $b.Out -notmatch [regex]::Escape($env:USERNAME + ':'))
    Check 'Unpacks to the right folder with the right permissions' ($b.Out.Contains($expected) -and $private) $b
    Check 'No temporary files left at the end' ((Get-Leftovers).Count -eq 0) (Get-Leftovers).FullName

    # Encodings
    $bytes = $ansi.GetBytes("@echo off`r`necho ") + [byte[]](0x82, 0x9C, 0xE1, 0xFE) + $ansi.GetBytes("`r`n")
    $bat = New-Script "$root\encoding\oem.bat" 'x'; [IO.File]::WriteAllBytes($bat, $bytes)
    $a = Invoke-Any $bat; $b = Invoke-Any (Convert-Script $bat)
    Check 'Accents saved in a DOS code page' ($a.Out -eq $b.Out) @($a, $b)
    $accent = "$([char]0xE9)$([char]0x65E5)"
    $bat = "$root\encoding\utf8.bat"
    [IO.File]::WriteAllText($bat, "@echo off`r`nchcp 65001 >nul`r`necho $accent`r`n", (New-Object Text.UTF8Encoding $false))
    $a = Invoke-Any $bat; $b = Invoke-Any (Convert-Script $bat)
    Check 'UTF-8 with chcp 65001' ($a.Out -eq $b.Out -and [Text.Encoding]::UTF8.GetString($ansi.GetBytes($b.Out)).Contains($accent)) @($a, $b)
    foreach ($case in @(@('UTF-8 with a marker', (New-Object Text.UTF8Encoding $true)), @('UTF-16', [Text.Encoding]::Unicode))) {
        [IO.File]::WriteAllText("$root\encoding\marked.bat", "@echo off`r`necho plain`r`n", $case[1])
        $b = Invoke-Any (Convert-Script "$root\encoding\marked.bat")
        Check "$($case[0]) runs cleanly" ($b.Out.Trim() -eq 'plain' -and $b.Err -eq '') $b
    }
    [IO.File]::WriteAllText("$root\encoding\unix.bat", "@echo off`ngoto end`necho skipped`n:end`necho reached`n")
    $b = Invoke-Any (Convert-Script "$root\encoding\unix.bat")
    Check 'Unix line endings' ($b.Out.Trim() -eq 'reached') $b

    # Properties of the exe
    $bat = New-Script "$root\details\details.bat" '@exit /b 5'
    Add-Type -AssemblyName System.Drawing
    $picture = New-Object Drawing.Bitmap 300, 200
    $graphics = [Drawing.Graphics]::FromImage($picture); $graphics.Clear([Drawing.Color]::Red); $graphics.Dispose()
    $picture.Save("$root\details\icon.png"); $picture.Dispose()
    $exe = Convert-Script $bat "--icon `"$root\details\icon.png`" --name `"My \`"Tool\`" ); //`" --version 2.3 --company `"Example $([char]0xA9) Ltd`" --description `"Does things`" --copyright `"(c) Me`""
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($exe)
    Check 'Name, version, company, description and copyright' ($info.ProductName -eq 'My "Tool" ); //' -and $info.FileVersion -eq '2.3.0.0' -and $info.ProductVersion -eq '2.3' -and $info.CompanyName -eq "Example $([char]0xA9) Ltd" -and $info.FileDescription -eq 'Does things' -and $info.LegalCopyright -eq '(c) Me') $info
    $shown = [Drawing.Icon]::ExtractAssociatedIcon($exe).ToBitmap().GetPixel(16, 16)
    Check 'Icon made from a picture' ($shown.R -gt 200 -and $shown.G -lt 50) $shown
    Check 'Exe with details still returns the exit code' ((Invoke-Any $exe).Code -eq 5)

    $exe = Convert-Script $bat '--admin'
    $level = $ansi.GetString([IO.File]::ReadAllBytes($exe)) -match 'level="requireAdministrator"'
    $refused = $elevated
    if (-not $elevated) { try { $null = Start-Raw $exe '' } catch { $refused = $_.Exception.InnerException.NativeErrorCode -eq 740 } }
    Check 'Administrator option makes Windows require elevation' ($level -and $refused)

    $bat = New-Script "$root\hidden\hidden.bat" "@echo off`r`nset /p word=`r`necho hidden %word%`r`nexit /b 4"
    $exe = Convert-Script $bat '--hidden'
    $image = [IO.File]::ReadAllBytes($exe)
    $subsystem = [BitConverter]::ToUInt16($image, [BitConverter]::ToInt32($image, 0x3C) + 0x5C)
    $b = Invoke-Any $exe '' "output`r`n"
    Check 'Hidden option builds a windowless program that still returns its result' ($subsystem -eq 2 -and $b.Code -eq 4 -and $b.Out.Trim() -eq 'hidden output') $b
    $exe = Convert-Script (New-Script "$root\hidden\alone.bat" "@echo off`r`n%SystemRoot%\System32\timeout.exe /t 1 >`"%~dp0alone.txt`" 2>&1`r`n>>`"%~dp0alone.txt`" echo result %errorlevel%") '--hidden'
    Start-Process -FilePath $exe -Wait
    Check 'Hidden program started from Explorer runs normally' ((Get-Content -LiteralPath "$root\hidden\alone.txt" -Raw) -match 'result 0') (Get-Content -LiteralPath "$root\hidden\alone.txt")
    $null = Convert-Script (New-Script "$root\hidden\wait.bat" "@echo off`r`npause`r`nset /p a=Name`r`nset PASSWORD=hunter2") '--hidden'
    Check 'Warns about hidden prompts and passwords' ($script:lastMessages -match 'on lines 2, 3' -and $script:lastMessages -match 'password or key on line 4' -and $script:lastMessages -notmatch 'hunter2') $script:lastMessages

    # Refused conversions
    $good = New-Script "$root\refuse\good.bat" '@echo hi'
    $null = New-Script "$root\refuse\empty.bat" ''
    $null = New-Script "$root\refuse\text.txt" 'x'
    [IO.File]::WriteAllBytes("$root\refuse\binary.bat", [byte[]](77, 90, 0, 1, 2))
    $null = Convert-Script $good
    foreach ($case in @(
        @('missing script', "`"$root\refuse\none.bat`"", 1), @('empty script', "`"$root\refuse\empty.bat`"", 1),
        @('other file type', "`"$root\refuse\text.txt`"", 1), @('binary file', "`"$root\refuse\binary.bat`"", 1),
        @('existing exe without --force', "`"$good`"", 1), @('bad version', "`"$good`" -f --version 1.x", 1),
        @('missing icon', "`"$good`" -f --icon `"$root\none.ico`"", 1), @('icon that is not a picture', "`"$good`" -f --icon `"$good`"", 1),
        @('missing include', "`"$good`" -f --include `"$root\none.dll`"", 1), @('unknown option', "`"$good`" --nope", 2), @('option without a value', "`"$good`" -o", 2))) {
        $run = Invoke-Raw $tool $case[1]
        Check "Refuses: $($case[0])" ($run.Code -eq $case[2] -and $run.Err.Trim().Length -gt 0 -and $run.Err -notmatch '   at ') $run
    }
    Check 'Converter leaves no temporary files' ((Get-Leftovers).Count -eq 0) (Get-Leftovers).FullName
}
finally {
    $env:TEMP, $env:TMP = $oldTemp
    [Console]::InputEncoding = $oldInput
    Get-ChildItem -LiteralPath $root -Recurse -Force -File -ErrorAction SilentlyContinue | Where-Object IsReadOnly | ForEach-Object { $_.IsReadOnly = $false }
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
''
"$script:passed passed, $($script:failed.Count) failed"
if ($script:failed.Count) { exit 1 }
