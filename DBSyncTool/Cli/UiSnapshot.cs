using System.Drawing.Imaging;

namespace DBSyncTool.Cli
{
    /// <summary>
    /// ui-snapshot: renders the main window, one PNG per tab, without putting it on screen.
    /// Lets a script or an AI agent check a layout change (overlapping or cut-off controls)
    /// with nobody at the desktop. The window opens the last used configuration, as usual;
    /// nothing is executed and nothing is saved.
    /// Must run on the STA main thread, like the window itself.
    /// </summary>
    internal static class UiSnapshot
    {
        public static int Run(CliOptions options, Action initializeUi)
        {
            string outputDir = !string.IsNullOrWhiteSpace(options.OutputDir)
                ? Path.GetFullPath(options.OutputDir)
                : Path.Combine(AppContext.BaseDirectory, "Logs", $"ui_{DateTime.Now:yyyyMMdd_HHmmss}");
            Directory.CreateDirectory(outputDir);

            initializeUi();
            using var form = new MainForm
            {
                StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000),   // off every monitor
                ShowInTaskbar = false
            };
            form.Show();
            Application.DoEvents();

            var files = new List<string>();
            var tabs = FindTabControl(form);
            if (tabs == null)
            {
                files.Add(Capture(form, Path.Combine(outputDir, "window.png")));
            }
            else
            {
                for (int i = 0; i < tabs.TabPages.Count; i++)
                {
                    tabs.SelectedIndex = i;
                    Application.DoEvents();
                    string name = string.Concat(tabs.TabPages[i].Text.Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_'));
                    files.Add(Capture(form, Path.Combine(outputDir, $"{i + 1}_{name}.png")));
                }
            }

            form.Close();

            if (!options.Quiet)
            {
                foreach (string file in files)
                {
                    try { Console.Out.WriteLine(file); } catch { /* no console attached */ }
                }
            }
            return ExitCodes.Success;
        }

        private static string Capture(Form form, string path)
        {
            using var bitmap = new Bitmap(form.Width, form.Height);
            form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
            bitmap.Save(path, ImageFormat.Png);
            return path;
        }

        private static TabControl? FindTabControl(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                if (child is TabControl tabs)
                    return tabs;
                var nested = FindTabControl(child);
                if (nested != null)
                    return nested;
            }
            return null;
        }
    }
}
