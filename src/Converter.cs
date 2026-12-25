using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace BatToExe
{
    internal sealed class ConversionException : Exception
    {
        internal ConversionException(string message) : base(message) { }
    }

    internal sealed class IncludedFile
    {
        internal string Source;
        internal string RelativePath;
    }

    internal sealed class ConversionOptions
    {
        internal string Script;
        internal string Output;
        internal string Icon;
        internal bool Administrator;
        internal bool Hidden;
        internal bool KeepOpen;
        internal bool UnpackedIsScriptFolder;
        internal bool Overwrite;
        internal string ProductName;
        internal string Version;
        internal string Company;
        internal string Description;
        internal string Copyright;
        internal readonly List<IncludedFile> Files = new List<IncludedFile>();
    }

    internal sealed class ConversionResult
    {
        internal string Output;
        internal long Size;
        internal readonly List<string> Notes = new List<string>();
        internal readonly List<string> Warnings = new List<string>();
    }

    internal static class Converter
    {
        private const long LargestScript = 50L * 1024 * 1024;
        private const long LargestTotal = 1024L * 1024 * 1024;
        private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

        internal static ConversionResult Convert(ConversionOptions options)
        {
            var result = new ConversionResult();
            string script = CheckScript(options.Script);
            string output = CheckOutput(options, script);
            string version = NormalizeVersion(options.Version);
            Dictionary<string, IncludedFile> files = CheckFiles(options.Files, script, output);

            bool utf8;
            string text = ReadScript(script, result, out utf8);
            Encoding nameEncoding = utf8 ? Encoding.UTF8 : Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            // Compare file names with the script byte for byte, whatever its code page.
            var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in files.Keys)
                keys[Latin1.GetString(nameEncoding.GetBytes(path))] = path;

            var rewriter = new ScriptRewriter(keys.Keys, options.UnpackedIsScriptFolder);
            string rewritten = rewriter.Rewrite(text);
            Report(options, text, rewriter, keys, result);
            string folder = Path.GetDirectoryName(script);
            List<string> outside = FindMentionedFiles(script).Where(name =>
                !Path.Combine(folder, name).Equals(output, StringComparison.OrdinalIgnoreCase) &&
                !files.Values.Any(f => f.Source.Equals(Path.Combine(folder, name), StringComparison.OrdinalIgnoreCase))).ToList();
            if (outside.Count > 0)
                result.Notes.Add("Keep beside the exe, because the script mentions " + (outside.Count == 1 ? "it" : "them") + ": " +
                    string.Join(", ", outside.Take(6)) + (outside.Count > 6 ? " and " + (outside.Count - 6) + " more" : "") + ".");

            string work = Path.Combine(Path.GetTempPath(), "BatToExe-build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                WritePayload(Path.Combine(work, "payload.zip"), Latin1.GetBytes(rewritten), files);
                File.WriteAllText(Path.Combine(work, "Runner.cs"), ReadResource("Runner.cs"), Encoding.UTF8);
                File.WriteAllText(Path.Combine(work, "Config.cs"),
                    BuildConfig(options, script, output, version, rewriter.Names, files.Count > 0), Encoding.UTF8);
                File.WriteAllText(Path.Combine(work, "app.manifest"), ReadResource("runner.manifest")
                    .Replace("{LEVEL}", options.Administrator ? "requireAdministrator" : "asInvoker"), Encoding.UTF8);
                bool icon = !string.IsNullOrWhiteSpace(options.Icon);
                if (icon) IconFile.Prepare(options.Icon.Trim(), Path.Combine(work, "app.ico"));
                Compile(work, options.Hidden, icon);
                SaveOutput(Path.Combine(work, "output.exe"), output, options.Overwrite);
            }
            finally
            {
                try { Directory.Delete(work, true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            result.Output = output;
            result.Size = new FileInfo(output).Length;
            return result;
        }

        // Lists files beside the script whose names appear in it, so the user can decide whether to pack them.
        internal static List<string> FindMentionedFiles(string script)
        {
            var found = new List<string>();
            string folder = Path.GetDirectoryName(Path.GetFullPath(script));
            byte[] bytes = File.ReadAllBytes(script);
            if (bytes.Length > LargestScript) return found;
            Encoding encoding = IsUtf8(bytes) ? Encoding.UTF8 : Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            string text;
            using (var reader = new StreamReader(new MemoryStream(bytes), encoding, true)) text = reader.ReadToEnd().Replace('/', '\\');
            int budget = 5000;
            FindMentionedFiles(folder, "", text, Path.GetFileName(script), 3, ref budget, found);
            return found;
        }

        private static void FindMentionedFiles(string folder, string prefix, string text, string ownName, int depth, ref int budget, List<string> found)
        {
            string[] entries;
            try { entries = Directory.GetFiles(folder); }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }
            foreach (string path in entries)
            {
                if (--budget < 0) return;
                string name = Path.GetFileName(path);
                if (prefix.Length == 0 && name.Equals(ownName, StringComparison.OrdinalIgnoreCase)) continue;
                if (Mentions(text, prefix + name) || (prefix.Length > 0 && Mentions(text, name) &&
                     text.IndexOf(prefix.Substring(0, prefix.IndexOf('\\')), StringComparison.OrdinalIgnoreCase) >= 0))
                    found.Add(prefix + name);
            }
            if (depth == 0) return;
            foreach (string child in Directory.GetDirectories(folder))
            {
                if ((File.GetAttributes(child) & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) continue;
                FindMentionedFiles(child, prefix + Path.GetFileName(child) + "\\", text, ownName, depth - 1, ref budget, found);
            }
        }

        // The name must stand on its own, or come straight after a form of %~0 such as %~dp0.
        private static bool Mentions(string text, string name)
        {
            return Regex.IsMatch(text, @"((?<=%~[a-z]*0)|(?<![\w.-]))" + Regex.Escape(name) + @"(?![\w-])", RegexOptions.IgnoreCase);
        }

        // Files under the script's folder keep their relative path. Anything else goes to the top level.
        internal static string RelativePathFor(string script, string file)
        {
            string full = Path.GetFullPath(file);
            if (!string.IsNullOrWhiteSpace(script))
            {
                string folder = Path.GetDirectoryName(Path.GetFullPath(script)).TrimEnd('\\') + "\\";
                if (full.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) return full.Substring(folder.Length);
            }
            return Path.GetFileName(full);
        }

        internal static IEnumerable<IncludedFile> ExpandFolder(string script, string folder)
        {
            string root = Path.GetFullPath(folder).TrimEnd('\\');
            string start = RelativePathFor(script, root);
            foreach (string file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                yield return new IncludedFile { Source = file, RelativePath = start + file.Substring(root.Length) };
        }

        private static string CheckScript(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ConversionException("Choose a .bat or .cmd file first.");
            string full = FullPath(path, "script");
            string extension = Path.GetExtension(full).ToLowerInvariant();
            if (extension != ".bat" && extension != ".cmd") throw new ConversionException("The script must be a .bat or .cmd file.");
            var info = new FileInfo(full);
            if (!info.Exists) throw new ConversionException("Script not found: " + full);
            if (info.Length == 0) throw new ConversionException("The script is empty.");
            if (info.Length > LargestScript) throw new ConversionException("The script is larger than 50 MB, so it is probably not a batch file.");
            return full;
        }

        private static string CheckOutput(ConversionOptions options, string script)
        {
            string output = string.IsNullOrWhiteSpace(options.Output) ? Path.ChangeExtension(script, ".exe") : FullPath(options.Output, "output");
            if (!output.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) output += ".exe";
            if (Directory.Exists(output)) throw new ConversionException("The output path is a folder: " + output);
            if (File.Exists(output) && !options.Overwrite) throw new ConversionException("The output file already exists: " + output);
            return output;
        }

        private static string FullPath(string path, string what)
        {
            try { return Path.GetFullPath(path.Trim().Trim('"')); }
            catch (Exception error)
            {
                if (error is ArgumentException || error is NotSupportedException || error is PathTooLongException)
                    throw new ConversionException("The " + what + " path is not valid: " + path);
                throw;
            }
        }

        private static string NormalizeVersion(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return "1.0.0.0";
            string[] parts = version.Trim().Split('.');
            ushort number;
            if (parts.Length > 4 || parts.Any(p => !ushort.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number == ushort.MaxValue))
                throw new ConversionException("The version must be one to four numbers, each up to 65534, such as 1.0 or 2.3.1.");
            return string.Join(".", parts.Concat(Enumerable.Repeat("0", 4 - parts.Length)));
        }

        private static Dictionary<string, IncludedFile> CheckFiles(IEnumerable<IncludedFile> included, string script, string output)
        {
            var files = new Dictionary<string, IncludedFile>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (IncludedFile file in included)
            {
                string source = FullPath(file.Source, "included file");
                string relative = file.RelativePath.Replace('/', '\\').Trim('\\');
                if (relative.Length == 0 || Path.IsPathRooted(relative) || relative.Split('\\').Any(p => p == ".." || p == "." || p.Length == 0))
                    throw new ConversionException("The included file has an unusable path: " + file.RelativePath);
                if (!File.Exists(source)) throw new ConversionException("Included file not found: " + source);
                if (source.Equals(output, StringComparison.OrdinalIgnoreCase)) throw new ConversionException("The output file cannot also be an included file: " + source);
                if (source.Equals(script, StringComparison.OrdinalIgnoreCase)) continue;
                IncludedFile existing;
                if (files.TryGetValue(relative, out existing))
                {
                    if (existing.Source.Equals(source, StringComparison.OrdinalIgnoreCase)) continue;
                    throw new ConversionException("Two included files would both be named " + relative + ".");
                }
                total += new FileInfo(source).Length;
                files.Add(relative, new IncludedFile { Source = source, RelativePath = relative });
            }
            if (total > LargestTotal) throw new ConversionException("The included files are larger than 1 GB in total.");
            return files;
        }

        private static string ReadScript(string path, ConversionResult result, out bool utf8)
        {
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 2 && ((bytes[0] == 0xFF && bytes[1] == 0xFE) || (bytes[0] == 0xFE && bytes[1] == 0xFF)))
            {
                Encoding unicode = bytes[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode;
                bytes = Encoding.UTF8.GetBytes(unicode.GetString(bytes, 2, bytes.Length - 2));
                result.Notes.Add("The script was saved as UTF-16, which cmd.exe cannot run. The exe uses a UTF-8 copy.");
            }
            else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                bytes = bytes.Skip(3).ToArray();
                result.Notes.Add("Removed the hidden UTF-8 marker at the start, which makes cmd.exe report an error on the first line.");
            }
            if (Array.IndexOf(bytes, (byte)0) >= 0) throw new ConversionException("This file contains binary data, so it is not a plain batch script.");

            utf8 = IsUtf8(bytes);
            string text = Latin1.GetString(bytes);
            if (Regex.IsMatch(text, @"(?<!\r)\n"))
            {
                text = Regex.Replace(text, @"(?<!\r)\n", "\r\n");
                result.Notes.Add("Changed Unix line endings to Windows ones. cmd.exe can miss labels without them.");
            }
            if (utf8 && bytes.Any(b => b >= 0x80) && !Regex.IsMatch(text, @"\bchcp(\.com)?\s+65001\b", RegexOptions.IgnoreCase))
                result.Warnings.Add("The script has accented or non-English characters saved as UTF-8. Add the line \"chcp 65001 >nul\" near the top if they display wrongly.");
            return text;
        }

        private static bool IsUtf8(byte[] bytes)
        {
            try { new UTF8Encoding(false, true).GetCharCount(bytes); return true; }
            catch (DecoderFallbackException) { return false; }
        }

        private static void Report(ConversionOptions options, string text, ScriptRewriter rewriter, Dictionary<string, string> keys, ConversionResult result)
        {
            if (rewriter.FolderReferences > 0) result.Notes.Add(Count(rewriter.FolderReferences, "script folder reference") + " (such as %~dp0) will use the exe's folder.");
            if (rewriter.UnpackedReferences > 0) result.Notes.Add(Count(rewriter.UnpackedReferences, "script folder reference") + " will use the included files.");
            if (rewriter.ExeReferences > 0) result.Notes.Add(Count(rewriter.ExeReferences, "reference") + " to the script file (such as %~f0) will use the exe.");
            if (rewriter.SelfReadLines.Count > 0) result.Notes.Add("The script reads its own text on " + Lines(rewriter.SelfReadLines) + ". That still reads the script.");
            if (rewriter.AttributeLines.Count > 0) result.Warnings.Add("The script asks for its own size, date or attributes on " + Lines(rewriter.AttributeLines) + ". The exe reports those of the unpacked copy.");

            var waiting = new List<int>();
            var secrets = new List<int>();
            string[] lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
            for (int i = 0; i < lines.Length; i++)
            {
                if (Regex.IsMatch(lines[i], @"^\s*@?\s*(rem\b|::)", RegexOptions.IgnoreCase)) continue;
                if (Regex.IsMatch(lines[i], @"(^|[&|(]|\bdo\b|\belse\b)\s*@?\s*(pause\b|choice\b|set\s+/p\b(?!.*=\s*<))", RegexOptions.IgnoreCase)) waiting.Add(i + 1);
                if (Regex.IsMatch(lines[i], @"\w*(password|passwd|pwd|secret|api_?key|token)\w*\s*=\s*[^\s%!""]", RegexOptions.IgnoreCase)) secrets.Add(i + 1);
            }
            if (options.Hidden && waiting.Count > 0)
                result.Warnings.Add("The script waits for a key or typed answer on " + Lines(waiting) + ". With a hidden window it would wait forever.");
            if (secrets.Count > 0)
                result.Warnings.Add("There may be a password or key on " + Lines(secrets) + ". Anyone who has the exe can read the script inside it.");
            if (options.Hidden && options.KeepOpen)
                result.Warnings.Add("Keep window open has no effect when the window is hidden.");

            if (keys.Count > 0 && !options.UnpackedIsScriptFolder)
            {
                List<string> unused = keys.Where(k => !rewriter.UsedFiles.Contains(k.Key)).Select(k => k.Value).ToList();
                if (unused.Count > 0)
                    result.Warnings.Add("The script does not use %~dp0 directly in front of " + unused[0] +
                        (unused.Count > 1 ? " and " + Count(unused.Count - 1, "other included file") : "") +
                        ", so it may not find the packed copy. If so, turn on \"Use the included files as the script's folder\", or write %BATEXE_UNPACKED% in front of the name.");
            }
        }

        private static string Count(int number, string noun)
        {
            return number + " " + noun + (number == 1 ? "" : "s");
        }

        private static string Lines(List<int> numbers)
        {
            return (numbers.Count == 1 ? "line " : "lines ") + string.Join(", ", numbers.Take(5)) + (numbers.Count > 5 ? " and more" : "");
        }

        private static void WritePayload(string path, byte[] script, Dictionary<string, IncludedFile> files)
        {
            using (var stream = new FileStream(path, FileMode.CreateNew))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                using (Stream entry = archive.CreateEntry("script").Open())
                    entry.Write(script, 0, script.Length);
                foreach (IncludedFile file in files.Values)
                {
                    ZipArchiveEntry entry = archive.CreateEntry("files/" + file.RelativePath.Replace('\\', '/'));
                    DateTime modified = File.GetLastWriteTime(file.Source);
                    if (modified.Year >= 1980 && modified.Year <= 2107) entry.LastWriteTime = modified;
                    using (var source = new FileStream(file.Source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (Stream target = entry.Open())
                        source.CopyTo(target);
                }
            }
        }

        private static string BuildConfig(ConversionOptions options, string script, string output, string version, IEnumerable<string> names, bool hasFiles)
        {
            string product = string.IsNullOrWhiteSpace(options.ProductName) ? Path.GetFileNameWithoutExtension(output) : options.ProductName.Trim();
            string description = string.IsNullOrWhiteSpace(options.Description) ? product : options.Description.Trim();
            var code = new StringBuilder();
            code.AppendLine("[assembly: System.Runtime.Versioning.TargetFramework(\".NETFramework,Version=v4.7.2\")]");
            code.AppendLine("[assembly: System.Reflection.AssemblyVersion(" + Literal(version) + ")]");
            code.AppendLine("[assembly: System.Reflection.AssemblyFileVersion(" + Literal(version) + ")]");
            code.AppendLine("[assembly: System.Reflection.AssemblyInformationalVersion(" + Literal(string.IsNullOrWhiteSpace(options.Version) ? "1.0" : options.Version.Trim()) + ")]");
            code.AppendLine("[assembly: System.Reflection.AssemblyTitle(" + Literal(description) + ")]");
            code.AppendLine("[assembly: System.Reflection.AssemblyProduct(" + Literal(product) + ")]");
            code.AppendLine("[assembly: System.Reflection.AssemblyCompany(" + Literal(options.Company) + ")]");
            code.AppendLine("[assembly: System.Reflection.AssemblyCopyright(" + Literal(options.Copyright) + ")]");
            code.AppendLine("internal static class Config {");
            code.AppendLine("  internal static readonly bool Hidden = " + (options.Hidden ? "true;" : "false;"));
            code.AppendLine("  internal static readonly bool KeepOpen = " + (options.KeepOpen && !options.Hidden ? "true;" : "false;"));
            code.AppendLine("  internal static readonly bool HasFiles = " + (hasFiles ? "true;" : "false;"));
            code.AppendLine("  internal static readonly string ScriptExtension = " + Literal(Path.GetExtension(script).ToLowerInvariant()) + ";");
            code.AppendLine("  internal static readonly string[] Names = new string[] { " + string.Join(", ", names.Select(Literal)) + " };");
            code.AppendLine("}");
            return code.ToString();
        }

        // Every character is written as an escape, so no text the user types can become code.
        private static string Literal(string value)
        {
            return "\"" + string.Concat((value ?? "").Trim().Select(c => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture))) + "\"";
        }

        private static void Compile(string work, bool hidden, bool icon)
        {
            string compiler = Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "csc.exe");
            if (!File.Exists(compiler)) throw new ConversionException("The C# compiler that comes with Windows was not found at " + compiler + ".");
            var start = new ProcessStartInfo
            {
                FileName = compiler,
                Arguments = "/noconfig /nologo /utf8output /target:" + (hidden ? "winexe" : "exe") +
                    " /platform:anycpu /optimize+ /debug- /out:output.exe /win32manifest:app.manifest" + (icon ? " /win32icon:app.ico" : "") +
                    " /resource:payload.zip,payload /reference:System.dll /reference:System.Core.dll /reference:System.IO.Compression.dll Runner.cs Config.cs",
                WorkingDirectory = work,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using (Process process = Process.Start(start))
            {
                string messages = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0) throw new ConversionException("Windows could not build the exe. " + messages.Trim());
            }
        }

        private static void SaveOutput(string built, string output, bool overwrite)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output));
                File.Copy(built, output, overwrite);
            }
            catch (UnauthorizedAccessException)
            {
                throw new ConversionException("Cannot write to " + output + ". Close the exe if it is running, or choose another folder.");
            }
            catch (IOException error)
            {
                throw new ConversionException("Cannot save " + output + ". " + error.Message);
            }
        }

        private static string ReadResource(string name)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            using (var reader = new StreamReader(stream, Encoding.UTF8))
                return reader.ReadToEnd();
        }
    }
}
