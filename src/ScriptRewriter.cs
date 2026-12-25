using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace BatToExe
{
    // A batch file finds itself through %0 and forms such as %~dp0. Inside an exe the script runs from a
    // temporary folder, so those would point to the wrong place. This class points them back to the exe.
    // Text is handled as Latin-1, one character per byte, so any code page survives unchanged.
    internal sealed class ScriptRewriter
    {
        private static readonly Regex ReadsItself = new Regex(
            @"\b(findstr|find|more|certutil|expand|extrac32|get-content|gc|cscript|wscript|mshta|tar|del|erase)\b" +
            @"|\btype\s+[""%']|readall(text|lines|bytes)|\bfor\s+/f\s+""[^""]*usebackq|<\s*""?%~",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex RestartsItself = new Regex(
            @"\brunas\b|start-process|shellexecute|\bschtasks\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        // "call" runs the script again in the same cmd.exe, so variables it sets have to carry over.
        private static readonly Regex CallBefore = new Regex(
            @"\bcall\s+""?(%~dp0[.\\]*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex StartsAnother = new Regex(
            @"\bstart\b|\bcmd(\.exe)?""?\s+/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex OwnFileName = new Regex(
            @"\G(\.?\\)*%~(nx|xn)0", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly HashSet<string> files;
        private readonly HashSet<string> folders;
        private readonly bool unpackedIsScriptFolder;
        private readonly SortedSet<string> names = new SortedSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> usedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        internal ScriptRewriter(IEnumerable<string> includedFiles, bool unpackedIsScriptFolder)
        {
            files = new HashSet<string>(includedFiles, StringComparer.OrdinalIgnoreCase);
            folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
                for (int slash = file.LastIndexOf('\\'); slash > 0; slash = file.LastIndexOf('\\', slash - 1))
                    folders.Add(file.Substring(0, slash));
            this.unpackedIsScriptFolder = unpackedIsScriptFolder;
        }

        // Extra variables the runner has to set, without the BATEXE_ prefix.
        internal IEnumerable<string> Names { get { return names; } }
        internal ICollection<string> UsedFiles { get { return usedFiles; } }
        internal int FolderReferences { get; private set; }
        internal int UnpackedReferences { get; private set; }
        internal int ExeReferences { get; private set; }
        internal List<int> SelfReadLines { get; private set; }
        internal List<int> AttributeLines { get; private set; }

        internal string Rewrite(string script)
        {
            SelfReadLines = new List<int>();
            AttributeLines = new List<int>();
            string[] lines = script.Split(new[] { "\r\n" }, StringSplitOptions.None);
            var output = new StringBuilder(script.Length + 256);
            for (int first = 0; first < lines.Length;)
            {
                int last = first;
                while (last < lines.Length - 1 && lines[last].EndsWith("^", StringComparison.Ordinal)) last++;
                string command = string.Join(" ", lines, first, last - first + 1);
                bool readsItself = ReadsItself.IsMatch(command) && !RestartsItself.IsMatch(command);
                for (; first <= last; first++)
                {
                    if (first > 0) output.Append("\r\n");
                    RewriteLine(lines[first], first + 1, readsItself, output);
                }
            }
            return output.ToString();
        }

        // Follows the order in which cmd.exe itself reads percent signs.
        private void RewriteLine(string line, int number, bool readsItself, StringBuilder output)
        {
            int position = 0;
            while (position < line.Length)
            {
                int percent = line.IndexOf('%', position);
                if (percent < 0 || percent == line.Length - 1)
                {
                    output.Append(line, position, line.Length - position);
                    return;
                }
                output.Append(line, position, percent - position);
                char next = line[percent + 1];
                int end;
                if (next == '%' || next == '*' || (next >= '1' && next <= '9'))
                    end = percent + 2;
                else if (next == '0')
                {
                    end = percent + 2;
                    if (KeepsOwnFile(line, percent, readsItself, number))
                        output.Append("%0");
                    else
                    {
                        ExeReferences++;
                        output.Append("\"%BATEXE_PATH%\"");
                    }
                    position = end;
                    continue;
                }
                else if (next == '~')
                {
                    end = percent + 2;
                    while (end < line.Length && "fdpnxsatz".IndexOf(char.ToLowerInvariant(line[end])) >= 0) end++;
                    if (end < line.Length && line[end] == '0')
                    {
                        string letters = line.Substring(percent + 2, end - percent - 2).ToLowerInvariant();
                        end++;
                        output.Append(Replace(letters, line, percent, end, number, readsItself));
                        position = end;
                        continue;
                    }
                    end = end < line.Length && char.IsDigit(line[end]) ? end + 1 : percent + 1;
                }
                else
                {
                    int close = line.IndexOf('%', percent + 1);
                    end = close < 0 ? line.Length : close + 1;
                }
                output.Append(line, percent, end - percent);
                position = end;
            }
        }

        private string Replace(string letters, string line, int start, int end, int number, bool readsItself)
        {
            string original = line.Substring(start, end - start);
            if (letters.IndexOfAny(new[] { 'a', 't', 'z' }) >= 0)
            {
                AttributeLines.Add(number);
                return original;
            }
            bool all = letters.IndexOf('f') >= 0 || letters.Trim('s').Length == 0;
            string name = (letters.IndexOf('s') >= 0 ? "S" : "") +
                string.Concat("dpnx".Where(c => all || letters.IndexOf(c) >= 0)).ToUpperInvariant();

            if (name == "N") return original; // The unpacked script has the same base name as the exe.

            bool ownFile = name.EndsWith("NX", StringComparison.Ordinal);
            if (ownFile && KeepsOwnFile(line, start, readsItself, number)) return original;
            if (ownFile || name.IndexOf('N') >= 0 || name.IndexOf('X') >= 0)
            {
                ExeReferences++;
                return Variable(name);
            }

            // Only a folder is left: %~dp0, %~d0, %~p0 or a short form of one.
            if ((readsItself || CallsItself(line, start)) && name.EndsWith("DP", StringComparison.Ordinal) && OwnFileName.IsMatch(line, end)) return original;
            if (unpackedIsScriptFolder || (name.EndsWith("DP", StringComparison.Ordinal) && PointsToIncludedFile(line, start, end)))
            {
                UnpackedReferences++;
                return name == "DP" ? "%BATEXE_UNPACKED%" : Variable("U" + name);
            }
            FolderReferences++;
            return Variable(name);
        }

        private static bool CallsItself(string line, int start)
        {
            string before = line.Substring(0, start);
            return CallBefore.IsMatch(before) && !StartsAnother.IsMatch(before);
        }

        private bool KeepsOwnFile(string line, int start, bool readsItself, int number)
        {
            if (CallsItself(line, start)) return true;
            if (readsItself && !SelfReadLines.Contains(number)) SelfReadLines.Add(number);
            return readsItself;
        }

        private string Variable(string name)
        {
            if (name == "DP") return "%BATEXE_DIR%";
            if (name == "DPNX") return "%BATEXE_PATH%";
            names.Add(name);
            return "%BATEXE_" + name + "%";
        }

        // Decides whether the text after %~dp0 names something that was packed into the exe.
        private bool PointsToIncludedFile(string line, int start, int end)
        {
            if (files.Count == 0) return false;
            string rest = line.Substring(end).Replace('/', '\\').TrimStart('\\');
            string file = LongestMatch(files, rest);
            if (file != null)
            {
                usedFiles.Add(file);
                return true;
            }
            string folder = LongestMatch(folders, rest);
            if (folder == null) return false;
            bool quoted = line.Take(start).Count(c => c == '"') % 2 == 1;
            string inside = rest.Substring(folder.Length);
            int stop = inside.IndexOfAny(quoted ? new[] { '"', '\'' } : new[] { '"', ' ', '\t', '&', '|', '<', '>', ')', ',', ';' });
            if (stop >= 0) inside = inside.Substring(0, stop);
            // A fixed name that was not included belongs beside the exe. A wildcard or variable can only be meant for the packed folder.
            bool matches = inside.Trim('\\').Length == 0 || inside.IndexOfAny(new[] { '*', '?', '%', '!' }) >= 0;
            if (matches)
                foreach (string included in files.Where(f => f.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase)))
                    usedFiles.Add(included);
            return matches;
        }

        private static string LongestMatch(IEnumerable<string> paths, string text)
        {
            return paths
                .Where(p => text.StartsWith(p, StringComparison.OrdinalIgnoreCase) &&
                    (text.Length == p.Length || "\\\"' \t&|<>(),;=^".IndexOf(text[p.Length]) >= 0))
                .OrderByDescending(p => p.Length)
                .FirstOrDefault();
        }
    }
}
