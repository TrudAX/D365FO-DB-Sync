namespace DBSyncTool
{
    partial class MainForm
    {
        private System.ComponentModel.IContainer components = null;

        protected override void Dispose(bool disposing)
        {
            if (disposing && (components != null))
            {
                components.Dispose();
            }
            base.Dispose(disposing);
        }

        /// <summary>
        /// Copy strategy help. Used as the tooltip of the "Per-Table Strategy (?)" label
        /// and as the content of the window that opens when the label is clicked.
        /// </summary>
        internal const string StrategyHelpText =
                "Simplified Strategy Syntax (one per line):\n\n" +
                "RecId Strategy:\n" +
                "  TABLENAME               Use default record count\n" +
                "  TABLENAME|5000          Top 5000 records by RecId DESC\n" +
                "  TABLENAME|10m           Top 10 million records by RecId DESC\n\n" +
                "SQL Strategy (custom query):\n" +
                "  TABLENAME|sql:SELECT * FROM TABLENAME WHERE DATAAREAID='1000'\n" +
                "  TABLENAME|5000|sql:SELECT * FROM TABLENAME WHERE POSTED=1\n\n" +
                "SQL Placeholders:\n" +
                "  *                     Replaced with actual field list\n" +
                "  @recordCount          Replaced with record count (default or specified)\n" +
                "  @sysRowVersionFilter  Replaced with SysRowVersion >= threshold AND RecId >= minRecId\n" +
                "                        (Required for SQL strategies to use INCREMENTAL optimization)\n\n" +
                "Flags:\n" +
                "  -truncate      Force TRUNCATE instead of delta comparison\n" +
                "  -notruncate    Ignore the 'Force truncate mode' checkbox for this table\n" +
                "                 (table keeps the normal mode; cannot be combined with -truncate)\n\n" +
                "Examples:\n" +
                "  CUSTTABLE\n" +
                "  SALESLINE|10000\n" +
                "  ECORESATTRIBUTEVALUE|10m\n" +
                "  INVENTTRANS|sql:SELECT * FROM INVENTTRANS WHERE DATAAREAID='USMF'\n" +
                "  CUSTTRANS|5000|sql:SELECT TOP (@recordCount) * FROM CUSTTRANS WHERE BLOCKED=0\n" +
                "  VENDTABLE|5000 -truncate\n" +
                "  INVENTTRANS|50000 -notruncate\n\n" +
                "Examples with optimization:\n" +
                "  INVENTDIM|50000|sql:SELECT * FROM INVENTDIM WHERE DATAAREAID='1000' AND @sysRowVersionFilter ORDER BY RecId DESC";

        #region Windows Form Designer generated code

        private void InitializeComponent()
        {
            // Menu
            menuStrip = new MenuStrip();
            fileToolStripMenuItem = new ToolStripMenuItem();
            saveToolStripMenuItem = new ToolStripMenuItem();
            saveAsToolStripMenuItem = new ToolStripMenuItem();
            loadToolStripMenuItem = new ToolStripMenuItem();
            openConfigFolderToolStripMenuItem = new ToolStripMenuItem();
            toolStripSeparator1 = new ToolStripSeparator();
            exitToolStripMenuItem = new ToolStripMenuItem();
            helpToolStripMenuItem = new ToolStripMenuItem();
            checkForUpdatesToolStripMenuItem = new ToolStripMenuItem();
            toolStripSeparator2 = new ToolStripSeparator();
            aboutToolStripMenuItem = new ToolStripMenuItem();

            // Top configuration panel
            lblConfig = new Label();
            cmbConfig = new ComboBox();

            // TabControl
            tabControl = new TabControl();
            tabTables = new TabPage();
            tabConnection = new TabPage();
            tabSystem = new TabPage();
            tabSavedRowValues = new TabPage();
            tabPostTransfer = new TabPage();

            // System tab controls
            lblSystemTablesHelp = new Label();
            chkCopySystemTables = new CheckBox();
            lblSystemTables = new Label();
            txtSystemTables = new TextBox();
            btnInitSystemTables = new Button();
            chkCopySystemTables2 = new CheckBox();
            lblSystemTables2 = new Label();
            txtSystemTables2 = new TextBox();
            btnInitSystemTables2 = new Button();
            chkCopySystemTables3 = new CheckBox();
            lblSystemTables3 = new Label();
            txtSystemTables3 = new TextBox();
            btnInitSystemTables3 = new Button();

            // Tables tab controls - 4 columns
            grpCol1 = new GroupBox();
            lblTablesToInclude = new Label();
            txtTablesToInclude = new TextBox();

            grpCol2 = new GroupBox();
            lblTablesToExclude = new Label();
            txtTablesToExclude = new TextBox();

            grpCol3 = new GroupBox();
            lblStrategyOverrides = new Label();
            btnSortStrategies = new Button();
            btnClearSavedForStrategy = new Button();
            txtStrategyOverrides = new TextBox();

            grpCol4 = new GroupBox();
            lblDefaultRecordCount = new Label();
            nudDefaultRecordCount = new NumericUpDown();
            chkTruncateAll = new CheckBox();
            chkAutoRetryFailed = new CheckBox();
            chkExecutePostTransferActions = new CheckBox();
            lblFieldsToExclude = new Label();
            txtFieldsToExclude = new TextBox();

            // Connection tab controls
            lblAlias = new Label();
            txtAlias = new TextBox();

            lblTier2 = new Label();
            lblTier2ServerDb = new Label();
            txtTier2ServerDb = new TextBox();
            btnParseTier2ConnString = new Button();
            lblTier2Username = new Label();
            txtTier2Username = new TextBox();
            lblTier2Password = new Label();
            txtTier2Password = new TextBox();
            lblTier2ConnTimeout = new Label();
            nudTier2ConnTimeout = new NumericUpDown();
            lblTier2CmdTimeout = new Label();
            nudTier2CmdTimeout = new NumericUpDown();

            lblAxDb = new Label();
            lblAxDbServerDb = new Label();
            txtAxDbServerDb = new TextBox();
            lblAxDbUsername = new Label();
            txtAxDbUsername = new TextBox();
            lblAxDbPassword = new Label();
            txtAxDbPassword = new TextBox();
            lblAxDbCmdTimeout = new Label();
            nudAxDbCmdTimeout = new NumericUpDown();

            lblExecution = new Label();
            lblParallelWorkers = new Label();
            nudParallelWorkers = new NumericUpDown();
            lblDisableIndexes = new Label();
            nudDisableIndexesThreshold = new NumericUpDown();
            lblDisableIndexesSuffix = new Label();
            btnRebuildIndexes = new Button();

            lblSystemExcludedTables = new Label();
            txtSystemExcludedTables = new TextBox();
            btnInitSystemExcludedTables = new Button();
            lnkMsDocumentation = new LinkLabel();
            chkShowExcludedTables = new CheckBox();

            // Optimization settings
            lblOptimization = new Label();
            lblTruncateThreshold = new Label();
            nudTruncateThreshold = new NumericUpDown();
            lblTier2Timestamps = new Label();
            txtTier2Timestamps = new TextBox();
            lblAxDBTimestamps = new Label();
            txtAxDBTimestamps = new TextBox();
            btnClearTimestamps = new Button();
            lblMaxTransferredRecIds = new Label();
            txtMaxTransferredRecIds = new TextBox();

            // Post-Transfer SQL controls
            lblPostTransferSql = new Label();
            lblPostTransferSqlHelp = new Label();
            txtPostTransferSql = new TextBox();
            chkExecutePostTransferAuto = new CheckBox();
            btnExecutePostTransfer = new Button();
            btnInitPostTransferSql = new Button();

            // Backup Database controls
            lblBackupDatabase = new Label();
            txtBackupDatabaseHelp = new TextBox();
            txtBackupPath = new TextBox();
            chkBackupDatabaseEnabled = new CheckBox();
            btnExecuteBackup = new Button();
            txtLastBackupPath = new TextBox();

            // PowerShell Script controls
            lblPowerShellScript = new Label();
            lblPowerShellHelp = new Label();
            txtPowerShellScriptPath = new TextBox();
            btnBrowsePowerShell = new Button();
            btnPowerShellHelp = new Button();
            chkPowerShellAutoExecute = new CheckBox();
            btnExecutePowerShell = new Button();

            // Action buttons
            btnPrepareTableList = new Button();
            btnProcessTables = new Button();
            btnRetryFailed = new Button();
            btnProcessSelected = new Button();
            btnRunAll = new Button();
            btnStop = new Button();
            btnCopyToClipboard = new Button();

            // Status
            lblStatus = new Label();

            // Data grid
            dgvTables = new DataGridView();

            // Summary label
            lblSummary = new Label();

            // Log panel
            grpLog = new GroupBox();
            txtLog = new TextBox();
            btnClearLog = new Button();
            btnCopyTier2Timestamps = new Button();
            btnCopyAxDBTimestamps = new Button();
            btnCopyMaxRecIds = new Button();

            tabControl.SuspendLayout();
            tabTables.SuspendLayout();
            tabConnection.SuspendLayout();
            tabSystem.SuspendLayout();
            tabSavedRowValues.SuspendLayout();
            tabPostTransfer.SuspendLayout();
            grpCol1.SuspendLayout();
            grpCol2.SuspendLayout();
            grpCol3.SuspendLayout();
            grpCol4.SuspendLayout();
            ((System.ComponentModel.ISupportInitialize)nudDefaultRecordCount).BeginInit();
            ((System.ComponentModel.ISupportInitialize)nudTier2ConnTimeout).BeginInit();
            ((System.ComponentModel.ISupportInitialize)nudTier2CmdTimeout).BeginInit();
            ((System.ComponentModel.ISupportInitialize)nudAxDbCmdTimeout).BeginInit();
            ((System.ComponentModel.ISupportInitialize)nudParallelWorkers).BeginInit();
            ((System.ComponentModel.ISupportInitialize)nudDisableIndexesThreshold).BeginInit();
            ((System.ComponentModel.ISupportInitialize)nudTruncateThreshold).BeginInit();
            ((System.ComponentModel.ISupportInitialize)dgvTables).BeginInit();
            grpLog.SuspendLayout();
            menuStrip.SuspendLayout();
            SuspendLayout();

            // MenuStrip
            menuStrip.Items.AddRange(new ToolStripItem[] { fileToolStripMenuItem, helpToolStripMenuItem });
            menuStrip.Location = new Point(0, 0);
            menuStrip.Name = "menuStrip";
            menuStrip.Size = new Size(1421, 24);
            menuStrip.TabIndex = 0;
            menuStrip.Text = "menuStrip";

            // File Menu
            fileToolStripMenuItem.DropDownItems.AddRange(new ToolStripItem[] {
                saveToolStripMenuItem,
                saveAsToolStripMenuItem,
                loadToolStripMenuItem,
                openConfigFolderToolStripMenuItem,
                toolStripSeparator1,
                exitToolStripMenuItem
            });
            fileToolStripMenuItem.Name = "fileToolStripMenuItem";
            fileToolStripMenuItem.Size = new Size(37, 20);
            fileToolStripMenuItem.Text = "&File";

            saveToolStripMenuItem.Name = "saveToolStripMenuItem";
            saveToolStripMenuItem.ShortcutKeys = Keys.Control | Keys.S;
            saveToolStripMenuItem.Size = new Size(180, 22);
            saveToolStripMenuItem.Text = "&Save";
            saveToolStripMenuItem.Click += BtnSave_Click;

            saveAsToolStripMenuItem.Name = "saveAsToolStripMenuItem";
            saveAsToolStripMenuItem.Size = new Size(180, 22);
            saveAsToolStripMenuItem.Text = "Save &As...";
            saveAsToolStripMenuItem.Click += BtnSaveAs_Click;

            loadToolStripMenuItem.Name = "loadToolStripMenuItem";
            loadToolStripMenuItem.ShortcutKeys = Keys.Control | Keys.O;
            loadToolStripMenuItem.Size = new Size(180, 22);
            loadToolStripMenuItem.Text = "&Load...";
            loadToolStripMenuItem.Click += BtnLoad_Click;

            openConfigFolderToolStripMenuItem.Name = "openConfigFolderToolStripMenuItem";
            openConfigFolderToolStripMenuItem.Size = new Size(180, 22);
            openConfigFolderToolStripMenuItem.Text = "Open Config &Folder";
            openConfigFolderToolStripMenuItem.Click += OpenConfigFolderToolStripMenuItem_Click;

            toolStripSeparator1.Name = "toolStripSeparator1";
            toolStripSeparator1.Size = new Size(177, 6);

            exitToolStripMenuItem.Name = "exitToolStripMenuItem";
            exitToolStripMenuItem.Size = new Size(180, 22);
            exitToolStripMenuItem.Text = "E&xit";
            exitToolStripMenuItem.Click += ExitToolStripMenuItem_Click;

            // Help Menu
            helpToolStripMenuItem.DropDownItems.AddRange(new ToolStripItem[] {
                checkForUpdatesToolStripMenuItem,
                toolStripSeparator2,
                aboutToolStripMenuItem
            });
            helpToolStripMenuItem.Name = "helpToolStripMenuItem";
            helpToolStripMenuItem.Size = new Size(44, 20);
            helpToolStripMenuItem.Text = "&Help";

            checkForUpdatesToolStripMenuItem.Name = "checkForUpdatesToolStripMenuItem";
            checkForUpdatesToolStripMenuItem.Size = new Size(180, 22);
            checkForUpdatesToolStripMenuItem.Text = "Check for &Updates...";
            checkForUpdatesToolStripMenuItem.Click += CheckForUpdatesToolStripMenuItem_Click;

            toolStripSeparator2.Name = "toolStripSeparator2";
            toolStripSeparator2.Size = new Size(177, 6);

            aboutToolStripMenuItem.Name = "aboutToolStripMenuItem";
            aboutToolStripMenuItem.Size = new Size(180, 22);
            aboutToolStripMenuItem.Text = "&About...";
            aboutToolStripMenuItem.Click += AboutToolStripMenuItem_Click;

            // Configuration Panel (Top, outside tabs)
            lblConfig.AutoSize = true;
            lblConfig.Location = new Point(12, 32);
            lblConfig.Name = "lblConfig";
            lblConfig.Size = new Size(50, 15);
            lblConfig.Text = "Config:";

            cmbConfig.DropDownStyle = ComboBoxStyle.DropDownList;
            cmbConfig.FormattingEnabled = true;
            cmbConfig.Location = new Point(68, 29);
            cmbConfig.Name = "cmbConfig";
            cmbConfig.Size = new Size(250, 23);
            cmbConfig.SelectedIndexChanged += CmbConfig_SelectedIndexChanged;

            // TabControl (fills form below config)
            tabControl.Controls.Add(tabTables);
            tabControl.Controls.Add(tabConnection);
            tabControl.Controls.Add(tabSystem);
            tabControl.Controls.Add(tabSavedRowValues);
            tabControl.Controls.Add(tabPostTransfer);
            tabControl.Location = new Point(0, 60);
            tabControl.Name = "tabControl";
            tabControl.SelectedIndex = 0;
            tabControl.Size = new Size(1421, 832);
            tabControl.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            // Tables Tab - includes all controls except Config
            tabTables.Controls.Add(grpCol1);
            tabTables.Controls.Add(grpCol2);
            tabTables.Controls.Add(grpCol3);
            tabTables.Controls.Add(grpCol4);
            tabTables.Controls.Add(btnPrepareTableList);
            tabTables.Controls.Add(btnProcessTables);
            tabTables.Controls.Add(btnRetryFailed);
            tabTables.Controls.Add(btnProcessSelected);
            tabTables.Controls.Add(btnRunAll);
            tabTables.Controls.Add(btnStop);
            tabTables.Controls.Add(btnCopyToClipboard);
            tabTables.Controls.Add(lblStatus);
            tabTables.Controls.Add(dgvTables);
            tabTables.Controls.Add(lblSummary);
            tabTables.Controls.Add(grpLog);
            tabTables.Location = new Point(4, 24);
            tabTables.Name = "tabTables";
            tabTables.Padding = new Padding(3);
            tabTables.Size = new Size(1413, 804);
            tabTables.Text = "Tables";
            tabTables.UseVisualStyleBackColor = true;

            // Column 1: Tables to Copy
            grpCol1.Controls.Add(lblTablesToInclude);
            grpCol1.Controls.Add(txtTablesToInclude);
            grpCol1.Location = new Point(10, 10);
            grpCol1.Name = "grpCol1";
            grpCol1.Size = new Size(335, 200);
            grpCol1.Text = "Tables to Copy";

            lblTablesToInclude.AutoSize = true;
            lblTablesToInclude.Location = new Point(10, 25);
            lblTablesToInclude.Text = "Patterns (one per line):";

            txtTablesToInclude.Location = new Point(10, 45);
            txtTablesToInclude.Multiline = true;
            txtTablesToInclude.Name = "txtTablesToInclude";
            txtTablesToInclude.ScrollBars = ScrollBars.Both;
            txtTablesToInclude.WordWrap = false;
            txtTablesToInclude.Size = new Size(315, 145);

            // Column 2: Tables to Exclude
            grpCol2.Controls.Add(lblTablesToExclude);
            grpCol2.Controls.Add(txtTablesToExclude);
            grpCol2.Location = new Point(355, 10);
            grpCol2.Name = "grpCol2";
            grpCol2.Size = new Size(335, 200);
            grpCol2.Text = "Tables to Exclude";

            lblTablesToExclude.AutoSize = true;
            lblTablesToExclude.Location = new Point(10, 25);
            lblTablesToExclude.Text = "Patterns (one per line):";

            txtTablesToExclude.Location = new Point(10, 45);
            txtTablesToExclude.Multiline = true;
            txtTablesToExclude.Name = "txtTablesToExclude";
            txtTablesToExclude.ScrollBars = ScrollBars.Both;
            txtTablesToExclude.WordWrap = false;
            txtTablesToExclude.Size = new Size(315, 145);

            // Column 3: Copy strategy
            grpCol3.Controls.Add(lblStrategyOverrides);
            grpCol3.Controls.Add(btnSortStrategies);
            grpCol3.Controls.Add(btnClearSavedForStrategy);
            grpCol3.Controls.Add(txtStrategyOverrides);
            grpCol3.Location = new Point(700, 10);
            grpCol3.Name = "grpCol3";
            grpCol3.Size = new Size(335, 200);
            grpCol3.Text = "Copy strategy";

            lblStrategyOverrides.AutoSize = true;
            lblStrategyOverrides.Location = new Point(10, 25);
            lblStrategyOverrides.Text = "Per-Table Strategy (?)";
            ToolTip tooltip = new ToolTip();
            tooltip.SetToolTip(lblStrategyOverrides,
                StrategyHelpText + "\n\nClick for a resizable window you can scroll and copy from.");
            lblStrategyOverrides.Cursor = Cursors.Hand;
            lblStrategyOverrides.Click += LblStrategyOverrides_Click;

            btnSortStrategies.Text = "Sort";
            btnSortStrategies.Location = new Point(150, 21);
            btnSortStrategies.Size = new Size(45, 21);
            btnSortStrategies.Name = "btnSortStrategies";
            tooltip.SetToolTip(btnSortStrategies, "Sort strategies alphabetically by table name and save config");
            btnSortStrategies.Click += BtnSortStrategies_Click;

            btnClearSavedForStrategy.Text = "Clear Saved";
            btnClearSavedForStrategy.Location = new Point(200, 21);
            btnClearSavedForStrategy.Size = new Size(85, 21);
            btnClearSavedForStrategy.Name = "btnClearSavedForStrategy";
            tooltip.SetToolTip(btnClearSavedForStrategy,
                "Clear saved values (timestamps + MaxRecId) for the tables in the selected strategy lines.\n" +
                "Select one or more lines below (or place the cursor on a line), then click.\n" +
                "Those tables are re-compared in full on the next run instead of using the saved values.");
            btnClearSavedForStrategy.Click += BtnClearSavedForStrategy_Click;

            txtStrategyOverrides.Location = new Point(10, 45);
            txtStrategyOverrides.Multiline = true;
            txtStrategyOverrides.Name = "txtStrategyOverrides";
            txtStrategyOverrides.ScrollBars = ScrollBars.Both;
            txtStrategyOverrides.WordWrap = false;
            txtStrategyOverrides.Size = new Size(315, 145);

            // Column 4: Default Records
            grpCol4.Controls.Add(lblDefaultRecordCount);
            grpCol4.Controls.Add(nudDefaultRecordCount);
            grpCol4.Controls.Add(chkTruncateAll);
            grpCol4.Controls.Add(chkAutoRetryFailed);
            grpCol4.Controls.Add(chkExecutePostTransferActions);
            grpCol4.Location = new Point(1045, 10);
            grpCol4.Name = "grpCol4";
            grpCol4.Size = new Size(335, 150);
            grpCol4.Text = "Other Settings";

            lblDefaultRecordCount.AutoSize = true;
            lblDefaultRecordCount.Location = new Point(10, 25);
            lblDefaultRecordCount.Text = "Records to copy:";

            nudDefaultRecordCount.Location = new Point(140, 23);
            // High enough to copy whole tables (largest D365FO tables exceed 10M rows); TOP (n) accepts any int
            nudDefaultRecordCount.Maximum = 2000000000;
            nudDefaultRecordCount.Minimum = 1;
            nudDefaultRecordCount.Name = "nudDefaultRecordCount";
            nudDefaultRecordCount.Size = new Size(100, 23);
            nudDefaultRecordCount.Value = 10000;
            nudDefaultRecordCount.Leave += NudDefaultRecordCount_Leave;

            chkTruncateAll.AutoSize = true;
            chkTruncateAll.Location = new Point(10, 55);
            chkTruncateAll.Name = "chkTruncateAll";
            chkTruncateAll.Text = "Force truncate mode";
            ToolTip truncateTooltip = new ToolTip();
            truncateTooltip.SetToolTip(chkTruncateAll, "When checked, truncates all target tables before inserting data. Use this for the first run of this tool or when Source database was restored");

            chkAutoRetryFailed.AutoSize = true;
            chkAutoRetryFailed.Location = new Point(10, 80);
            chkAutoRetryFailed.Name = "chkAutoRetryFailed";
            chkAutoRetryFailed.Text = "Auto retry failed";
            chkAutoRetryFailed.Checked = false;
            ToolTip autoRetryTooltip = new ToolTip();
            autoRetryTooltip.SetToolTip(chkAutoRetryFailed,
                "When checked and Process Tables / Run All / Retry Failed ends with failed tables\n" +
                "(incl. tables cancelled by the auto-stop on first failure), Process Tables is re-run\n" +
                "automatically: failed and not-yet-started tables are processed with the current settings,\n" +
                "already inserted tables are not copied again.\n" +
                $"At most {MaxAutoRetries} automatic retries; stops early when a retry makes no progress.\n" +
                "Not used after Stop, Discover Tables or Process Selected.");

            chkExecutePostTransferActions.AutoSize = true;
            chkExecutePostTransferActions.Location = new Point(10, 105);
            chkExecutePostTransferActions.Name = "chkExecutePostTransferActions";
            chkExecutePostTransferActions.Text = "Execute Post-Transfer Actions";
            chkExecutePostTransferActions.Checked = false;
            ToolTip postTransferActionsTooltip = new ToolTip();
            postTransferActionsTooltip.SetToolTip(chkExecutePostTransferActions, "When checked, executes post-transfer actions (SQL scripts, backup, PowerShell script) after successful table processing");

            lblFieldsToExclude.AutoSize = true;
            lblFieldsToExclude.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblFieldsToExclude.Location = new Point(430, 225);
            lblFieldsToExclude.Text = "Fields to Exclude";

            txtFieldsToExclude.Location = new Point(430, 250);
            txtFieldsToExclude.Multiline = true;
            txtFieldsToExclude.Name = "txtFieldsToExclude";
            txtFieldsToExclude.ScrollBars = ScrollBars.Both;
            txtFieldsToExclude.WordWrap = false;
            txtFieldsToExclude.Size = new Size(400, 260);
            txtFieldsToExclude.Font = new Font("Consolas", 9F);

            // Connection Tab
            tabConnection.Controls.Add(lblAlias);
            tabConnection.Controls.Add(txtAlias);
            tabConnection.Controls.Add(lblTier2);
            tabConnection.Controls.Add(lblTier2ServerDb);
            tabConnection.Controls.Add(txtTier2ServerDb);
            tabConnection.Controls.Add(btnParseTier2ConnString);
            tabConnection.Controls.Add(lblTier2Username);
            tabConnection.Controls.Add(txtTier2Username);
            tabConnection.Controls.Add(lblTier2Password);
            tabConnection.Controls.Add(txtTier2Password);
            tabConnection.Controls.Add(lblTier2ConnTimeout);
            tabConnection.Controls.Add(nudTier2ConnTimeout);
            tabConnection.Controls.Add(lblTier2CmdTimeout);
            tabConnection.Controls.Add(nudTier2CmdTimeout);
            tabConnection.Controls.Add(lblAxDb);
            tabConnection.Controls.Add(lblAxDbServerDb);
            tabConnection.Controls.Add(txtAxDbServerDb);
            tabConnection.Controls.Add(lblAxDbUsername);
            tabConnection.Controls.Add(txtAxDbUsername);
            tabConnection.Controls.Add(lblAxDbPassword);
            tabConnection.Controls.Add(txtAxDbPassword);
            tabConnection.Controls.Add(lblAxDbCmdTimeout);
            tabConnection.Controls.Add(nudAxDbCmdTimeout);
            tabConnection.Controls.Add(lblExecution);
            tabConnection.Controls.Add(lblParallelWorkers);
            tabConnection.Controls.Add(nudParallelWorkers);
            tabConnection.Controls.Add(lblDisableIndexes);
            tabConnection.Controls.Add(nudDisableIndexesThreshold);
            tabConnection.Controls.Add(lblDisableIndexesSuffix);
            tabConnection.Controls.Add(btnRebuildIndexes);
            tabConnection.Controls.Add(lblSystemExcludedTables);
            tabConnection.Controls.Add(txtSystemExcludedTables);
            tabConnection.Controls.Add(btnInitSystemExcludedTables);
            tabConnection.Controls.Add(lnkMsDocumentation);
            tabConnection.Controls.Add(chkShowExcludedTables);
            tabConnection.Controls.Add(lblFieldsToExclude);
            tabConnection.Controls.Add(txtFieldsToExclude);
            // Optimization controls moved to SavedRowValues tab
            // Post-Transfer controls moved to Post-Transfer tab
            tabConnection.Location = new Point(4, 24);
            tabConnection.Name = "tabConnection";
            tabConnection.Padding = new Padding(3);
            tabConnection.Size = new Size(1413, 804);
            tabConnection.Text = "Connection";
            tabConnection.UseVisualStyleBackColor = true;

            // Alias
            lblAlias.AutoSize = true;
            lblAlias.Location = new Point(10, 15);
            lblAlias.Text = "Alias:";

            txtAlias.Location = new Point(160, 12);
            txtAlias.MaxLength = 30;
            txtAlias.Name = "txtAlias";
            txtAlias.Size = new Size(300, 23);
            txtAlias.TextChanged += TxtAlias_TextChanged;

            // Tier2 Settings
            lblTier2.AutoSize = true;
            lblTier2.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblTier2.Location = new Point(10, 45);
            lblTier2.Text = "Tier2 Settings";

            lblTier2ServerDb.AutoSize = true;
            lblTier2ServerDb.Location = new Point(10, 70);
            lblTier2ServerDb.Text = "Server\\Database:";

            txtTier2ServerDb.Location = new Point(160, 67);
            txtTier2ServerDb.Name = "txtTier2ServerDb";
            txtTier2ServerDb.Size = new Size(750, 23);

            // Parse Connection String button (paste icon)
            btnParseTier2ConnString.Location = new Point(160, 45);
            btnParseTier2ConnString.Name = "btnParseTier2ConnString";
            btnParseTier2ConnString.Size = new Size(30, 23);
            btnParseTier2ConnString.Text = "<<";
            btnParseTier2ConnString.UseVisualStyleBackColor = true;
            btnParseTier2ConnString.Click += BtnParseTier2ConnString_Click;
            ToolTip parseTier2Tooltip = new ToolTip();
            parseTier2Tooltip.SetToolTip(btnParseTier2ConnString, "Paste connection string");

            lblTier2Username.AutoSize = true;
            lblTier2Username.Location = new Point(10, 100);
            lblTier2Username.Text = "Username:";

            txtTier2Username.Location = new Point(160, 97);
            txtTier2Username.Name = "txtTier2Username";
            txtTier2Username.Size = new Size(300, 23);

            lblTier2Password.AutoSize = true;
            lblTier2Password.Location = new Point(10, 130);
            lblTier2Password.Text = "Password:";

            txtTier2Password.Location = new Point(160, 127);
            txtTier2Password.Name = "txtTier2Password";
            txtTier2Password.PasswordChar = '*';
            txtTier2Password.Size = new Size(300, 23);

            lblTier2ConnTimeout.AutoSize = true;
            lblTier2ConnTimeout.Location = new Point(480, 100);
            lblTier2ConnTimeout.Text = "Connection Timeout (s):";

            nudTier2ConnTimeout.Location = new Point(630, 98);
            nudTier2ConnTimeout.Maximum = 300;
            nudTier2ConnTimeout.Minimum = 1;
            nudTier2ConnTimeout.Name = "nudTier2ConnTimeout";
            nudTier2ConnTimeout.Size = new Size(80, 23);
            nudTier2ConnTimeout.Value = 3;

            lblTier2CmdTimeout.AutoSize = true;
            lblTier2CmdTimeout.Location = new Point(480, 130);
            lblTier2CmdTimeout.Text = "Command Timeout (s):";

            nudTier2CmdTimeout.Location = new Point(630, 128);
            nudTier2CmdTimeout.Maximum = 3600;
            nudTier2CmdTimeout.Minimum = 0;
            nudTier2CmdTimeout.Name = "nudTier2CmdTimeout";
            nudTier2CmdTimeout.Size = new Size(80, 23);
            nudTier2CmdTimeout.Value = 600;

            // AxDB Settings
            lblAxDb.AutoSize = true;
            lblAxDb.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblAxDb.Location = new Point(930, 15);
            lblAxDb.Text = "AxDB Settings";

            lblAxDbServerDb.AutoSize = true;
            lblAxDbServerDb.Location = new Point(930, 40);
            lblAxDbServerDb.Text = "Server\\Database:";

            txtAxDbServerDb.Location = new Point(1080, 37);
            txtAxDbServerDb.Name = "txtAxDbServerDb";
            txtAxDbServerDb.Size = new Size(180, 23);

            lblAxDbUsername.AutoSize = true;
            lblAxDbUsername.Location = new Point(930, 70);
            lblAxDbUsername.Text = "Username:";

            txtAxDbUsername.Location = new Point(1080, 67);
            txtAxDbUsername.Name = "txtAxDbUsername";
            txtAxDbUsername.Size = new Size(180, 23);

            lblAxDbPassword.AutoSize = true;
            lblAxDbPassword.Location = new Point(930, 100);
            lblAxDbPassword.Text = "Password:";

            txtAxDbPassword.Location = new Point(1080, 97);
            txtAxDbPassword.Name = "txtAxDbPassword";
            txtAxDbPassword.PasswordChar = '*';
            txtAxDbPassword.Size = new Size(180, 23);

            lblAxDbCmdTimeout.AutoSize = true;
            lblAxDbCmdTimeout.Location = new Point(930, 130);
            lblAxDbCmdTimeout.Text = "Command Timeout (s):";

            nudAxDbCmdTimeout.Location = new Point(1080, 128);
            nudAxDbCmdTimeout.Maximum = 3600;
            nudAxDbCmdTimeout.Minimum = 0;
            nudAxDbCmdTimeout.Name = "nudAxDbCmdTimeout";
            nudAxDbCmdTimeout.Size = new Size(80, 23);
            nudAxDbCmdTimeout.Value = 0;

            // Execution Settings
            lblExecution.AutoSize = true;
            lblExecution.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblExecution.Location = new Point(10, 165);
            lblExecution.Text = "Execution Settings";

            lblParallelWorkers.AutoSize = true;
            lblParallelWorkers.Location = new Point(10, 190);
            lblParallelWorkers.Text = "Parallel Workers:";

            nudParallelWorkers.Location = new Point(150, 188);
            nudParallelWorkers.Maximum = 50;
            nudParallelWorkers.Minimum = 1;
            nudParallelWorkers.Name = "nudParallelWorkers";
            nudParallelWorkers.Size = new Size(80, 23);
            nudParallelWorkers.Value = 10;

            lblDisableIndexes.AutoSize = true;
            lblDisableIndexes.Location = new Point(300, 190);
            lblDisableIndexes.Text = "Disable indexes over:";

            nudDisableIndexesThreshold.Location = new Point(440, 188);
            nudDisableIndexesThreshold.Maximum = 1000000000;
            nudDisableIndexesThreshold.Minimum = 0;
            nudDisableIndexesThreshold.Increment = 10000;
            nudDisableIndexesThreshold.ThousandsSeparator = true;
            nudDisableIndexesThreshold.Name = "nudDisableIndexesThreshold";
            nudDisableIndexesThreshold.Size = new Size(100, 23);
            nudDisableIndexesThreshold.Value = 50000;

            lblDisableIndexesSuffix.AutoSize = true;
            lblDisableIndexesSuffix.Location = new Point(548, 190);
            lblDisableIndexesSuffix.Text = "records (0 = off)";

            ToolTip indexTooltip = new ToolTip();
            indexTooltip.AutoPopDelay = 30000;
            string indexHelp =
                "TRUNCATE-mode copies only: when a table gets at least this many rows,\n" +
                "its nonclustered indexes are disabled before the bulk insert and rebuilt\n" +
                "straight after. The clustered index is never touched.\n\n" +
                "Measured on DIRPARTYLOCATION (2.5M rows, 5 nonclustered indexes):\n" +
                "  insert with indexes on   87s\n" +
                "  insert + rebuild         26s\n\n" +
                "0 switches it off. Indexes are rebuilt even when the copy fails; if the\n" +
                "program is killed mid-load they stay disabled, and the next run refuses to\n" +
                "start until Rebuild Indexes has put them back.";
            indexTooltip.SetToolTip(lblDisableIndexes, indexHelp);
            indexTooltip.SetToolTip(nudDisableIndexesThreshold, indexHelp);

            btnRebuildIndexes.Location = new Point(660, 187);
            btnRebuildIndexes.Name = "btnRebuildIndexes";
            btnRebuildIndexes.Size = new Size(120, 25);
            btnRebuildIndexes.Text = "Rebuild Indexes";
            indexTooltip.SetToolTip(btnRebuildIndexes,
                "Scans AxDB for disabled nonclustered indexes and rebuilds them.\n" +
                "Needed after the program was killed while a load was running.");
            btnRebuildIndexes.Click += BtnRebuildIndexes_Click;

            // System Excluded Tables
            lblSystemExcludedTables.AutoSize = true;
            lblSystemExcludedTables.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblSystemExcludedTables.Location = new Point(10, 225);
            lblSystemExcludedTables.Text = "System Excluded Tables";

            txtSystemExcludedTables.Location = new Point(10, 250);
            txtSystemExcludedTables.Multiline = true;
            txtSystemExcludedTables.Name = "txtSystemExcludedTables";
            txtSystemExcludedTables.ScrollBars = ScrollBars.Both;
            txtSystemExcludedTables.WordWrap = false;
            txtSystemExcludedTables.Size = new Size(400, 260);
            txtSystemExcludedTables.Font = new Font("Consolas", 9F);

            btnInitSystemExcludedTables.Location = new Point(200, 220);
            btnInitSystemExcludedTables.Name = "btnInitSystemExcludedTables";
            btnInitSystemExcludedTables.Size = new Size(50, 23);
            btnInitSystemExcludedTables.Text = "Init";
            btnInitSystemExcludedTables.Click += BtnInitSystemExcludedTables_Click;

            lnkMsDocumentation.AutoSize = true;
            lnkMsDocumentation.Location = new Point(260, 223);
            lnkMsDocumentation.Name = "lnkMsDocumentation";
            lnkMsDocumentation.Text = "MS documentation";
            lnkMsDocumentation.LinkClicked += LnkMsDocumentation_LinkClicked;

            chkShowExcludedTables.AutoSize = true;
            chkShowExcludedTables.Location = new Point(10, 515);
            chkShowExcludedTables.Name = "chkShowExcludedTables";
            chkShowExcludedTables.Text = "Display excluded tables in main grid";
            ToolTip showExcludedTooltip = new ToolTip();
            showExcludedTooltip.SetToolTip(chkShowExcludedTables, "When checked, shows tables excluded by filters (with at least 1 record) in the table list with Status=Excluded");

            // System Tab
            tabSystem.Controls.Add(lblSystemTablesHelp);
            tabSystem.Controls.Add(chkCopySystemTables);
            tabSystem.Controls.Add(lblSystemTables);
            tabSystem.Controls.Add(btnInitSystemTables);
            tabSystem.Controls.Add(txtSystemTables);
            tabSystem.Controls.Add(chkCopySystemTables2);
            tabSystem.Controls.Add(lblSystemTables2);
            tabSystem.Controls.Add(btnInitSystemTables2);
            tabSystem.Controls.Add(txtSystemTables2);
            tabSystem.Controls.Add(chkCopySystemTables3);
            tabSystem.Controls.Add(lblSystemTables3);
            tabSystem.Controls.Add(btnInitSystemTables3);
            tabSystem.Controls.Add(txtSystemTables3);
            tabSystem.Location = new Point(4, 24);
            tabSystem.Name = "tabSystem";
            tabSystem.Padding = new Padding(3);
            tabSystem.Size = new Size(1413, 804);
            tabSystem.Text = "System";
            tabSystem.UseVisualStyleBackColor = true;

            // Shared help text across the three lists
            lblSystemTablesHelp.AutoSize = true;
            lblSystemTablesHelp.ForeColor = Color.DimGray;
            lblSystemTablesHelp.Location = new Point(10, 8);
            lblSystemTablesHelp.Name = "lblSystemTablesHelp";
            lblSystemTablesHelp.Text = "One exact table name per line. Each is fully copied (TRUNCATE + insert all rows); copy strategies are ignored. Include/Exclude filters still apply.\r\nTier2 and AxDB must have identical columns or the table is reported as an error. Each list has its own copy toggle; enabled lists are merged and deduplicated.";

            ToolTip systemTablesTooltip = new ToolTip();

            // ----- Column 1 -----
            chkCopySystemTables.AutoSize = true;
            chkCopySystemTables.Location = new Point(10, 45);
            chkCopySystemTables.Name = "chkCopySystemTables";
            chkCopySystemTables.Text = "Copy system tables 1?";
            chkCopySystemTables.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            systemTablesTooltip.SetToolTip(chkCopySystemTables, "When checked, the tables in list 1 are copied during Discover/Process Tables — even if absent from SQLDICTIONARY.");

            lblSystemTables.AutoSize = true;
            lblSystemTables.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblSystemTables.Location = new Point(10, 72);
            lblSystemTables.Name = "lblSystemTables";
            lblSystemTables.Text = "System Tables 1";

            btnInitSystemTables.Location = new Point(130, 68);
            btnInitSystemTables.Name = "btnInitSystemTables";
            btnInitSystemTables.Size = new Size(50, 23);
            btnInitSystemTables.Text = "Init";
            btnInitSystemTables.Click += BtnInitSystemTables_Click;

            txtSystemTables.Location = new Point(10, 98);
            txtSystemTables.Multiline = true;
            txtSystemTables.Name = "txtSystemTables";
            txtSystemTables.ScrollBars = ScrollBars.Both;
            txtSystemTables.WordWrap = false;
            txtSystemTables.Size = new Size(440, 580);
            txtSystemTables.Font = new Font("Consolas", 9F);

            // ----- Column 2 -----
            chkCopySystemTables2.AutoSize = true;
            chkCopySystemTables2.Location = new Point(470, 45);
            chkCopySystemTables2.Name = "chkCopySystemTables2";
            chkCopySystemTables2.Text = "Copy system tables 2?";
            chkCopySystemTables2.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            systemTablesTooltip.SetToolTip(chkCopySystemTables2, "When checked, the tables in list 2 are copied during Discover/Process Tables — even if absent from SQLDICTIONARY.");

            lblSystemTables2.AutoSize = true;
            lblSystemTables2.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblSystemTables2.Location = new Point(470, 72);
            lblSystemTables2.Name = "lblSystemTables2";
            lblSystemTables2.Text = "System Tables 2";

            btnInitSystemTables2.Location = new Point(590, 68);
            btnInitSystemTables2.Name = "btnInitSystemTables2";
            btnInitSystemTables2.Size = new Size(50, 23);
            btnInitSystemTables2.Text = "Init";
            btnInitSystemTables2.Click += BtnInitSystemTables2_Click;

            txtSystemTables2.Location = new Point(470, 98);
            txtSystemTables2.Multiline = true;
            txtSystemTables2.Name = "txtSystemTables2";
            txtSystemTables2.ScrollBars = ScrollBars.Both;
            txtSystemTables2.WordWrap = false;
            txtSystemTables2.Size = new Size(440, 260);
            txtSystemTables2.Font = new Font("Consolas", 9F);

            // ----- List 3 (stacked under list 2) -----
            chkCopySystemTables3.AutoSize = true;
            chkCopySystemTables3.Location = new Point(470, 370);
            chkCopySystemTables3.Name = "chkCopySystemTables3";
            chkCopySystemTables3.Text = "Copy system tables 3?";
            chkCopySystemTables3.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            systemTablesTooltip.SetToolTip(chkCopySystemTables3, "When checked, the tables in list 3 are copied during Discover/Process Tables — even if absent from SQLDICTIONARY.");

            lblSystemTables3.AutoSize = true;
            lblSystemTables3.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblSystemTables3.Location = new Point(470, 397);
            lblSystemTables3.Name = "lblSystemTables3";
            lblSystemTables3.Text = "System Tables 3";

            btnInitSystemTables3.Location = new Point(590, 393);
            btnInitSystemTables3.Name = "btnInitSystemTables3";
            btnInitSystemTables3.Size = new Size(50, 23);
            btnInitSystemTables3.Text = "Init";
            btnInitSystemTables3.Click += BtnInitSystemTables3_Click;

            txtSystemTables3.Location = new Point(470, 423);
            txtSystemTables3.Multiline = true;
            txtSystemTables3.Name = "txtSystemTables3";
            txtSystemTables3.ScrollBars = ScrollBars.Both;
            txtSystemTables3.WordWrap = false;
            txtSystemTables3.Size = new Size(440, 255);
            txtSystemTables3.Font = new Font("Consolas", 9F);

            // SavedRowValues Tab
            tabSavedRowValues.Controls.Add(lblOptimization);
            tabSavedRowValues.Controls.Add(lblTruncateThreshold);
            tabSavedRowValues.Controls.Add(nudTruncateThreshold);
            tabSavedRowValues.Controls.Add(lblTier2Timestamps);
            tabSavedRowValues.Controls.Add(btnCopyTier2Timestamps);
            tabSavedRowValues.Controls.Add(txtTier2Timestamps);
            tabSavedRowValues.Controls.Add(lblAxDBTimestamps);
            tabSavedRowValues.Controls.Add(btnCopyAxDBTimestamps);
            tabSavedRowValues.Controls.Add(txtAxDBTimestamps);
            tabSavedRowValues.Controls.Add(btnClearTimestamps);
            tabSavedRowValues.Controls.Add(lblMaxTransferredRecIds);
            tabSavedRowValues.Controls.Add(btnCopyMaxRecIds);
            tabSavedRowValues.Controls.Add(txtMaxTransferredRecIds);
            tabSavedRowValues.Location = new Point(4, 24);
            tabSavedRowValues.Name = "tabSavedRowValues";
            tabSavedRowValues.Padding = new Padding(3);
            tabSavedRowValues.Size = new Size(1413, 804);
            tabSavedRowValues.Text = "Saved Values";
            tabSavedRowValues.UseVisualStyleBackColor = true;

            // SysRowVersion Optimization
            lblOptimization.AutoSize = true;
            lblOptimization.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblOptimization.Location = new Point(10, 15);
            lblOptimization.Text = "SysRowVersion Optimization";

            lblTruncateThreshold.AutoSize = true;
            lblTruncateThreshold.Location = new Point(10, 45);
            lblTruncateThreshold.Text = "Truncate Threshold %:";

            nudTruncateThreshold.Location = new Point(160, 43);
            nudTruncateThreshold.Maximum = 100;
            nudTruncateThreshold.Minimum = 1;
            nudTruncateThreshold.Name = "nudTruncateThreshold";
            nudTruncateThreshold.Size = new Size(80, 23);
            nudTruncateThreshold.Value = 40;

            lblTier2Timestamps.AutoSize = true;
            lblTier2Timestamps.Location = new Point(10, 80);
            lblTier2Timestamps.Text = "Tier2 Timestamps:";

            btnCopyTier2Timestamps.Location = new Point(140, 76);
            btnCopyTier2Timestamps.Size = new Size(22, 22);
            btnCopyTier2Timestamps.Text = "C";
            btnCopyTier2Timestamps.FlatStyle = FlatStyle.Flat;
            btnCopyTier2Timestamps.Font = new Font("Segoe UI", 7F);
            btnCopyTier2Timestamps.Padding = Padding.Empty;
            btnCopyTier2Timestamps.Tag = txtTier2Timestamps;
            btnCopyTier2Timestamps.Click += BtnCopyTextBox_Click;
            new ToolTip().SetToolTip(btnCopyTier2Timestamps, "Copy to clipboard");

            txtTier2Timestamps.Location = new Point(10, 100);
            txtTier2Timestamps.Multiline = true;
            txtTier2Timestamps.Name = "txtTier2Timestamps";
            txtTier2Timestamps.ScrollBars = ScrollBars.Both;
            txtTier2Timestamps.WordWrap = false;
            txtTier2Timestamps.Size = new Size(450, 280);
            txtTier2Timestamps.Font = new Font("Consolas", 8F);

            lblAxDBTimestamps.AutoSize = true;
            lblAxDBTimestamps.Location = new Point(10, 390);
            lblAxDBTimestamps.Text = "AxDB Timestamps:";

            btnCopyAxDBTimestamps.Location = new Point(140, 386);
            btnCopyAxDBTimestamps.Size = new Size(22, 22);
            btnCopyAxDBTimestamps.Text = "C";
            btnCopyAxDBTimestamps.FlatStyle = FlatStyle.Flat;
            btnCopyAxDBTimestamps.Font = new Font("Segoe UI", 7F);
            btnCopyAxDBTimestamps.Padding = Padding.Empty;
            btnCopyAxDBTimestamps.Tag = txtAxDBTimestamps;
            btnCopyAxDBTimestamps.Click += BtnCopyTextBox_Click;
            new ToolTip().SetToolTip(btnCopyAxDBTimestamps, "Copy to clipboard");

            txtAxDBTimestamps.Location = new Point(10, 410);
            txtAxDBTimestamps.Multiline = true;
            txtAxDBTimestamps.Name = "txtAxDBTimestamps";
            txtAxDBTimestamps.ScrollBars = ScrollBars.Both;
            txtAxDBTimestamps.WordWrap = false;
            txtAxDBTimestamps.Size = new Size(450, 280);
            txtAxDBTimestamps.Font = new Font("Consolas", 8F);

            btnClearTimestamps.Location = new Point(10, 700);
            btnClearTimestamps.Name = "btnClearTimestamps";
            btnClearTimestamps.Size = new Size(100, 30);
            btnClearTimestamps.Text = "Clear All";
            btnClearTimestamps.UseVisualStyleBackColor = true;
            btnClearTimestamps.Click += BtnClearTimestamps_Click;

            // Max Transferred RecIds
            lblMaxTransferredRecIds.AutoSize = true;
            lblMaxTransferredRecIds.Location = new Point(500, 15);
            lblMaxTransferredRecIds.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblMaxTransferredRecIds.Text = "Max Transferred RecIds";

            btnCopyMaxRecIds.Location = new Point(670, 11);
            btnCopyMaxRecIds.Size = new Size(22, 22);
            btnCopyMaxRecIds.Text = "C";
            btnCopyMaxRecIds.FlatStyle = FlatStyle.Flat;
            btnCopyMaxRecIds.Font = new Font("Segoe UI", 7F);
            btnCopyMaxRecIds.Padding = Padding.Empty;
            btnCopyMaxRecIds.Tag = txtMaxTransferredRecIds;
            btnCopyMaxRecIds.Click += BtnCopyTextBox_Click;
            new ToolTip().SetToolTip(btnCopyMaxRecIds, "Copy to clipboard");

            txtMaxTransferredRecIds.Location = new Point(500, 40);
            txtMaxTransferredRecIds.Multiline = true;
            txtMaxTransferredRecIds.Name = "txtMaxTransferredRecIds";
            txtMaxTransferredRecIds.ScrollBars = ScrollBars.Both;
            txtMaxTransferredRecIds.WordWrap = false;
            txtMaxTransferredRecIds.Size = new Size(450, 690);
            txtMaxTransferredRecIds.Font = new Font("Consolas", 8F);

            // Post-Transfer Tab
            tabPostTransfer.Controls.Add(lblPostTransferSql);
            tabPostTransfer.Controls.Add(lblPostTransferSqlHelp);
            tabPostTransfer.Controls.Add(txtPostTransferSql);
            tabPostTransfer.Controls.Add(chkExecutePostTransferAuto);
            tabPostTransfer.Controls.Add(btnExecutePostTransfer);
            tabPostTransfer.Controls.Add(btnInitPostTransferSql);
            tabPostTransfer.Controls.Add(lblBackupDatabase);
            tabPostTransfer.Controls.Add(txtBackupDatabaseHelp);
            tabPostTransfer.Controls.Add(txtBackupPath);
            tabPostTransfer.Controls.Add(chkBackupDatabaseEnabled);
            tabPostTransfer.Controls.Add(btnExecuteBackup);
            tabPostTransfer.Controls.Add(txtLastBackupPath);
            tabPostTransfer.Controls.Add(lblPowerShellScript);
            tabPostTransfer.Controls.Add(lblPowerShellHelp);
            tabPostTransfer.Controls.Add(txtPowerShellScriptPath);
            tabPostTransfer.Controls.Add(btnBrowsePowerShell);
            tabPostTransfer.Controls.Add(btnPowerShellHelp);
            tabPostTransfer.Controls.Add(chkPowerShellAutoExecute);
            tabPostTransfer.Controls.Add(btnExecutePowerShell);
            tabPostTransfer.Location = new Point(4, 24);
            tabPostTransfer.Name = "tabPostTransfer";
            tabPostTransfer.Padding = new Padding(3);
            tabPostTransfer.Size = new Size(1413, 804);
            tabPostTransfer.Text = "Post-Transfer Actions";
            tabPostTransfer.UseVisualStyleBackColor = true;

            // Post-Transfer SQL Scripts
            lblPostTransferSql.AutoSize = true;
            lblPostTransferSql.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblPostTransferSql.Location = new Point(10, 15);
            lblPostTransferSql.Text = "AxDB Post-Transfer SQL Scripts";

            lblPostTransferSqlHelp.AutoSize = true;
            lblPostTransferSqlHelp.ForeColor = Color.Gray;
            lblPostTransferSqlHelp.Location = new Point(10, 40);
            lblPostTransferSqlHelp.Text = "SQL commands (one per line). Lines starting with -- are comments and skipped.";

            txtPostTransferSql.Location = new Point(10, 65);
            txtPostTransferSql.Multiline = true;
            txtPostTransferSql.Name = "txtPostTransferSql";
            txtPostTransferSql.ScrollBars = ScrollBars.Both;
            txtPostTransferSql.WordWrap = false;
            txtPostTransferSql.Size = new Size(700, 273);
            txtPostTransferSql.Font = new Font("Consolas", 9F);

            chkExecutePostTransferAuto.AutoSize = true;
            chkExecutePostTransferAuto.Location = new Point(10, 348);
            chkExecutePostTransferAuto.Name = "chkExecutePostTransferAuto";
            chkExecutePostTransferAuto.Text = "Execute automatically after successful transfer";

            btnExecutePostTransfer.Location = new Point(620, 343);
            btnExecutePostTransfer.Name = "btnExecutePostTransfer";
            btnExecutePostTransfer.Size = new Size(90, 30);
            btnExecutePostTransfer.Text = "Execute";
            btnExecutePostTransfer.UseVisualStyleBackColor = true;
            btnExecutePostTransfer.Click += BtnExecutePostTransfer_Click;

            btnInitPostTransferSql.Location = new Point(250, 12);
            btnInitPostTransferSql.Name = "btnInitPostTransferSql";
            btnInitPostTransferSql.Size = new Size(50, 23);
            btnInitPostTransferSql.Text = "Init";
            btnInitPostTransferSql.Click += BtnInitPostTransferSql_Click;

            // Backup Database Section
            lblBackupDatabase.AutoSize = true;
            lblBackupDatabase.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblBackupDatabase.Location = new Point(10, 400);
            lblBackupDatabase.Text = "AxDB Backup After Transfer";

            // Read-only borderless textbox so the path example can be selected and copied
            txtBackupDatabaseHelp.Location = new Point(10, 425);
            txtBackupDatabaseHelp.Name = "txtBackupDatabaseHelp";
            txtBackupDatabaseHelp.Size = new Size(800, 18);
            txtBackupDatabaseHelp.ForeColor = Color.Gray;
            txtBackupDatabaseHelp.ReadOnly = true;
            txtBackupDatabaseHelp.TabStop = false;
            txtBackupDatabaseHelp.BorderStyle = BorderStyle.None;
            txtBackupDatabaseHelp.BackColor = SystemColors.Control;
            txtBackupDatabaseHelp.Text = "Backup file path. Use [format] for date-time tokens (C# DateTime format), e.g.: J:\\MSSQL_BACKUP\\AxDB_[yyyy_MM_dd_HHmm].bak";

            txtBackupPath.Location = new Point(10, 450);
            txtBackupPath.Name = "txtBackupPath";
            txtBackupPath.Size = new Size(700, 23);
            txtBackupPath.Font = new Font("Consolas", 9F);

            chkBackupDatabaseEnabled.AutoSize = true;
            chkBackupDatabaseEnabled.Location = new Point(10, 483);
            chkBackupDatabaseEnabled.Name = "chkBackupDatabaseEnabled";
            chkBackupDatabaseEnabled.Text = "Execute automatically after successful transfer (and post-transfer scripts)";

            btnExecuteBackup.Location = new Point(620, 478);
            btnExecuteBackup.Name = "btnExecuteBackup";
            btnExecuteBackup.Size = new Size(90, 30);
            btnExecuteBackup.Text = "Execute";
            btnExecuteBackup.UseVisualStyleBackColor = true;
            btnExecuteBackup.Click += BtnExecuteBackup_Click;

            // Last Backup Path (read-only textbox for easy copy)
            txtLastBackupPath.Location = new Point(10, 512);
            txtLastBackupPath.Size = new Size(700, 20);
            txtLastBackupPath.Font = new Font("Consolas", 8F);
            txtLastBackupPath.ForeColor = Color.Gray;
            txtLastBackupPath.ReadOnly = true;
            txtLastBackupPath.BorderStyle = BorderStyle.None;
            txtLastBackupPath.BackColor = SystemColors.Control;
            txtLastBackupPath.Text = "Last backup: (none)";

            // PowerShell Script Section
            lblPowerShellScript.AutoSize = true;
            lblPowerShellScript.Font = new Font("Segoe UI", 9F, FontStyle.Bold);
            lblPowerShellScript.Location = new Point(10, 545);
            lblPowerShellScript.Text = "PowerShell Script After Backup";

            lblPowerShellHelp.AutoSize = true;
            lblPowerShellHelp.ForeColor = Color.Gray;
            lblPowerShellHelp.Location = new Point(10, 570);
            lblPowerShellHelp.Text = "Path to .ps1 script. Receives -BackupFilePath parameter with the resolved backup file path.";

            txtPowerShellScriptPath.Location = new Point(10, 595);
            txtPowerShellScriptPath.Name = "txtPowerShellScriptPath";
            txtPowerShellScriptPath.Size = new Size(580, 23);
            txtPowerShellScriptPath.Font = new Font("Consolas", 9F);

            btnBrowsePowerShell.Location = new Point(595, 595);
            btnBrowsePowerShell.Name = "btnBrowsePowerShell";
            btnBrowsePowerShell.Size = new Size(30, 23);
            btnBrowsePowerShell.Text = "...";
            btnBrowsePowerShell.UseVisualStyleBackColor = true;
            btnBrowsePowerShell.Click += BtnBrowsePowerShell_Click;

            btnPowerShellHelp.Location = new Point(630, 595);
            btnPowerShellHelp.Name = "btnPowerShellHelp";
            btnPowerShellHelp.Size = new Size(20, 23);
            btnPowerShellHelp.Text = "?";
            btnPowerShellHelp.UseVisualStyleBackColor = true;
            btnPowerShellHelp.Click += BtnPowerShellHelp_Click;
            ToolTip psHelpTooltip = new ToolTip();
            psHelpTooltip.SetToolTip(btnPowerShellHelp, "Copy sample script template to clipboard");

            chkPowerShellAutoExecute.AutoSize = true;
            chkPowerShellAutoExecute.Location = new Point(10, 628);
            chkPowerShellAutoExecute.Name = "chkPowerShellAutoExecute";
            chkPowerShellAutoExecute.Text = "Execute automatically after successful backup";

            btnExecutePowerShell.Location = new Point(620, 623);
            btnExecutePowerShell.Name = "btnExecutePowerShell";
            btnExecutePowerShell.Size = new Size(90, 30);
            btnExecutePowerShell.Text = "Execute";
            btnExecutePowerShell.UseVisualStyleBackColor = true;
            btnExecutePowerShell.Click += BtnExecutePowerShell_Click;

            // Action Buttons (in Tables tab)
            btnPrepareTableList.Location = new Point(12, 220);
            btnPrepareTableList.Name = "btnPrepareTableList";
            btnPrepareTableList.Size = new Size(130, 30);
            btnPrepareTableList.Text = "Discover Tables";
            btnPrepareTableList.Click += BtnPrepareTableList_Click;

            btnProcessTables.Location = new Point(152, 220);
            btnProcessTables.Name = "btnProcessTables";
            btnProcessTables.Size = new Size(120, 30);
            btnProcessTables.Text = "Process Tables";
            ToolTip processTablesTooltip = new ToolTip();
            processTablesTooltip.SetToolTip(btnProcessTables,
                "Copies every table that is not yet inserted.\n\n" +
                "Before starting, the current settings are re-applied to the list:\n" +
                "  - already inserted tables are skipped\n" +
                "  - Tables to Exclude / Tables to Copy are re-applied\n" +
                "  - failed tables are retried with the current Copy strategy\n\n" +
                "So after a failure you can fix the strategy (or exclude the table)\n" +
                "and press this button again - no new Discover Tables needed.");
            btnProcessTables.Click += BtnProcessTables_Click;

            btnRetryFailed.Location = new Point(282, 220);
            btnRetryFailed.Name = "btnRetryFailed";
            btnRetryFailed.Size = new Size(100, 30);
            btnRetryFailed.Text = "Retry Failed";
            btnRetryFailed.Click += BtnRetryFailed_Click;

            btnProcessSelected.Location = new Point(392, 220);
            btnProcessSelected.Name = "btnProcessSelected";
            btnProcessSelected.Size = new Size(120, 30);
            btnProcessSelected.Text = "Process Selected";
            btnProcessSelected.Click += BtnProcessSelected_Click;

            btnRunAll.Location = new Point(522, 220);
            btnRunAll.Name = "btnRunAll";
            btnRunAll.Size = new Size(100, 30);
            btnRunAll.Text = "Run All";
            btnRunAll.Click += BtnRunAll_Click;

            btnStop.Location = new Point(632, 220);
            btnStop.Name = "btnStop";
            btnStop.Size = new Size(100, 30);
            btnStop.Text = "Stop";
            btnStop.Enabled = false;
            btnStop.Click += BtnStop_Click;

            btnCopyToClipboard.Location = new Point(742, 220);
            btnCopyToClipboard.Name = "btnCopyToClipboard";
            btnCopyToClipboard.Size = new Size(140, 30);
            btnCopyToClipboard.Text = "Copy to Clipboard";
            btnCopyToClipboard.Click += BtnCopyToClipboard_Click;

            // Status Label (in Tables tab)
            lblStatus.AutoSize = true;
            lblStatus.Location = new Point(12, 260);
            lblStatus.Name = "lblStatus";
            lblStatus.Size = new Size(50, 15);
            lblStatus.Text = "Ready";
            lblStatus.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            // Data Grid (in Tables tab)
            dgvTables.AllowUserToAddRows = false;
            dgvTables.AllowUserToDeleteRows = false;
            dgvTables.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            dgvTables.Location = new Point(12, 285);
            dgvTables.Name = "dgvTables";
            dgvTables.ReadOnly = true;
            dgvTables.RowHeadersVisible = false;
            dgvTables.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            dgvTables.Size = new Size(1360, 300);
            dgvTables.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;
            dgvTables.SelectionChanged += DgvTables_SelectionChanged;

            // Summary Label (in Tables tab)
            lblSummary.AutoSize = true;
            lblSummary.Location = new Point(12, 590);
            lblSummary.Name = "lblSummary";
            lblSummary.Size = new Size(0, 15);
            lblSummary.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;

            // Log Panel (in Tables tab)
            grpLog.Controls.Add(btnClearLog);
            grpLog.Controls.Add(txtLog);
            grpLog.Location = new Point(12, 610);
            grpLog.Name = "grpLog";
            grpLog.Size = new Size(1360, 185);
            grpLog.Text = "Log";
            grpLog.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            // Clear button - small, on the right
            btnClearLog.Location = new Point(1320, 20);
            btnClearLog.Name = "btnClearLog";
            btnClearLog.Size = new Size(30, 25);
            btnClearLog.Text = "×";
            btnClearLog.Font = new Font("Segoe UI", 12F, FontStyle.Bold);
            btnClearLog.ForeColor = Color.Red;
            btnClearLog.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            btnClearLog.Click += BtnClearLog_Click;
            ToolTip clearTooltip = new ToolTip();
            clearTooltip.SetToolTip(btnClearLog, "Clear Log");

            // Log text box
            txtLog.Location = new Point(10, 20);
            txtLog.Multiline = true;
            txtLog.Name = "txtLog";
            txtLog.ReadOnly = true;
            txtLog.ScrollBars = ScrollBars.Both;
            txtLog.WordWrap = false;
            txtLog.Size = new Size(1305, 155);
            txtLog.Font = new Font("Consolas", 9F);
            txtLog.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

            // MainForm
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(1421, 912);
            Controls.Add(lblConfig);
            Controls.Add(cmbConfig);
            Controls.Add(tabControl);
            Controls.Add(menuStrip);
            MainMenuStrip = menuStrip;
            MinimumSize = new Size(1437, 650);
            Name = "MainForm";
            StartPosition = FormStartPosition.CenterScreen;
            Text = "D365FO Database Sync Tool";
            Icon = new Icon(Path.Combine(Application.StartupPath, "app.ico"));

            tabControl.ResumeLayout(false);
            tabTables.ResumeLayout(false);
            tabConnection.ResumeLayout(false);
            tabSystem.ResumeLayout(false);
            tabSystem.PerformLayout();
            tabSavedRowValues.ResumeLayout(false);
            tabSavedRowValues.PerformLayout();
            tabPostTransfer.ResumeLayout(false);
            tabPostTransfer.PerformLayout();
            grpCol1.ResumeLayout(false);
            grpCol1.PerformLayout();
            grpCol2.ResumeLayout(false);
            grpCol2.PerformLayout();
            grpCol3.ResumeLayout(false);
            grpCol3.PerformLayout();
            grpCol4.ResumeLayout(false);
            grpCol4.PerformLayout();
            ((System.ComponentModel.ISupportInitialize)nudDefaultRecordCount).EndInit();
            ((System.ComponentModel.ISupportInitialize)nudTier2ConnTimeout).EndInit();
            ((System.ComponentModel.ISupportInitialize)nudTier2CmdTimeout).EndInit();
            ((System.ComponentModel.ISupportInitialize)nudAxDbCmdTimeout).EndInit();
            ((System.ComponentModel.ISupportInitialize)nudParallelWorkers).EndInit();
            ((System.ComponentModel.ISupportInitialize)nudDisableIndexesThreshold).EndInit();
            ((System.ComponentModel.ISupportInitialize)nudTruncateThreshold).EndInit();
            ((System.ComponentModel.ISupportInitialize)dgvTables).EndInit();
            grpLog.ResumeLayout(false);
            grpLog.PerformLayout();
            menuStrip.ResumeLayout(false);
            menuStrip.PerformLayout();
            ResumeLayout(false);
            PerformLayout();
        }

        #endregion

        // Menu
        private MenuStrip menuStrip;
        private ToolStripMenuItem fileToolStripMenuItem;
        private ToolStripMenuItem saveToolStripMenuItem;
        private ToolStripMenuItem saveAsToolStripMenuItem;
        private ToolStripMenuItem loadToolStripMenuItem;
        private ToolStripMenuItem openConfigFolderToolStripMenuItem;
        private ToolStripSeparator toolStripSeparator1;
        private ToolStripMenuItem exitToolStripMenuItem;
        private ToolStripMenuItem helpToolStripMenuItem;
        private ToolStripMenuItem checkForUpdatesToolStripMenuItem;
        private ToolStripSeparator toolStripSeparator2;
        private ToolStripMenuItem aboutToolStripMenuItem;

        // Configuration Panel
        private Label lblConfig;
        private ComboBox cmbConfig;

        // TabControl
        private TabControl tabControl;
        private TabPage tabTables;
        private TabPage tabConnection;
        private TabPage tabSystem;
        private TabPage tabSavedRowValues;
        private TabPage tabPostTransfer;

        // System Tab
        private Label lblSystemTablesHelp;
        private CheckBox chkCopySystemTables;
        private Label lblSystemTables;
        private TextBox txtSystemTables;
        private Button btnInitSystemTables;
        private CheckBox chkCopySystemTables2;
        private Label lblSystemTables2;
        private TextBox txtSystemTables2;
        private Button btnInitSystemTables2;
        private CheckBox chkCopySystemTables3;
        private Label lblSystemTables3;
        private TextBox txtSystemTables3;
        private Button btnInitSystemTables3;

        // Tables Tab - 4 columns
        private GroupBox grpCol1;
        private Label lblTablesToInclude;
        private TextBox txtTablesToInclude;

        private GroupBox grpCol2;
        private Label lblTablesToExclude;
        private TextBox txtTablesToExclude;

        private GroupBox grpCol3;
        private Label lblStrategyOverrides;
        private Button btnSortStrategies;
        private Button btnClearSavedForStrategy;
        private TextBox txtStrategyOverrides;

        private GroupBox grpCol4;
        private Label lblDefaultRecordCount;
        private NumericUpDown nudDefaultRecordCount;
        private CheckBox chkTruncateAll;
        private CheckBox chkAutoRetryFailed;
        private CheckBox chkExecutePostTransferActions;
        private Label lblFieldsToExclude;
        private TextBox txtFieldsToExclude;

        // Connection Tab
        private Label lblAlias;
        private TextBox txtAlias;
        private Label lblTier2;
        private Label lblTier2ServerDb;
        private TextBox txtTier2ServerDb;
        private Button btnParseTier2ConnString;
        private Label lblTier2Username;
        private TextBox txtTier2Username;
        private Label lblTier2Password;
        private TextBox txtTier2Password;
        private Label lblTier2ConnTimeout;
        private NumericUpDown nudTier2ConnTimeout;
        private Label lblTier2CmdTimeout;
        private NumericUpDown nudTier2CmdTimeout;

        private Label lblAxDb;
        private Label lblAxDbServerDb;
        private TextBox txtAxDbServerDb;
        private Label lblAxDbUsername;
        private TextBox txtAxDbUsername;
        private Label lblAxDbPassword;
        private TextBox txtAxDbPassword;
        private Label lblAxDbCmdTimeout;
        private NumericUpDown nudAxDbCmdTimeout;

        private Label lblExecution;
        private Label lblParallelWorkers;
        private NumericUpDown nudParallelWorkers;
        private Label lblDisableIndexes;
        private NumericUpDown nudDisableIndexesThreshold;
        private Label lblDisableIndexesSuffix;
        private Button btnRebuildIndexes;

        private Label lblSystemExcludedTables;
        private TextBox txtSystemExcludedTables;
        private Button btnInitSystemExcludedTables;
        private LinkLabel lnkMsDocumentation;
        private CheckBox chkShowExcludedTables;

        // Optimization controls
        private Label lblOptimization;
        private Label lblTruncateThreshold;
        private NumericUpDown nudTruncateThreshold;
        private Label lblTier2Timestamps;
        private TextBox txtTier2Timestamps;
        private Label lblAxDBTimestamps;
        private TextBox txtAxDBTimestamps;
        private Button btnClearTimestamps;
        private Button btnCopyTier2Timestamps;
        private Button btnCopyAxDBTimestamps;
        private Button btnCopyMaxRecIds;
        private Label lblMaxTransferredRecIds;
        private TextBox txtMaxTransferredRecIds;

        // Post-Transfer SQL controls
        private Label lblPostTransferSql;
        private Label lblPostTransferSqlHelp;
        private TextBox txtPostTransferSql;
        private CheckBox chkExecutePostTransferAuto;
        private Button btnExecutePostTransfer;
        private Button btnInitPostTransferSql;

        // Backup Database controls
        private Label lblBackupDatabase;
        private TextBox txtBackupDatabaseHelp;
        private TextBox txtBackupPath;
        private CheckBox chkBackupDatabaseEnabled;
        private Button btnExecuteBackup;
        private TextBox txtLastBackupPath;

        // PowerShell Script controls
        private Label lblPowerShellScript;
        private Label lblPowerShellHelp;
        private TextBox txtPowerShellScriptPath;
        private Button btnBrowsePowerShell;
        private Button btnPowerShellHelp;
        private CheckBox chkPowerShellAutoExecute;
        private Button btnExecutePowerShell;

        // Action Buttons
        private Button btnPrepareTableList;
        private Button btnProcessTables;
        private Button btnRetryFailed;
        private Button btnProcessSelected;
        private Button btnRunAll;
        private Button btnStop;
        private Button btnCopyToClipboard;

        // Status and Grid
        private Label lblStatus;
        private DataGridView dgvTables;
        private Label lblSummary;

        // Log Panel
        private GroupBox grpLog;
        private TextBox txtLog;
        private Button btnClearLog;
    }
}
