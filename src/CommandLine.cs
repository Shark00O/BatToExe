using System;
using System.IO;

namespace BatToExe
{
    internal static class CommandLine
    {
        private const string Help = @"Turns a .bat or .cmd file into an exe.

bat2exe <script> [options]

  -o, --output <file>       Where to save the exe. Default: beside the script.
  -f, --force               Replace the exe if it already exists.
  -a, --admin               Ask for administrator rights when the exe starts.
      --hidden              Run without a console window.
      --keep-open           Wait for a key at the end when opened by double-click.
  -i, --icon <file>         Icon: .ico, .png, .jpg, .bmp or .gif.
      --include <path>      Pack a file or folder into the exe. Can be repeated.
      --use-included-folder Make %~dp0 mean the folder with the included files.
      --name <text>         Product name.
      --version <number>    Version, such as 1.2.0.
      --company <text>      Company or author.
      --description <text>  Description shown in Windows.
      --copyright <text>    Copyright text.
  -h, --help                Show this help.

The script inside the exe can be read by anyone who has the exe.
Exit codes: 0 converted, 1 conversion failed, 2 wrong options.";

        private static int Main(string[] args)
        {
            if (args.Length == 0 || Array.Exists(args, a => a == "-h" || a == "--help" || a == "/?"))
            {
                Console.WriteLine(Help);
                return args.Length == 0 ? 2 : 0;
            }
            try
            {
                ConversionResult result = Converter.Convert(Parse(args));
                foreach (string note in result.Notes) Console.WriteLine("Note: " + note);
                foreach (string warning in result.Warnings) Console.WriteLine("Warning: " + warning);
                Console.WriteLine("Created " + result.Output + " (" + (result.Size + 1023) / 1024 + " KB)");
                return 0;
            }
            catch (ArgumentException error)
            {
                Console.Error.WriteLine(error.Message + " Run bat2exe --help to see the options.");
                return 2;
            }
            catch (ConversionException error)
            {
                Console.Error.WriteLine("Error: " + error.Message);
                return 1;
            }
            catch (IOException error)
            {
                Console.Error.WriteLine("Error: " + error.Message);
                return 1;
            }
            catch (UnauthorizedAccessException error)
            {
                Console.Error.WriteLine("Error: " + error.Message);
                return 1;
            }
        }

        private static ConversionOptions Parse(string[] args)
        {
            var options = new ConversionOptions();
            var includes = new System.Collections.Generic.List<string>();
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "-o": case "--output": options.Output = Value(args, ref i); break;
                    case "-f": case "--force": options.Overwrite = true; break;
                    case "-a": case "--admin": options.Administrator = true; break;
                    case "--hidden": options.Hidden = true; break;
                    case "--keep-open": options.KeepOpen = true; break;
                    case "-i": case "--icon": options.Icon = Value(args, ref i); break;
                    case "--include": includes.Add(Value(args, ref i)); break;
                    case "--use-included-folder": options.UnpackedIsScriptFolder = true; break;
                    case "--name": options.ProductName = Value(args, ref i); break;
                    case "--version": options.Version = Value(args, ref i); break;
                    case "--company": options.Company = Value(args, ref i); break;
                    case "--description": options.Description = Value(args, ref i); break;
                    case "--copyright": options.Copyright = Value(args, ref i); break;
                    default:
                        if (args[i].StartsWith("-", StringComparison.Ordinal)) throw new ArgumentException("Unknown option " + args[i] + ".");
                        if (options.Script != null) throw new ArgumentException("Give one script at a time.");
                        options.Script = args[i];
                        break;
                }
            }
            if (options.Script == null) throw new ArgumentException("No script was given.");
            if (options.UnpackedIsScriptFolder && includes.Count == 0) throw new ArgumentException("--use-included-folder needs at least one --include.");
            // Included paths can depend on the script's folder, so they are resolved last.
            foreach (string path in includes)
            {
                if (Directory.Exists(path)) options.Files.AddRange(Converter.ExpandFolder(options.Script, path));
                else options.Files.Add(new IncludedFile { Source = path, RelativePath = Converter.RelativePathFor(options.Script, path) });
            }
            return options;
        }

        private static string Value(string[] args, ref int index)
        {
            if (index + 1 >= args.Length) throw new ArgumentException(args[index] + " needs a value.");
            return args[++index];
        }
    }
}
