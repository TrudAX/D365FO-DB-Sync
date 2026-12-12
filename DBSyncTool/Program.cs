namespace DBSyncTool;

static class Program
{
    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static int Main(string[] args)
    {
        // Any argument switches to the command-line mode: one command, no window, no prompts
        // (see Cli/CliHelp.cs). Without arguments the window opens as always.
        if (args.Length > 0)
            return Cli.CliRunner.Run(args, InitializeUi);

        InitializeUi();
        Application.Run(new MainForm());
        return 0;
    }

    /// <summary>
    /// To customize application configuration such as set high DPI settings or default font,
    /// see https://aka.ms/applicationconfiguration.
    /// (The only call site: the source generator creates ApplicationConfiguration next to it.)
    /// </summary>
    static void InitializeUi() => ApplicationConfiguration.Initialize();
}
