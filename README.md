# BAT to EXE

Turns a `.bat` or `.cmd` file into a single `.exe` for Windows 10 and 11. The exe is small (about 14 KB plus any files you pack into it) and runs without installing anything.

![The BAT to EXE window](docs/window.png)

## What it does

- Drag and drop window, plus a command-line version for build scripts.
- `%~dp0`, `%~f0` and similar references keep working. They point to the exe, not to a temporary folder.
- Arguments, exit codes, typed input, pipes and redirects behave as they do with the script.
- Options for an icon, administrator rights, no console window, and a pause at the end.
- Packs extra files and folders into the exe.
- Sets the product name, version, company and copyright that Windows shows.
- Works offline. It downloads nothing and sends nothing.

## Get it

Download `BatToExe.exe` from the [Releases](../../releases) page. It needs no installation.

You can also build it with the C# compiler that is already part of Windows:

```bat
build.bat
```

This creates two programs in `output`:

| Program | Use |
|---|---|
| `BatToExe.exe` | The window |
| `bat2exe.exe` | The command line |

Both need .NET Framework 4.7.2 or later, and so do the exes they make. Windows 11 and Windows 10 version 1803 or later include it.

## Use the window

1. Drop a script on the window, or choose **Browse**.
2. Set any options you want.
3. Choose **Convert**.

The app lists files that the script mentions. Keep them beside the exe, or tick them on the **Include files** tab to pack them inside.

## Use the command line

```bat
bat2exe backup.bat
bat2exe backup.bat -o dist\backup.exe --icon backup.png --version 1.2.0
bat2exe setup.bat --admin --include tools --include settings.ini
```

Run `bat2exe --help` to see every option. The exit code is 0 when the conversion worked, 1 when it failed and 2 when the options were wrong.

## Packed files

Refer to a packed file through the script's folder, and the exe finds its own copy:

```bat
"%~dp0tools\7z.exe" x "%~dp0data.zip"
```

If the script changes to its own folder first and then uses plain names, turn on **Use the included files as the script's folder** (`--use-included-folder`). `%~dp0` then means the folder with the packed files. That folder is deleted when the script ends, so don't save results there.

These variables are available inside a converted script:

| Variable | Value |
|---|---|
| `%BATEXE_PATH%` | Full path of the exe |
| `%BATEXE_DIR%` | Folder of the exe, ending in `\` |
| `%BATEXE_UNPACKED%` | Folder with the packed files, ending in `\` |

## Before you share an exe

- **The script is not hidden.** Anyone who has the exe can read the script inside it. Never put passwords or keys in it.
- **Windows may show a warning.** The exes are not signed, so SmartScreen can warn about them, and some antivirus programs distrust any script packed as an exe. Signing the exe with your own certificate is the proper fix.

## How it works

The converter compiles a small runner with your script inside it. When the exe starts, the runner unpacks the script to a new temporary folder, runs it with `cmd.exe`, passes on the exit code and deletes the folder. It also cleans up after Ctrl+C or a closed window. With administrator rights it uses a folder that only administrators can change, so other programs cannot swap the script before it runs.

## Known differences from the script

- `%0` inside a `:label` subroutine gives the path of the exe, not the label.
- `%~z0`, `%~t0` and `%~a0` describe the unpacked copy of the script.
- With a hidden window and output redirected to a file, `timeout` fails because there is no keyboard. Use `ping -n 6 127.0.0.1 >nul` to wait five seconds.
- If Task Manager ends the exe, or a packed program keeps running after the script, the temporary folder stays until a converted exe runs again. With administrator rights it stays in `C:\Windows\Temp`.

## Tests

```bat
powershell -ExecutionPolicy Bypass -File tests\run-tests.ps1
```

The tests convert real scripts, run each `.bat` and its exe the same way, and compare the results.

GitHub runs them on every push. To publish a new version, change the version numbers in `src/AssemblyInfo.cs`, update `.github/release-notes.md`, then push to `main`. If the tests pass, a release with both programs is created.

## License

[MIT](LICENSE)
