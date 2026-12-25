// This file is compiled into every converted exe, together with a generated Config class.
// It unpacks the script to a private temporary folder, runs it with cmd.exe, and cleans up.
using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;

internal static class Runner
{
    private const string FolderPrefix = "b2e-";
    private const string MarkerName = ".lock";
    private static readonly object Gate = new object();
    private static string runFolder;
    private static FileStream marker;
    private static FileStream scriptLock;
    private static Process child;
    private static bool ownsConsole;
    private static NativeMethods.ConsoleHandler consoleHandler;

    private static int Main()
    {
        ownsConsole = !Config.Hidden && NativeMethods.GetConsoleProcessList(new uint[2], 2) == 1;
        int exitCode;
        try
        {
            ProcessStartInfo start = Prepare();
            if (!Config.Hidden)
            {
                // cmd.exe shares this console and handles Ctrl+C itself. This process stays alive to clean up.
                consoleHandler = OnConsoleEvent;
                NativeMethods.SetConsoleCtrlHandler(consoleHandler, true);
            }
            child = Process.Start(start);
            if (start.RedirectStandardInput) SendInput(child);
            child.WaitForExit();
            exitCode = child.ExitCode;
        }
        catch (Exception error)
        {
            Cleanup();
            ReportFailure(error.Message);
            return 1;
        }
        Cleanup();
        if (Config.KeepOpen && ownsConsole)
            WaitForKey();
        return exitCode;
    }

    private static ProcessStartInfo Prepare()
    {
        string exe = Assembly.GetExecutingAssembly().Location;
        bool elevated;
        using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);

        // An elevated process must not sweep a folder where other users can plant links.
        if (!elevated)
            RemoveAbandonedFolders();

        runFolder = CreateRunFolder(elevated);
        marker = new FileStream(Path.Combine(runFolder, MarkerName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        string script = Path.Combine(runFolder, Path.GetFileNameWithoutExtension(exe) + Config.ScriptExtension);
        string unpacked = Path.Combine(runFolder, "files") + "\\";
        Unpack(script, unpacked);
        // Holding the file open stops other programs from changing the script while it runs.
        scriptLock = new FileStream(script, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        SetVariables(exe, script, unpacked);
        return new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Arguments = "/d /s /c \"\"%BATEXE_SCRIPT%\" " + EscapeArguments(RawArguments()) + "\"",
            UseShellExecute = false,
            CreateNoWindow = Config.Hidden,
            // A windowless program does not hand its output on by itself. Redirecting one stream makes .NET
            // pass the other two through, so "tool.exe > log.txt" works for a hidden script too.
            RedirectStandardInput = Config.Hidden && (IsRedirected(-11) || IsRedirected(-12))
        };
    }

    private static bool IsRedirected(int standardHandle)
    {
        const uint disk = 1, pipe = 3;
        uint type = NativeMethods.GetFileType(NativeMethods.GetStdHandle(standardHandle));
        return type == disk || type == pipe;
    }

    private static void SendInput(Process target)
    {
        if (!IsRedirected(-10))
        {
            target.StandardInput.Close();
            return;
        }
        var copy = new Thread(delegate()
        {
            try
            {
                using (Stream source = Console.OpenStandardInput())
                using (Stream input = target.StandardInput.BaseStream)
                {
                    var buffer = new byte[4096];
                    int count;
                    while ((count = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        input.Write(buffer, 0, count);
                        input.Flush();
                    }
                }
            }
            catch (IOException) { } // The script ended without reading everything.
        });
        copy.IsBackground = true;
        copy.Start();
    }

    private static string CreateRunFolder(bool elevated)
    {
        string name = FolderPrefix + Guid.NewGuid().ToString("N");
        if (!elevated)
            return Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), name)).FullName;

        // The user's own temp folder is writable by programs without administrator rights,
        // so an elevated script runs from a folder that only administrators can change.
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        const InheritanceFlags inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        security.SetOwner(administrators);
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));
        string windowsTemp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Temp");
        return Directory.CreateDirectory(Path.Combine(windowsTemp, name), security).FullName;
    }

    private static void Unpack(string script, string unpacked)
    {
        using (Stream payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload"))
        using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string target = entry.FullName == "script"
                    ? script
                    : Path.Combine(unpacked, entry.FullName.Substring("files/".Length).Replace('/', '\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                using (Stream source = entry.Open())
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    source.CopyTo(output);
                File.SetLastWriteTimeUtc(target, entry.LastWriteTime.UtcDateTime);
            }
        }
    }

    private static void SetVariables(string exe, string script, string unpacked)
    {
        Environment.SetEnvironmentVariable("BATEXE_PATH", exe);
        Environment.SetEnvironmentVariable("BATEXE_DIR", FolderOf(exe));
        Environment.SetEnvironmentVariable("BATEXE_UNPACKED", unpacked);
        Environment.SetEnvironmentVariable("BATEXE_SCRIPT", script);
        Environment.SetEnvironmentVariable("BATEXE_PERCENT", "%");
        // The converter lists the other forms of %~0 that this script uses, such as NX or SDP.
        foreach (string name in Config.Names)
        {
            string letters = name;
            string path = exe;
            if (letters[0] == 'U')
            {
                path = unpacked;
                letters = letters.Substring(1);
            }
            if (letters[0] == 'S')
            {
                path = ShortPath(path);
                letters = letters.Substring(1);
            }
            string folder = FolderOf(path);
            var value = new StringBuilder();
            if (letters.IndexOf('D') >= 0) value.Append(folder.Substring(0, 2));
            if (letters.IndexOf('P') >= 0) value.Append(folder.Substring(2));
            if (letters.IndexOf('N') >= 0) value.Append(Path.GetFileNameWithoutExtension(path));
            if (letters.IndexOf('X') >= 0) value.Append(Path.GetExtension(path));
            Environment.SetEnvironmentVariable("BATEXE_" + name, value.ToString());
        }
    }

    private static string FolderOf(string path)
    {
        return Path.GetDirectoryName(path).TrimEnd('\\') + "\\";
    }

    private static string ShortPath(string path)
    {
        var buffer = new StringBuilder(1024);
        uint length = NativeMethods.GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : path;
    }

    // Everything after the program name, exactly as the caller typed it.
    private static string RawArguments()
    {
        string line = Environment.CommandLine;
        int end;
        if (line.StartsWith("\"", StringComparison.Ordinal))
        {
            end = line.IndexOf('"', 1);
            end = end < 0 ? line.Length : end + 1;
        }
        else
        {
            end = line.IndexOfAny(new[] { ' ', '\t' });
            if (end < 0) end = line.Length;
        }
        return line.Substring(end).Trim();
    }

    // cmd.exe reads the line once more, so characters it would act on are protected first.
    private static string EscapeArguments(string raw)
    {
        var text = new StringBuilder();
        bool quoted = false;
        foreach (char c in raw)
        {
            if (c == '"') quoted = !quoted;
            if (c == '\r' || c == '\n')
                text.Append(' ');
            else if (c == '%')
                text.Append("%BATEXE_PERCENT%");
            else if (!quoted && "&|<>^".IndexOf(c) >= 0)
                text.Append('^').Append(c);
            else
                text.Append(c);
        }
        return text.ToString();
    }

    private static bool OnConsoleEvent(uint signal)
    {
        const uint ctrlC = 0, ctrlBreak = 1;
        if (signal == ctrlC || signal == ctrlBreak)
            return true;
        // The window is closing. Windows allows a few seconds before it ends this process.
        try
        {
            if (child != null) child.WaitForExit(3000);
        }
        catch (InvalidOperationException) { }
        Cleanup();
        return true;
    }

    private static void Cleanup()
    {
        lock (Gate)
        {
            if (runFolder == null) return;
            string folder = runFolder;
            runFolder = null;
            if (scriptLock != null) scriptLock.Dispose();
            // A program started from the included files may outlive the script. A later run removes its folder.
            bool inUse = Config.HasFiles && IsInUse(folder);
            if (marker != null) marker.Dispose();
            if (!inUse) DeleteFolder(folder);
        }
    }

    private static void RemoveAbandonedFolders()
    {
        try
        {
            foreach (string folder in Directory.GetDirectories(Path.GetTempPath(), FolderPrefix + "*"))
            {
                try
                {
                    // A running exe keeps its marker open, so only folders left by a killed run can be opened here.
                    using (new FileStream(Path.Combine(folder, MarkerName), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if (!IsInUse(folder)) DeleteFolder(folder);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool IsInUse(string folder)
    {
        string prefix = folder.TrimEnd('\\') + "\\";
        foreach (Process process in Process.GetProcesses())
        {
            using (process)
            {
                IntPtr handle = NativeMethods.OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, process.Id);
                if (handle == IntPtr.Zero) continue;
                try
                {
                    var path = new StringBuilder(2048);
                    uint length = (uint)path.Capacity;
                    if (NativeMethods.QueryFullProcessImageNameW(handle, 0, path, ref length) &&
                        path.ToString().StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
                finally { NativeMethods.CloseHandle(handle); }
            }
        }
        return false;
    }

    private static void DeleteFolder(string folder)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                ClearReadOnly(folder);
                Directory.Delete(folder, true);
                return;
            }
            catch (DirectoryNotFoundException) { return; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Thread.Sleep(150); // A virus scanner can hold a new file for a moment.
        }
    }

    private static void ClearReadOnly(string folder)
    {
        foreach (string file in Directory.GetFiles(folder))
            if ((File.GetAttributes(file) & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(file, FileAttributes.Normal);
        foreach (string child in Directory.GetDirectories(folder))
            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0) // Never follow a link out of the folder.
                ClearReadOnly(child);
    }

    private static void ReportFailure(string message)
    {
        string text = "This program could not start. " + message;
        if (Config.Hidden)
        {
            NativeMethods.MessageBoxW(IntPtr.Zero, text, Path.GetFileName(Assembly.GetExecutingAssembly().Location), 0x10 /* MB_ICONERROR */);
            return;
        }
        Console.Error.WriteLine(text);
        if (ownsConsole) WaitForKey();
    }

    private static void WaitForKey()
    {
        try
        {
            Console.WriteLine();
            Console.Write("Press any key to close this window . . . ");
            Console.ReadKey(true);
        }
        catch (InvalidOperationException) { } // Input is redirected, so no one is at the keyboard.
        catch (IOException) { }
    }

    private static class NativeMethods
    {
        internal delegate bool ConsoleHandler(uint signal);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetConsoleCtrlHandler(ConsoleHandler handler, [MarshalAs(UnmanagedType.Bool)] bool add);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint GetConsoleProcessList([Out] uint[] processes, uint count);
        [DllImport("kernel32.dll")]
        internal static extern IntPtr GetStdHandle(int standardHandle);
        [DllImport("kernel32.dll")]
        internal static extern uint GetFileType(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        internal static extern uint GetShortPathNameW(string path, StringBuilder shortPath, uint length);
        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder path, ref uint length);
        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
    }
}
