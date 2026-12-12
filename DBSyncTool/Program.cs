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
            return Cli.CliRunner.Run(args);

        // To customize application configuration such as set high DPI settings or default font,
        // see https://aka.ms/applicationconfiguration.
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
        return 0;
    }
}
