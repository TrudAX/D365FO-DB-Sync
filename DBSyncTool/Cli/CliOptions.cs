namespace DBSyncTool.Cli
{
    public enum CliCommand
    {
        Help,
        Version,
        ListConfigs,
        Discover,
        Run,
        GetSql,
        RebuildIndexes,
        ClearSaved,
        UiSnapshot
    }

    /// <summary>Process exit codes of the command-line mode (see <see cref="CliHelp"/>).</summary>
    public static class ExitCodes
    {
        public const int Success = 0;            // everything asked for was done
        public const int TablesFailed = 1;       // the run finished, but tables failed or were not processed
        public const int Usage = 2;              // bad arguments or an invalid configuration
        public const int Blocked = 3;            // indexes left disabled by an earlier load - run rebuild-indexes
        public const int Error = 4;              // the operation itself failed (connection, SQL error, ...)
        public const int PostActionFailed = 5;   // the copy succeeded, a post-transfer action failed
        public const int Cancelled = 130;        // stopped by Ctrl+C or the stop file
    }

    public sealed class CliUsageException : Exception
    {
        public CliUsageException(string message) : base(message) { }
    }

    /// <summary>
    /// Arguments of the command-line mode. Pure parsing, no I/O, so it can be tested alone.
    /// </summary>
    public sealed class CliOptions
    {
        public CliCommand Command { get; private set; } = CliCommand.Help;

        /// <summary>Configuration name, as shown in the Config dropdown (file Config\NAME.json).</summary>
        public string ConfigName { get; private set; } = string.Empty;

        /// <summary>--tables: replaces "Tables to Copy" for this run only (never saved).</summary>
        public List<string> Tables { get; } = new();

        /// <summary>--failed-from: result.json of an earlier run; only its unfinished tables are processed.</summary>
        public string? FailedFrom { get; private set; }

        /// <summary>--out: folder for run.log, result.json, progress.json and the stop file.</summary>
        public string? OutputDir { get; private set; }

        /// <summary>--retry-failed: automatic re-runs of Process Tables while tables are failed.</summary>
        public int RetryFailed { get; private set; }

        /// <summary>--max-failures: tables that may fail before the run stops itself (default 1: the first failure stops it).</summary>
        public int MaxFailures { get; private set; } = 1;

        /// <summary>--post-actions: run the configured post-transfer actions after a fully successful run.</summary>
        public bool PostActions { get; private set; }

        /// <summary>--no-save: saved values (timestamps, MaxRecIds) are not written back to the configuration file.</summary>
        public bool NoSave { get; private set; }

        /// <summary>--workers: overrides Parallel Workers for this run only.</summary>
        public int? Workers { get; private set; }

        /// <summary>clear-saved --all</summary>
        public bool All { get; private set; }

        /// <summary>--quiet: nothing on the console (the log file is still written).</summary>
        public bool Quiet { get; private set; }

        public static CliOptions Parse(string[] args)
        {
            var options = new CliOptions();
            if (args.Length == 0)
                return options;

            options.Command = ParseCommand(args[0]);

            for (int i = 1; i < args.Length; i++)
            {
                string arg = args[i];
                string Next()
                {
                    if (i + 1 >= args.Length)
                        throw new CliUsageException($"Option {arg} needs a value.");
                    return args[++i];
                }

                switch (arg.ToLowerInvariant())
                {
                    case "--config":
                    case "-c":
                        options.ConfigName = Next().Trim();
                        break;

                    case "--tables":
                    case "-t":
                        foreach (var name in Next().Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string trimmed = name.Trim();
                            if (trimmed.Length > 0)
                                options.Tables.Add(trimmed);
                        }
                        break;

                    case "--failed-from":
                        options.FailedFrom = Next().Trim();
                        break;

                    case "--out":
                    case "-o":
                        options.OutputDir = Next().Trim();
                        break;

                    case "--retry-failed":
                        options.RetryFailed = ParseInt(arg, Next(), 0, 20);
                        break;

                    case "--max-failures":
                        options.MaxFailures = ParseInt(arg, Next(), 1, 100000);
                        break;

                    case "--workers":
                        options.Workers = ParseInt(arg, Next(), 1, 50);
                        break;

                    case "--post-actions":
                        options.PostActions = true;
                        break;

                    case "--no-save":
                        options.NoSave = true;
                        break;

                    case "--all":
                        options.All = true;
                        break;

                    case "--quiet":
                    case "-q":
                        options.Quiet = true;
                        break;

                    case "--help":
                    case "-h":
                    case "/?":
                        options.Command = CliCommand.Help;
                        break;

                    default:
                        throw new CliUsageException($"Unknown option: {arg}");
                }
            }

            options.Validate();
            return options;
        }

        private static CliCommand ParseCommand(string text)
        {
            switch (text.ToLowerInvariant())
            {
                case "help":
                case "--help":
                case "-h":
                case "/?":
                    return CliCommand.Help;
                case "version":
                case "--version":
                    return CliCommand.Version;
                case "list-configs":
                    return CliCommand.ListConfigs;
                case "discover":
                    return CliCommand.Discover;
                case "run":
                    return CliCommand.Run;
                case "get-sql":
                    return CliCommand.GetSql;
                case "rebuild-indexes":
                    return CliCommand.RebuildIndexes;
                case "clear-saved":
                    return CliCommand.ClearSaved;
                case "ui-snapshot":
                    return CliCommand.UiSnapshot;
                default:
                    throw new CliUsageException($"Unknown command: {text}");
            }
        }

        private static int ParseInt(string option, string value, int min, int max)
        {
            if (!int.TryParse(value, out int result) || result < min || result > max)
                throw new CliUsageException($"Option {option} needs a number from {min} to {max} (got '{value}').");
            return result;
        }

        private void Validate()
        {
            bool needsConfig = Command is CliCommand.Discover or CliCommand.Run or CliCommand.GetSql
                or CliCommand.RebuildIndexes or CliCommand.ClearSaved;
            if (needsConfig && string.IsNullOrWhiteSpace(ConfigName))
                throw new CliUsageException($"Command '{CommandText(Command)}' needs --config <name>.");

            if (Command == CliCommand.ClearSaved)
            {
                if (All == (Tables.Count > 0))
                    throw new CliUsageException("clear-saved needs either --tables <A,B,...> or --all.");
            }
            else if (All)
            {
                throw new CliUsageException("--all is only valid with clear-saved.");
            }

            if (Tables.Count > 0 && FailedFrom != null)
                throw new CliUsageException("Use either --tables or --failed-from, not both.");

            if (Command != CliCommand.Run)
            {
                if (PostActions) throw new CliUsageException("--post-actions is only valid with run.");
                if (RetryFailed > 0) throw new CliUsageException("--retry-failed is only valid with run.");
                if (FailedFrom != null) throw new CliUsageException("--failed-from is only valid with run.");
                if (MaxFailures != 1) throw new CliUsageException("--max-failures is only valid with run.");
            }
        }

        public static string CommandText(CliCommand command) => command switch
        {
            CliCommand.ListConfigs => "list-configs",
            CliCommand.Discover => "discover",
            CliCommand.Run => "run",
            CliCommand.GetSql => "get-sql",
            CliCommand.RebuildIndexes => "rebuild-indexes",
            CliCommand.ClearSaved => "clear-saved",
            CliCommand.UiSnapshot => "ui-snapshot",
            CliCommand.Version => "version",
            _ => "help"
        };
    }
}
