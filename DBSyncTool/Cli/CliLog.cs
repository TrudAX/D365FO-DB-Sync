using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace DBSyncTool.Cli
{
    /// <summary>
    /// Log of a command-line run: every line goes to run.log, to the console (unless quiet) and
    /// is kept in memory so the lines of a failed table can be added to result.json.
    /// Thread-safe - the copy workers log concurrently.
    /// </summary>
    public sealed class CliLog : IDisposable
    {
        private readonly object _sync = new();
        private readonly StreamWriter? _writer;
        private readonly bool _console;
        private readonly List<string> _lines = new();

        public string? FilePath { get; }

        public CliLog(string? filePath, bool console)
        {
            FilePath = filePath;
            _console = console;
            if (filePath != null)
            {
                _writer = new StreamWriter(filePath, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
                {
                    AutoFlush = true
                };
            }
        }

        /// <summary>A log line with a time prefix, like the window's log.</summary>
        public void Write(string message) => Emit($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}");

        /// <summary>A line without prefix (PowerShell script output).</summary>
        public void WriteRaw(string message) => Emit(message);

        private void Emit(string line)
        {
            lock (_sync)
            {
                _lines.Add(line);
                try { _writer?.WriteLine(line); } catch { /* a full disk must not stop the copy */ }
                if (_console)
                {
                    try { Console.Out.WriteLine(line); } catch { /* no console attached */ }
                }
            }
        }

        /// <summary>
        /// The last <paramref name="max"/> log lines that mention the table as a whole word
        /// (CUSTTABLE does not match CUSTTABLEHIST).
        /// </summary>
        public List<string> LinesFor(string tableName, int max)
        {
            var regex = new Regex($@"(?<![A-Za-z0-9_]){Regex.Escape(tableName)}(?![A-Za-z0-9_])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            lock (_sync)
            {
                var matches = _lines.Where(l => regex.IsMatch(l)).ToList();
                return matches.Count <= max ? matches : matches.GetRange(matches.Count - max, max);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                try { _writer?.Dispose(); } catch { }
            }
        }
    }

    /// <summary>
    /// DBSyncTool.exe is a windowed program: started from a console it has no standard output
    /// unless the caller redirects it. Attaching to the parent's console makes the log visible
    /// there. `dotnet DBSyncTool.dll` and redirected output already have valid handles.
    /// </summary>
    internal static class ConsoleAttach
    {
        private const int StdOutputHandle = -11;
        private const int AttachParentProcess = -1;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GetStdHandle(int nStdHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(int dwProcessId);

        public static void TryAttach()
        {
            try
            {
                IntPtr handle = GetStdHandle(StdOutputHandle);
                if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                    AttachConsole(AttachParentProcess);
            }
            catch
            {
                // No console is not an error: run.log has everything
            }

            try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        }
    }
}
