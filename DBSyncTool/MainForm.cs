using DBSyncTool.Helpers;
using DBSyncTool.Models;
using DBSyncTool.Services;
using System.ComponentModel;

namespace DBSyncTool
{
    public partial class MainForm : Form
    {
        private AppConfiguration _currentConfig = null!;
        private ConfigManager _configManager;
        private CopyOrchestrator? _orchestrator;
        private BindingList<TableInfo> _tablesBindingList;
        private bool _isExecuting = false;
        private bool _isUpdatingComboBox = false;
        private bool _timestampsUpdatedDuringExecution = false;
        private System.Windows.Forms.Timer _updateTimer;

        // "Auto retry failed": upper bound of automatic Retry Failed runs per user-started
        // operation. Set by the Stop button so a user stop is never followed by an auto retry
        // (the auto-stop on first failure cancels the same token, but does not set this flag).
        private const int MaxAutoRetries = 3;
        private bool _userStopRequested = false;

        // Tables whose Copy strategy changed and whose saved values must stay cleared until
        // the new strategy is actually applied (Discover Tables / Process Selected). Processing
        // an already discovered table list writes timestamps back from the pre-edit strategy,
        // so the clear is re-applied on every config save until then.
        private readonly HashSet<string> _pendingStrategyClears = new(StringComparer.OrdinalIgnoreCase);

        public MainForm()
        {
            InitializeComponent();
            InitializeJitAccessControls();
            _configManager = new ConfigManager();
            _tablesBindingList = new BindingList<TableInfo>();

            // Initialize timer for UI updates
            _updateTimer = new System.Windows.Forms.Timer();
            _updateTimer.Interval = 5000;
            _updateTimer.Tick += UpdateTimer_Tick;

            InitializeDataGrid();
            LoadInitialConfiguration();
            UpdateButtonStates();

            // Register form closing event for cleanup
            this.FormClosing += MainForm_FormClosing;
        }

        private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
        {
            // Cancel any running operations first
            _orchestrator?.Stop();

            // Cleanup orchestrator and event handlers
            UnsubscribeOrchestratorEvents();
            _orchestrator = null;

            // Clear binding list to release table references
            _tablesBindingList.Clear();

            // Stop and dispose update timer
            _updateTimer.Stop();
            _updateTimer.Dispose();

            // Force exit to ensure all background threads/tasks are terminated
            Environment.Exit(0);
        }

        private void InitializeDataGrid()
        {
            dgvTables.AutoGenerateColumns = false;
            dgvTables.DataSource = _tablesBindingList;

            // Enable sorting and column resizing (but not row resizing)
            dgvTables.AllowUserToOrderColumns = true;
            dgvTables.AllowUserToResizeColumns = true;
            dgvTables.AllowUserToResizeRows = false;

            // Add column header click event for sorting
            dgvTables.ColumnHeaderMouseClick += DgvTables_ColumnHeaderMouseClick;

            // Add context menu for copying table name and getting SQL
            var contextMenu = new ContextMenuStrip();

            var copyTableNameItem = new ToolStripMenuItem("Copy Table Name");
            copyTableNameItem.Click += CopyTableName_Click;
            contextMenu.Items.Add(copyTableNameItem);

            contextMenu.Items.Add(new ToolStripSeparator());

            var getSqlItem = new ToolStripMenuItem("Get SQL");
            getSqlItem.Click += GetSql_Click;
            contextMenu.Items.Add(getSqlItem);

            dgvTables.ContextMenuStrip = contextMenu;

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "TableName",
                HeaderText = "Table Name",
                Name = "TableName",
                Width = 150,
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "TableId",
                HeaderText = "TableID",
                Name = "TableId",
                Width = 80,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "StrategyDisplay",
                HeaderText = "Strategy",
                Name = "Strategy",
                Width = 100,
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "EstimatedSizeMBDisplay",
                HeaderText = "Est Size (MB)",
                Name = "EstimatedSizeMB",
                Width = 100,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "Tier2RowCountDisplay",
                HeaderText = "Tier2 Rows",
                Name = "Tier2Rows",
                Width = 100,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "Tier2SizeGBDisplay",
                HeaderText = "Tier2 Size (GB)",
                Name = "Tier2Size",
                Width = 80,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "CoverageDisplay",
                HeaderText = "Coverage",
                Name = "Coverage",
                Width = 60,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "Status",
                HeaderText = "Status",
                Name = "Status",
                Width = 100,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleCenter },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "RecordsFetched",
                HeaderText = "Records Fetched",
                Name = "RecordsFetched",
                Width = 100,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "MinRecId",
                HeaderText = "Min RecId",
                Name = "MinRecId",
                Width = 120,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "FetchTimeDisplay",
                HeaderText = "Fetch Time (s)",
                Name = "FetchTime",
                Width = 80,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "DeleteTimeDisplay",
                HeaderText = "Delete Time (s)",
                Name = "DeleteTime",
                Width = 80,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "InsertTimeDisplay",
                HeaderText = "Insert Time (s)",
                Name = "InsertTime",
                Width = 80,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "CompareTimeDisplay",
                HeaderText = "Compare (s)",
                Name = "CompareTime",
                Width = 80,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "TotalTimeDisplay",
                HeaderText = "Total (s)",
                Name = "TotalTime",
                Width = 70,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "UnchangedDisplay",
                HeaderText = "Unchanged",
                Name = "Unchanged",
                Width = 80,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "ModifiedDisplay",
                HeaderText = "Modified",
                Name = "Modified",
                Width = 70,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "NewInTier2Display",
                HeaderText = "New",
                Name = "New",
                Width = 70,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "DeletedFromAxDbDisplay",
                HeaderText = "Deleted",
                Name = "Deleted",
                Width = 70,
                DefaultCellStyle = new DataGridViewCellStyle { Alignment = DataGridViewContentAlignment.MiddleRight },
                SortMode = DataGridViewColumnSortMode.Automatic
            });

            dgvTables.Columns.Add(new DataGridViewTextBoxColumn
            {
                DataPropertyName = "Error",
                HeaderText = "Error",
                Name = "Error",
                Width = 400,
                MinimumWidth = 200,
                // Fixed width (not Fill): with many fixed columns that already overflow the grid,
                // a Fill column collapses to its minimum width and becomes unreachable. A real
                // width keeps the Error text visible when scrolling right.
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                SortMode = DataGridViewColumnSortMode.Automatic
            });
        }

        private void LoadInitialConfiguration()
        {
            try
            {
                _currentConfig = _configManager.LoadLastOrDefault();
                LoadConfigurationIntoUI();
                RefreshConfigDropdown();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error loading configuration: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                _currentConfig = AppConfiguration.CreateDefault();
                LoadConfigurationIntoUI();
            }
        }

        private void LoadConfigurationIntoUI()
        {
            // Breadcrumb files are per configuration: each one points at its own AxDB
            DisabledIndexStore.ConfigName = _currentConfig.ConfigName;

            // Pending clears belong to the configuration being replaced
            _pendingStrategyClears.Clear();

            // Connection tab
            txtAlias.Text = _currentConfig.Alias;
            txtTier2ServerDb.Text = _currentConfig.Tier2Connection.ServerDatabase;
            txtTier2Username.Text = _currentConfig.Tier2Connection.Username;
            txtTier2Password.Text = _currentConfig.Tier2Connection.Password;
            nudTier2ConnTimeout.Value = _currentConfig.Tier2Connection.ConnectionTimeout;
            nudTier2CmdTimeout.Value = _currentConfig.Tier2Connection.CommandTimeout;

            txtAxDbServerDb.Text = _currentConfig.AxDbConnection.ServerDatabase;
            txtAxDbUsername.Text = _currentConfig.AxDbConnection.Username;
            txtAxDbPassword.Text = _currentConfig.AxDbConnection.Password;
            nudAxDbCmdTimeout.Value = _currentConfig.AxDbConnection.CommandTimeout;
            LoadJitSettingsIntoUI();

            nudParallelWorkers.Value = _currentConfig.ParallelWorkers;
            nudDisableIndexesThreshold.Value = Math.Max(0,
                Math.Min(nudDisableIndexesThreshold.Maximum, _currentConfig.DisableIndexesThreshold));

            txtSystemExcludedTables.Text = _currentConfig.SystemExcludedTables;
            chkShowExcludedTables.Checked = _currentConfig.ShowExcludedTables;

            // Optimization settings
            nudTruncateThreshold.Value = _currentConfig.TruncateThresholdPercent;
            txtTier2Timestamps.Text = _currentConfig.Tier2Timestamps;
            txtAxDBTimestamps.Text = _currentConfig.AxDBTimestamps;
            txtMaxTransferredRecIds.Text = _currentConfig.MaxTransferredRecIds;

            // Tables tab
            txtTablesToInclude.Text = _currentConfig.TablesToInclude;
            txtTablesToExclude.Text = _currentConfig.TablesToExclude;
            txtFieldsToExclude.Text = _currentConfig.FieldsToExclude;
            nudDefaultRecordCount.Value = _currentConfig.DefaultRecordCount;
            chkTruncateAll.Checked = _currentConfig.TruncateAllTables;
            chkAutoRetryFailed.Checked = _currentConfig.AutoRetryFailed;
            chkExecutePostTransferActions.Checked = _currentConfig.ExecutePostTransferActions;
            txtStrategyOverrides.Text = _currentConfig.StrategyOverrides;

            // System tables (three independent lists)
            chkCopySystemTables.Checked = _currentConfig.CopySystemTables;
            txtSystemTables.Text = _currentConfig.SystemTables;
            chkCopySystemTables2.Checked = _currentConfig.CopySystemTables2;
            txtSystemTables2.Text = _currentConfig.SystemTables2;
            chkCopySystemTables3.Checked = _currentConfig.CopySystemTables3;
            txtSystemTables3.Text = _currentConfig.SystemTables3;

            // Post-Transfer SQL Scripts
            txtPostTransferSql.Text = _currentConfig.PostTransferSqlScripts;
            chkExecutePostTransferAuto.Checked = _currentConfig.ExecutePostTransferAuto;

            // Backup Database
            txtBackupPath.Text = _currentConfig.BackupPathPattern;
            chkBackupDatabaseEnabled.Checked = _currentConfig.BackupDatabaseEnabled;

            // PowerShell Script
            txtPowerShellScriptPath.Text = _currentConfig.PowerShellScriptPath;
            chkPowerShellAutoExecute.Checked = _currentConfig.PowerShellAutoExecute;
            txtLastBackupPath.Text = string.IsNullOrEmpty(_currentConfig.LastBackupPath)
                ? "Last backup: (none)" : $"Last backup: {_currentConfig.LastBackupPath}";

            UpdateConnectionTabTitle();

            // Initialize system excluded tables if empty (new configuration)
            if (string.IsNullOrWhiteSpace(_currentConfig.SystemExcludedTables))
            {
                InitializeSystemExcludedTables();
            }

            // Initialize system tables lists if empty (new configuration)
            if (string.IsNullOrWhiteSpace(_currentConfig.SystemTables))
            {
                InitializeSystemTablesGroup("SystemTables", txtSystemTables, v => _currentConfig.SystemTables = v);
            }
            if (string.IsNullOrWhiteSpace(_currentConfig.SystemTables2))
            {
                InitializeSystemTablesGroup("SystemTables2", txtSystemTables2, v => _currentConfig.SystemTables2 = v);
            }
            if (string.IsNullOrWhiteSpace(_currentConfig.SystemTables3))
            {
                InitializeSystemTablesGroup("SystemTables3", txtSystemTables3, v => _currentConfig.SystemTables3 = v);
            }
        }

        private void SaveConfigurationFromUI()
        {
            // Detect Copy strategy edits before the config is overwritten. Saved values recorded
            // for the previous strategy would hide a widened fetch, so the user is asked about
            // them below (see ApplyStrategyChangesToSavedValues).
            var strategyChanges = SavedValuesHelper.GetStrategyChanges(
                _currentConfig.StrategyOverrides, txtStrategyOverrides.Text,
                _currentConfig.DefaultRecordCount, (int)nudDefaultRecordCount.Value);

            _currentConfig.Alias = txtAlias.Text;
            _currentConfig.Tier2Connection.ServerDatabase = txtTier2ServerDb.Text;
            _currentConfig.Tier2Connection.Username = txtTier2Username.Text;
            _currentConfig.Tier2Connection.Password = txtTier2Password.Text;
            _currentConfig.Tier2Connection.ConnectionTimeout = (int)nudTier2ConnTimeout.Value;
            _currentConfig.Tier2Connection.CommandTimeout = (int)nudTier2CmdTimeout.Value;

            _currentConfig.AxDbConnection.ServerDatabase = txtAxDbServerDb.Text;
            _currentConfig.AxDbConnection.Username = txtAxDbUsername.Text;
            _currentConfig.AxDbConnection.Password = txtAxDbPassword.Text;
            _currentConfig.AxDbConnection.CommandTimeout = (int)nudAxDbCmdTimeout.Value;
            SaveJitSettingsFromUI();

            _currentConfig.ParallelWorkers = (int)nudParallelWorkers.Value;
            _currentConfig.DisableIndexesThreshold = (int)nudDisableIndexesThreshold.Value;

            _currentConfig.SystemExcludedTables = txtSystemExcludedTables.Text;
            _currentConfig.ShowExcludedTables = chkShowExcludedTables.Checked;

            // Optimization settings
            _currentConfig.TruncateThresholdPercent = (int)nudTruncateThreshold.Value;
            _currentConfig.Tier2Timestamps = txtTier2Timestamps.Text;
            _currentConfig.AxDBTimestamps = txtAxDBTimestamps.Text;
            _currentConfig.MaxTransferredRecIds = txtMaxTransferredRecIds.Text;

            _currentConfig.TablesToInclude = txtTablesToInclude.Text;
            _currentConfig.TablesToExclude = txtTablesToExclude.Text;
            _currentConfig.FieldsToExclude = txtFieldsToExclude.Text;
            _currentConfig.DefaultRecordCount = (int)nudDefaultRecordCount.Value;
            _currentConfig.TruncateAllTables = chkTruncateAll.Checked;
            _currentConfig.AutoRetryFailed = chkAutoRetryFailed.Checked;
            _currentConfig.ExecutePostTransferActions = chkExecutePostTransferActions.Checked;
            _currentConfig.StrategyOverrides = txtStrategyOverrides.Text;

            // System tables (three independent lists)
            _currentConfig.CopySystemTables = chkCopySystemTables.Checked;
            _currentConfig.SystemTables = txtSystemTables.Text;
            _currentConfig.CopySystemTables2 = chkCopySystemTables2.Checked;
            _currentConfig.SystemTables2 = txtSystemTables2.Text;
            _currentConfig.CopySystemTables3 = chkCopySystemTables3.Checked;
            _currentConfig.SystemTables3 = txtSystemTables3.Text;

            // Post-Transfer SQL Scripts
            _currentConfig.PostTransferSqlScripts = txtPostTransferSql.Text;
            _currentConfig.ExecutePostTransferAuto = chkExecutePostTransferAuto.Checked;

            // Backup Database
            _currentConfig.BackupPathPattern = txtBackupPath.Text;
            _currentConfig.BackupDatabaseEnabled = chkBackupDatabaseEnabled.Checked;

            // PowerShell Script
            _currentConfig.PowerShellScriptPath = txtPowerShellScriptPath.Text;
            _currentConfig.PowerShellAutoExecute = chkPowerShellAutoExecute.Checked;

            // Handle saved values for tables whose strategy changed (after the timestamp
            // textboxes above have been copied into the config)
            ApplyStrategyChangesToSavedValues(strategyChanges);
        }

        /// <summary>
        /// Reports Copy strategy edits and offers to clear the saved values that would hide
        /// them. Nothing is cleared without the user agreeing: a smaller record count still
        /// works fine with the saved values, so only edits that can fetch more data are raised.
        /// </summary>
        private void ApplyStrategyChangesToSavedValues(List<StrategyChange> changes)
        {
            var candidates = new List<string>();

            foreach (var change in changes)
            {
                string kind = change.Kind.ToString().ToLower();
                if (change.MayFetchMoreData)
                {
                    Log($"Copy strategy {kind}: {change.TableName}");
                    candidates.Add(change.TableName);
                }
                else
                {
                    Log($"Copy strategy {kind}: {change.TableName} - fetches no more data than before, saved values kept");
                }
            }

            // Tables already cleared stay cleared until a Discover Tables rebuilds the list
            ReapplyPendingClears();

            var withSavedValues = SavedValuesHelper.GetTablesWithSavedValues(_currentConfig, candidates);
            if (withSavedValues.Count == 0) return;

            if (InvokeRequired)
            {
                // Background save during an operation - never block a worker with a dialog
                Log($"Saved values still stored for changed table(s): {string.Join(", ", withSavedValues)}. " +
                    "Select the strategy line(s) and press Clear Saved if the change fetches more data.");
                return;
            }

            var result = MessageBox.Show(
                $"You modified the Copy strategy for {withSavedValues.Count} table(s) that have saved values:\n\n" +
                string.Join("\n", withSavedValues.Take(20)) +
                (withSavedValues.Count > 20 ? $"\n... and {withSavedValues.Count - 20} more" : "") +
                "\n\nSaved values keep these tables in INCREMENTAL mode, which fetches only rows newer than the " +
                "saved timestamp. If the change fetches MORE data (higher record count, wider SQL filter), it " +
                "will not be applied until the saved values are cleared. If it fetches less, no action is needed.\n\n" +
                "Clear saved values for these tables now?\n" +
                "(You can also do it later: select the strategy lines and press Clear Saved.)",
                "Copy Strategy Changed",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2);

            if (result == DialogResult.Yes)
            {
                ClearSavedValuesForTables(withSavedValues, "Copy strategy changed");
            }
            else
            {
                Log($"Saved values kept for {string.Join(", ", withSavedValues)} - select the strategy line(s) and press Clear Saved to clear them later");
            }
        }

        /// <summary>
        /// Re-applies clears the user already agreed to. Processing an already discovered table
        /// list writes timestamps back from the pre-edit strategy, so the clear has to survive
        /// until a Discover Tables rebuilds the list.
        /// </summary>
        private void ReapplyPendingClears()
        {
            if (_pendingStrategyClears.Count == 0) return;

            var removals = SavedValuesHelper.RemoveSavedValues(_currentConfig, _pendingStrategyClears);
            if (removals.Count == 0) return;

            foreach (var removal in removals)
            {
                Log($"Cleared saved values for {removal.TableName} ({removal.Describe()}) - re-applied, table list not rebuilt yet");
            }
            RefreshTimestampUI();
        }

        /// <summary>
        /// Removes the saved values for the given tables and keeps them cleared until a
        /// Discover Tables rebuilds the table list.
        /// </summary>
        private int ClearSavedValuesForTables(List<string> tables, string reason)
        {
            foreach (var table in tables)
            {
                _pendingStrategyClears.Add(table);
            }

            var removals = SavedValuesHelper.RemoveSavedValues(_currentConfig, tables);
            if (removals.Count == 0) return 0;

            foreach (var removal in removals)
            {
                Log($"Cleared saved values for {removal.TableName} ({removal.Describe()}) - {reason}");
            }
            Log($"Cleared saved values for {removals.Count} table(s) - {reason}");

            RefreshTimestampUI();
            return removals.Count;
        }

        private void RefreshTimestampUI()
        {
            // Update timestamp and MaxRecId textboxes from config (they may have been updated by CopyOrchestrator)
            if (InvokeRequired)
            {
                Invoke(new Action(() =>
                {
                    txtTier2Timestamps.Text = _currentConfig.Tier2Timestamps;
                    txtAxDBTimestamps.Text = _currentConfig.AxDBTimestamps;
                    txtMaxTransferredRecIds.Text = _currentConfig.MaxTransferredRecIds;
                }));
            }
            else
            {
                txtTier2Timestamps.Text = _currentConfig.Tier2Timestamps;
                txtAxDBTimestamps.Text = _currentConfig.AxDBTimestamps;
                txtMaxTransferredRecIds.Text = _currentConfig.MaxTransferredRecIds;
            }
        }

        private void RefreshConfigDropdown()
        {
            _isUpdatingComboBox = true;
            try
            {
                var configs = _configManager.GetAvailableConfigurations();
                cmbConfig.Items.Clear();
                foreach (var config in configs)
                {
                    cmbConfig.Items.Add(config);
                }

                if (configs.Contains(_currentConfig.ConfigName))
                {
                    cmbConfig.SelectedItem = _currentConfig.ConfigName;
                }
            }
            finally
            {
                _isUpdatingComboBox = false;
            }
        }

        private void UpdateConnectionTabTitle()
        {
            tabConnection.Text = $"Connection-{_currentConfig.Alias}";
        }

        private void UpdateButtonStates()
        {
            bool hasPendingTables = _orchestrator != null &&
                _orchestrator.GetTables().Any(t => t.Status == TableStatus.Pending);
            bool hasFailedTables = _orchestrator != null &&
                _orchestrator.GetTables().Any(t => t.Status == TableStatus.FetchError ||
                                                  t.Status == TableStatus.InsertError);
            bool hasSelection = dgvTables.SelectedRows.Count > 0;

            btnPrepareTableList.Enabled = !_isExecuting;
            // Process Tables also re-queues failed tables, so it stays available when only
            // failed ones are left (fix the strategy or exclude the table, then press again)
            btnProcessTables.Enabled = !_isExecuting && (hasPendingTables || hasFailedTables);
            btnRetryFailed.Enabled = !_isExecuting && hasFailedTables;
            btnProcessSelected.Enabled = !_isExecuting && hasSelection && _orchestrator != null;
            btnRunAll.Enabled = !_isExecuting;
            btnStop.Enabled = _isExecuting;
            UpdateJitButtonStates();

            // Menu items enabled/disabled state
            saveToolStripMenuItem.Enabled = !_isExecuting;
            saveAsToolStripMenuItem.Enabled = !_isExecuting;
            loadToolStripMenuItem.Enabled = !_isExecuting;
        }

        // Track pending log operations to prevent UI thread overload
        private int _pendingLogCount = 0;
        private const int MAX_PENDING_LOGS = 100;

        private void Log(string message)
        {
            if (InvokeRequired)
            {
                // Throttle: skip logging if too many pending operations
                int pending = Interlocked.Increment(ref _pendingLogCount);
                if (pending > MAX_PENDING_LOGS)
                {
                    Interlocked.Decrement(ref _pendingLogCount);
                    return; // Drop this log message to prevent UI overload
                }

                // Use BeginInvoke (async) instead of Invoke (sync) to avoid blocking worker threads
                BeginInvoke(new Action<string>(LogDirect), message);
                return;
            }

            // Direct call on UI thread
            LogDirect(message);
        }

        private void LogDirect(string message)
        {
            // Decrement only if this came from BeginInvoke (counter was incremented)
            if (_pendingLogCount > 0)
                Interlocked.Decrement(ref _pendingLogCount);

            string timestamp = DateTime.Now.ToString("HH:mm:ss");
            txtLog.AppendText($"[{timestamp}] {message}\r\n");
        }

        private void LogRaw(string message)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<string>(LogRawDirect), message);
                return;
            }
            LogRawDirect(message);
        }

        private void LogRawDirect(string message)
        {
            txtLog.AppendText($"{message}\r\n");
        }

        private void UpdateStatus(string status)
        {
            if (InvokeRequired)
            {
                // Use BeginInvoke (async) instead of Invoke (sync) to avoid blocking worker threads
                BeginInvoke(new Action<string>(UpdateStatus), status);
                return;
            }

            lblStatus.Text = status;
        }

        private void UpdateTablesGrid(List<TableInfo> tables)
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action<List<TableInfo>>(UpdateTablesGrid), tables);
                return;
            }

            // Fast path (used during execution): the set of rows is unchanged, only the values
            // on the existing TableInfo objects were mutated. Repaint in place instead of
            // rebuilding the binding list, so the user's selection, scroll position and sort are
            // preserved and the grid stays navigable. Rebuilding would reset all of those every tick.
            if (_tablesBindingList.Count == tables.Count &&
                new HashSet<TableInfo>(_tablesBindingList).SetEquals(tables))
            {
                dgvTables.Invalidate();
                UpdateSummary(tables);
                return;
            }

            // Save current selection and scroll position
            int selectedRowIndex = dgvTables.SelectedRows.Count > 0
                ? dgvTables.SelectedRows[0].Index
                : -1;
            int firstDisplayedScrollingRowIndex = dgvTables.FirstDisplayedScrollingRowIndex;

            _tablesBindingList.Clear();
            foreach (var table in tables)
            {
                _tablesBindingList.Add(table);
            }

            // Restore selection and scroll position
            if (selectedRowIndex >= 0 && selectedRowIndex < dgvTables.Rows.Count)
            {
                dgvTables.ClearSelection();
                dgvTables.Rows[selectedRowIndex].Selected = true;
            }

            if (firstDisplayedScrollingRowIndex >= 0 && firstDisplayedScrollingRowIndex < dgvTables.Rows.Count)
            {
                dgvTables.FirstDisplayedScrollingRowIndex = firstDisplayedScrollingRowIndex;
            }

            UpdateSummary(tables);
        }

        private void UpdateSummary(List<TableInfo> tables)
        {
            int completed = tables.Count(t => t.Status == TableStatus.Inserted);
            int failed = tables.Count(t => t.Status == TableStatus.InsertError || t.Status == TableStatus.FetchError);

            if (tables.Count > 0)
            {
                lblSummary.Text = $"Loaded {tables.Count} tables, {completed} inserted, {failed} failed";
            }
            else
            {
                lblSummary.Text = "";
            }
        }

        // ========== Event Handlers ==========

        private void TxtAlias_TextChanged(object sender, EventArgs e)
        {
            UpdateConnectionTabTitle();
        }

        private void BtnSave_Click(object sender, EventArgs e)
        {
            try
            {
                SaveConfigurationFromUI();
                _configManager.SaveConfiguration(_currentConfig);
                Log($"Configuration '{_currentConfig.ConfigName}' saved");
                MessageBox.Show("Configuration saved successfully", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error saving configuration: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void BtnSaveAs_Click(object sender, EventArgs e)
        {
            string defaultName = txtAlias.Text;
            string? newName = PromptForConfigName("Enter new configuration name:", defaultName);

            if (!string.IsNullOrWhiteSpace(newName))
            {
                try
                {
                    SaveConfigurationFromUI();
                    _currentConfig.ConfigName = newName;
                    DisabledIndexStore.ConfigName = newName;
                    _configManager.SaveConfiguration(_currentConfig);
                    RefreshConfigDropdown();
                    Log($"Configuration saved as '{newName}'");
                    MessageBox.Show($"Configuration saved as '{newName}'", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error saving configuration: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void BtnLoad_Click(object sender, EventArgs e)
        {
            // Only refresh if triggered by the Load menu item (not by SelectedIndexChanged)
            bool isLoadMenuItem = sender == loadToolStripMenuItem;
            if (isLoadMenuItem)
            {
                RefreshConfigDropdown();
            }

            if (cmbConfig.Items.Count == 0)
            {
                MessageBox.Show("No configurations available", "Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (cmbConfig.SelectedItem != null)
            {
                string configName = cmbConfig.SelectedItem.ToString()!;
                try
                {
                    _currentConfig = _configManager.LoadConfiguration(configName);
                    LoadConfigurationIntoUI();
                    Log($"Configuration '{configName}' loaded");
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error loading configuration: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void CmbConfig_SelectedIndexChanged(object sender, EventArgs e)
        {
            // Auto-load when selection changes (but not when programmatically updating)
            if (cmbConfig.SelectedItem != null && !_isExecuting && !_isUpdatingComboBox)
            {
                BtnLoad_Click(sender, e);
            }
        }

        private async void BtnPrepareTableList_Click(object sender, EventArgs e)
        {
            var duplicates = GetStrategyDuplicates(txtStrategyOverrides.Text);
            if (duplicates.Count > 0)
            {
                MessageBox.Show(
                    $"Duplicate tables in Per-Table Strategy:\n\n{string.Join(", ", duplicates)}\n\nFix duplicates before discovering tables.",
                    "Duplicate Strategy Entries", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            await ExecuteOperationAsync(async () =>
            {
                SaveConfigurationFromUI();
                UnsubscribeOrchestratorEvents();
                _orchestrator = new CopyOrchestrator(_currentConfig, Log);
                AttachJitRenewal(_orchestrator);
                _orchestrator.TablesUpdated += Orchestrator_TablesUpdated;
                _orchestrator.StatusUpdated += Orchestrator_StatusUpdated;
                _orchestrator.TimestampsUpdated += Orchestrator_TimestampsUpdated;
                _orchestrator.MaxRecIdsUpdated += Orchestrator_MaxRecIdsUpdated;

                await _orchestrator.PrepareTableListAsync();

                // Table list is now built from the current strategy with no saved values,
                // so the clear no longer has to be re-applied on later saves
                _pendingStrategyClears.Clear();
            });
        }

        /// <summary>
        /// Rebuilds every disabled nonclustered index in AxDB. Needed when the program was
        /// killed while a TRUNCATE-mode load had them turned off - no operation will start
        /// until they are back.
        /// </summary>
        private async void BtnRebuildIndexes_Click(object sender, EventArgs e)
        {
            if (_isExecuting)
            {
                MessageBox.Show("Wait for the current operation to finish before rebuilding indexes.",
                    "Operation Running", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            SaveConfigurationFromUI();

            try
            {
                btnRebuildIndexes.Enabled = false;
                var axDbService = new AxDbDataService(_currentConfig.AxDbConnection, Log);

                // Only indexes this tool disabled. A D365FO database routinely has others
                // disabled that are none of our business.
                var disabled = await axDbService.GetOwnDisabledIndexesAsync(CancellationToken.None);

                if (disabled.Count == 0)
                {
                    int foreignCount = (await axDbService.GetAllDisabledIndexesAsync(CancellationToken.None)).Count;
                    string note = foreignCount > 0
                        ? $"\n\nAxDB has {foreignCount} disabled index(es) that this tool did not disable. " +
                          "They were not touched and are left alone."
                        : "";
                    MessageBox.Show($"No indexes are left disabled by this tool.{note}", "Rebuild Indexes",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                if (MessageBox.Show(
                        $"Rebuild {disabled.Count} index(es) left disabled by this tool?\n\n" +
                        $"{DescribeDisabledIndexes(disabled)}\n\n" +
                        "This can take several minutes on large tables.",
                        "Rebuild Indexes", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                {
                    return;
                }

                Log($"Rebuilding {disabled.Count} disabled index(es)...");
                var rebuilt = await Task.Run(() => axDbService.RebuildOwnDisabledIndexesAsync(CancellationToken.None));
                Log($"Rebuilt {rebuilt.Count} index(es)");
                MessageBox.Show($"Rebuilt {rebuilt.Count} index(es).", "Rebuild Indexes",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Log($"ERROR rebuilding indexes: {ex.Message}");
                MessageBox.Show($"Error: {ex.Message}", "Rebuild Indexes", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                btnRebuildIndexes.Enabled = true;
            }
        }

        private static string DescribeDisabledIndexes(List<(string TableName, string IndexName)> disabled)
        {
            var lines = disabled.Take(20).Select(d => $"  {d.TableName}.{d.IndexName}").ToList();
            if (disabled.Count > 20)
                lines.Add($"  ... and {disabled.Count - 20} more");
            return string.Join("\n", lines);
        }

        /// <summary>
        /// Refuses to start an operation while AxDB has disabled nonclustered indexes. With a
        /// unique index disabled a copy can insert duplicates unnoticed, and after that no
        /// rebuild of that index can ever succeed - so this is a hard stop, not a warning.
        /// Returns true when it is safe to continue.
        /// </summary>
        private async Task<bool> CheckDisabledIndexesAsync()
        {
            List<(string TableName, string IndexName)> disabled;
            try
            {
                var axDbService = new AxDbDataService(_currentConfig.AxDbConnection, Log);
                disabled = await axDbService.GetOwnDisabledIndexesAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // AxDB unreachable: let the operation run and fail with its own, clearer error
                Log($"Warning: could not check for disabled indexes: {ex.Message}");
                return true;
            }

            // GetOwnDisabledIndexesAsync already pruned any breadcrumb that is clean again
            if (disabled.Count == 0)
                return true;

            Log($"BLOCKED: {disabled.Count} index(es) left disabled by this tool - use Rebuild Indexes on the Connection tab");
            foreach (var (table, index) in disabled)
                Log($"  disabled: {table}.{index}");

            MessageBox.Show(
                $"{disabled.Count} index(es) are still disabled from a load that did not finish:\n\n" +
                $"{DescribeDisabledIndexes(disabled)}\n\n" +
                "Copying now could insert duplicate rows past a disabled unique index, after which " +
                "that index can never be rebuilt.\n\n" +
                "Use Rebuild Indexes on the Connection tab first.",
                "Disabled Indexes", MessageBoxButtons.OK, MessageBoxIcon.Error);

            return false;
        }

        private async void BtnProcessTables_Click(object sender, EventArgs e)
        {
            // Process Tables re-applies the Copy strategy to the discovered list, so the same
            // duplicate check as Discover Tables applies (last line would silently win)
            var duplicates = GetStrategyDuplicates(txtStrategyOverrides.Text);
            if (duplicates.Count > 0)
            {
                MessageBox.Show(
                    $"Duplicate tables in Per-Table Strategy:\n\n{string.Join(", ", duplicates)}\n\nFix duplicates before processing tables.",
                    "Duplicate Strategy Entries", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }

            await ExecuteOperationAsync(async () =>
            {
                if (_orchestrator != null)
                {
                    await _orchestrator.ProcessTablesAsync();

                    // Process Tables re-applies the current strategy before running, so the
                    // timestamps just written belong to it - stop re-clearing those tables
                    foreach (var table in _orchestrator.GetTables()
                                 .Where(t => t.Status == TableStatus.Inserted))
                    {
                        _pendingStrategyClears.Remove(table.TableName);
                    }
                }
            }, autoRetryFailed: true, longRun: true);
        }

        private async void BtnRetryFailed_Click(object sender, EventArgs e)
        {
            await ExecuteOperationAsync(async () =>
            {
                if (_orchestrator != null)
                {
                    // Save current configuration from UI to refresh Tier2 connection
                    SaveConfigurationFromUI();
                    await _orchestrator.RetryFailedAsync();
                }
            }, autoRetryFailed: true, longRun: true);
        }

        private async void BtnProcessSelected_Click(object sender, EventArgs e)
        {
            if (dgvTables.SelectedRows.Count == 0)
            {
                MessageBox.Show("Please select a table to process", "No Selection",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Collect all selected tables. DataGridView returns SelectedRows in reverse
            // (last-clicked first), so order by display index to process top-to-bottom.
            var selectedTables = dgvTables.SelectedRows
                .Cast<DataGridViewRow>()
                .OrderBy(r => r.Index)
                .Select(r => r.DataBoundItem as TableInfo)
                .Where(t => t != null)
                .Select(t => t!.TableName)
                .ToList();

            if (selectedTables.Count == 0)
            {
                return;
            }

            await ExecuteOperationAsync(async () =>
            {
                if (_orchestrator == null)
                    return;

                // Save current configuration from UI to apply latest strategy settings
                SaveConfigurationFromUI();

                Log($"Processing {selectedTables.Count} selected table(s)...");

                for (int i = 0; i < selectedTables.Count; i++)
                {
                    string tableName = selectedTables[i];
                    await _orchestrator.ProcessSingleTableByNameAsync(tableName);

                    // Stop on the first failure so the user can fix and retry
                    var table = _orchestrator.GetTables()
                        .FirstOrDefault(t => t.TableName.Equals(tableName, StringComparison.OrdinalIgnoreCase));
                    if (table != null &&
                        (table.Status == TableStatus.FetchError || table.Status == TableStatus.InsertError))
                    {
                        Log($"Stopping Process Selected: {tableName} failed ({table.Status}). {selectedTables.Count - i - 1} remaining table(s) skipped.");
                        break;
                    }

                    // Process Selected re-applies the strategy from the config, so the
                    // timestamps just written belong to the new strategy - stop re-clearing them
                    _pendingStrategyClears.Remove(tableName);
                }
            });
        }

        private async void BtnRunAll_Click(object sender, EventArgs e)
        {
            await ExecuteOperationAsync(async () =>
            {
                SaveConfigurationFromUI();
                UnsubscribeOrchestratorEvents();
                _orchestrator = new CopyOrchestrator(_currentConfig, Log);
                AttachJitRenewal(_orchestrator);
                _orchestrator.TablesUpdated += Orchestrator_TablesUpdated;
                _orchestrator.StatusUpdated += Orchestrator_StatusUpdated;
                _orchestrator.TimestampsUpdated += Orchestrator_TimestampsUpdated;
                _orchestrator.MaxRecIdsUpdated += Orchestrator_MaxRecIdsUpdated;

                await _orchestrator.RunAllStagesAsync();

                // Discovery inside Run All rebuilt the table list from the current strategy
                _pendingStrategyClears.Clear();
            }, autoRetryFailed: true, longRun: true);
        }

        private void BtnStop_Click(object sender, EventArgs e)
        {
            // Remember that the user stopped: the cancelled tables end as FetchError
            // ("Cancelled") just like after the auto-stop on first failure, so this flag is
            // what keeps "Auto retry failed" from restarting the run
            _userStopRequested = true;
            _orchestrator?.Stop();
            Log("Stop requested by user");
        }

        private void BtnClearLog_Click(object sender, EventArgs e)
        {
            txtLog.Clear();
        }

        private async void BtnExecutePostTransfer_Click(object? sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(txtPostTransferSql.Text))
            {
                MessageBox.Show("No SQL scripts to execute.", "Information",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // Disable button during execution
            btnExecutePostTransfer.Enabled = false;

            try
            {
                SaveConfigurationFromUI();
                _configManager.SaveConfiguration(_currentConfig);
                await ExecutePostTransferScriptsAsync();
            }
            finally
            {
                btnExecutePostTransfer.Enabled = true;
            }
        }

        /// <summary>
        /// Executes post-transfer SQL scripts against AxDB.
        /// </summary>
        /// <returns>True if all scripts executed successfully, false otherwise</returns>
        private async Task<bool> ExecutePostTransferScriptsAsync()
        {
            Log("═══════════════════════════════════════════════════════════════════");
            Log("Starting post-transfer SQL script execution...");

            var service = new Services.PostTransferSqlService(_currentConfig.AxDbConnection, Log);
            var (success, error) = await service.ExecuteScriptsAsync(
                txtPostTransferSql.Text,
                CancellationToken.None);

            if (success)
            {
                Log("Post-transfer SQL scripts completed successfully.");
                Log("═══════════════════════════════════════════════════════════════════");
                return true;
            }
            else
            {
                Log($"Post-transfer SQL script execution failed.");
                Log("═══════════════════════════════════════════════════════════════════");
                MessageBox.Show($"Post-transfer SQL script failed:\n\n{error}",
                    "Post-Transfer Script Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private async void BtnExecuteBackup_Click(object? sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(txtBackupPath.Text))
            {
                MessageBox.Show("No backup path specified.", "Information",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            btnExecuteBackup.Enabled = false;

            try
            {
                SaveConfigurationFromUI();
                _configManager.SaveConfiguration(_currentConfig);
                await ExecuteBackupAsync();
            }
            finally
            {
                btnExecuteBackup.Enabled = true;
            }
        }

        /// <summary>
        /// Executes database backup using AxDB connection settings.
        /// Returns success flag and resolved backup file path.
        /// </summary>
        private async Task<(bool Success, string? ResolvedPath)> ExecuteBackupAsync()
        {
            var (_, database) = _currentConfig.AxDbConnection.ParseServerDatabase();
            string dbName = string.IsNullOrWhiteSpace(database) ? "AxDB" : database;

            Log("═══════════════════════════════════════════════════════════════════");
            Log($"Starting {dbName} backup...");

            string alias = _currentConfig.Alias ?? "default";
            var service = new Services.BackupService(_currentConfig.AxDbConnection, Log);
            var (success, error, resolvedPath) = await service.ExecuteBackupAsync(
                txtBackupPath.Text,
                alias,
                CancellationToken.None);

            if (success)
            {
                Log($"{dbName} backup completed successfully.");
                Log("═══════════════════════════════════════════════════════════════════");

                // Save resolved path to config
                _currentConfig.LastBackupPath = resolvedPath ?? "";
                txtLastBackupPath.Text = $"Last backup: {resolvedPath}";
                _configManager.SaveConfiguration(_currentConfig);

                return (true, resolvedPath);
            }
            else
            {
                Log($"{dbName} backup failed.");
                Log("═══════════════════════════════════════════════════════════════════");
                MessageBox.Show($"AxDB backup failed:\n\n{error}",
                    "Backup Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return (false, null);
            }
        }

        private async Task<bool> ExecutePowerShellAsync(string backupFilePath)
        {
            Log("═══════════════════════════════════════════════════════════════════");
            Log("Starting PowerShell script execution...");

            var service = new Services.PowerShellService(Log, LogRaw);
            var (success, error) = await service.ExecuteScriptAsync(
                txtPowerShellScriptPath.Text,
                backupFilePath,
                CancellationToken.None);

            if (success)
            {
                Log("PowerShell script completed successfully.");
                Log("═══════════════════════════════════════════════════════════════════");
                return true;
            }
            else
            {
                Log("PowerShell script execution failed.");
                Log("═══════════════════════════════════════════════════════════════════");
                MessageBox.Show($"PowerShell script failed:\n\n{error}",
                    "PowerShell Script Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
        }

        private async void BtnExecutePowerShell_Click(object? sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(txtPowerShellScriptPath.Text))
            {
                MessageBox.Show("No PowerShell script path specified.", "Information",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            if (string.IsNullOrWhiteSpace(_currentConfig.LastBackupPath))
            {
                MessageBox.Show("No backup has been performed yet. Run a backup first.",
                    "Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            btnExecutePowerShell.Enabled = false;

            try
            {
                SaveConfigurationFromUI();
                _configManager.SaveConfiguration(_currentConfig);
                await ExecutePowerShellAsync(_currentConfig.LastBackupPath);
            }
            finally
            {
                btnExecutePowerShell.Enabled = true;
            }
        }

        private void BtnBrowsePowerShell_Click(object? sender, EventArgs e)
        {
            using var dialog = new OpenFileDialog();
            dialog.Title = "Select PowerShell Script";
            dialog.Filter = "PowerShell Scripts (*.ps1)|*.ps1|All Files (*.*)|*.*";
            dialog.FilterIndex = 1;

            if (!string.IsNullOrWhiteSpace(txtPowerShellScriptPath.Text) &&
                Directory.Exists(Path.GetDirectoryName(txtPowerShellScriptPath.Text)))
            {
                dialog.InitialDirectory = Path.GetDirectoryName(txtPowerShellScriptPath.Text)!;
            }

            if (dialog.ShowDialog() == DialogResult.OK)
            {
                txtPowerShellScriptPath.Text = dialog.FileName;
            }
        }

        private void BtnPowerShellHelp_Click(object? sender, EventArgs e)
        {
            string helpText = @"param(
    [Parameter(Mandatory=$true)]
    [string]$BackupFilePath
)

# Example: Upload backup to network share
# Write-Host ""Copying $BackupFilePath to network storage...""
# Copy-Item -Path $BackupFilePath -Destination ""\\server\share\backups\"" -Force
# Write-Host ""Upload complete.""";

            Clipboard.SetText(helpText);
            MessageBox.Show("Help text copied to clipboard.", "PowerShell Script Help",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        private void BtnCopyToClipboard_Click(object sender, EventArgs e)
        {
            try
            {
                if (_orchestrator == null || _orchestrator.GetTables().Count == 0)
                {
                    MessageBox.Show("No data to copy", "Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                var sb = new System.Text.StringBuilder();

                // Add header row
                var headers = new List<string>();
                foreach (DataGridViewColumn column in dgvTables.Columns)
                {
                    if (column.Visible)
                    {
                        headers.Add(column.HeaderText);
                    }
                }
                sb.AppendLine(string.Join("\t", headers));

                // Add data rows
                foreach (var table in _orchestrator.GetTables())
                {
                    var values = new List<string>();
                    foreach (DataGridViewColumn column in dgvTables.Columns)
                    {
                        if (column.Visible)
                        {
                            string value = column.DataPropertyName switch
                            {
                                "TableName" => table.TableName,
                                "TableId" => table.TableId.ToString(),
                                "StrategyDisplay" => table.StrategyDisplay,
                                "EstimatedSizeMBDisplay" => table.EstimatedSizeMBDisplay,
                                "Tier2RowCountDisplay" => table.Tier2RowCountDisplay,
                                "Tier2SizeGBDisplay" => table.Tier2SizeGBDisplay,
                                "CoverageDisplay" => table.CoverageDisplay,
                                "Status" => table.Status.ToString(),
                                "RecordsFetched" => table.RecordsFetched.ToString("N0"),
                                "MinRecId" => table.MinRecId > 0 ? table.MinRecId.ToString("N0") : "",
                                "FetchTimeDisplay" => table.FetchTimeDisplay,
                                "DeleteTimeDisplay" => table.DeleteTimeDisplay,
                                "InsertTimeDisplay" => table.InsertTimeDisplay,
                                "CompareTimeDisplay" => table.CompareTimeDisplay,
                                "TotalTimeDisplay" => table.TotalTimeDisplay,
                                "UnchangedDisplay" => table.UnchangedDisplay,
                                "ModifiedDisplay" => table.ModifiedDisplay,
                                "NewInTier2Display" => table.NewInTier2Display,
                                "DeletedFromAxDbDisplay" => table.DeletedFromAxDbDisplay,
                                "Error" => table.Error.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ").Replace("\t", " "),
                                _ => ""
                            };
                            values.Add(value);
                        }
                    }
                    sb.AppendLine(string.Join("\t", values));
                }

                Clipboard.SetText(sb.ToString());
                Log($"Copied {_orchestrator.GetTables().Count} rows to clipboard (tab-delimited format for Excel)");
                MessageBox.Show($"Copied {_orchestrator.GetTables().Count} rows to clipboard.\n\nYou can now paste into Excel.",
                    "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error copying to clipboard: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Log($"ERROR copying to clipboard: {ex.Message}");
            }
        }

        private void DgvTables_SelectionChanged(object? sender, EventArgs e)
        {
            UpdateButtonStates();
        }

        private void CopyTableName_Click(object? sender, EventArgs e)
        {
            if (dgvTables.SelectedRows.Count > 0)
            {
                var selectedRow = dgvTables.SelectedRows[0];
                var tableInfo = selectedRow.DataBoundItem as TableInfo;
                if (tableInfo != null && !string.IsNullOrEmpty(tableInfo.TableName))
                {
                    Clipboard.SetText(tableInfo.TableName);
                    Log($"Copied table name to clipboard: {tableInfo.TableName}");
                }
            }
        }

        private void GetSql_Click(object? sender, EventArgs e)
        {
            if (dgvTables.SelectedRows.Count == 0)
            {
                MessageBox.Show("No tables selected", "Information", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var sqlBuilder = new System.Text.StringBuilder();

            foreach (DataGridViewRow row in dgvTables.SelectedRows)
            {
                var tableInfo = row.DataBoundItem as TableInfo;
                if (tableInfo == null)
                    continue;

                sqlBuilder.AppendLine(SqlPreviewBuilder.GenerateSqlForTable(tableInfo, _currentConfig));
                sqlBuilder.AppendLine();
            }

            string sql = sqlBuilder.ToString();
            Clipboard.SetText(sql);

            UpdateStatus("SQL copied to clipboard");
            Log($"Generated and copied SQL for {dgvTables.SelectedRows.Count} table(s) to clipboard");
        }


        private void ExitToolStripMenuItem_Click(object sender, EventArgs e)
        {
            Application.Exit();
        }

        private void OpenConfigFolderToolStripMenuItem_Click(object sender, EventArgs e)
        {
            string configPath = Path.Combine(Application.StartupPath, "Config");
            if (!Directory.Exists(configPath))
            {
                Directory.CreateDirectory(configPath);
            }
            System.Diagnostics.Process.Start("explorer.exe", configPath);
        }

        private async void CheckForUpdatesToolStripMenuItem_Click(object sender, EventArgs e)
        {
            // Disable menu item during check
            checkForUpdatesToolStripMenuItem.Enabled = false;

            try
            {
                // Update status
                UpdateStatus("Checking for updates...");

                var result = await UpdateChecker.CheckForUpdatesAsync();

                if (!result.Success)
                {
                    // Error occurred
                    ShowUpdateCheckError(result.ErrorMessage ?? "Unknown error");
                    return;
                }

                if (result.UpdateAvailable)
                {
                    // New version available
                    ShowUpdateAvailableDialog(result);
                }
                else
                {
                    // Up to date
                    ShowUpToDateDialog(result);
                }
            }
            finally
            {
                checkForUpdatesToolStripMenuItem.Enabled = true;
                UpdateStatus("Ready");
            }
        }

        private void ShowUpdateAvailableDialog(UpdateChecker.UpdateCheckResult result)
        {
            var message = $"A new version is available!\n\n" +
                          $"Current version:  {result.CurrentVersion}\n" +
                          $"Latest version:   {result.LatestVersion}\n\n" +
                          $"Would you like to open the download page?";

            var dialogResult = MessageBox.Show(
                message,
                "Update Available",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Information);

            if (dialogResult == DialogResult.Yes)
            {
                // Open release page in default browser
                var url = result.ReleaseUrl ?? UpdateChecker.GetReleasesPageUrl();
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not open browser: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void ShowUpToDateDialog(UpdateChecker.UpdateCheckResult result)
        {
            MessageBox.Show(
                $"You're up to date!\n\nCurrent version: {result.CurrentVersion}",
                "Check for Updates",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }

        private void ShowUpdateCheckError(string errorMessage)
        {
            var dialogResult = MessageBox.Show(
                $"Could not check for updates.\n\n{errorMessage}\n\nWould you like to open the releases page manually?",
                "Check for Updates",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (dialogResult == DialogResult.Yes)
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = UpdateChecker.GetReleasesPageUrl(),
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not open browser: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }

        private void AboutToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var version = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            var versionString = version != null ? $"{version.Major}.{version.Minor}.{version.Build}.{version.Revision}" : "1.0.0.0";

            using var aboutForm = new Form
            {
                Text = "About",
                Width = 400,
                Height = 250,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            };

            var lblTitle = new Label
            {
                Text = "D365FO Database Sync Tool",
                Font = new Font("Segoe UI", 12F, FontStyle.Bold),
                Left = 20,
                Top = 20,
                Width = 350,
                TextAlign = ContentAlignment.MiddleCenter
            };

            var lblVersion = new Label
            {
                Text = "Version:",
                Left = 20,
                Top = 60,
                Width = 60
            };

            var txtVersion = new TextBox
            {
                Text = versionString,
                Left = 85,
                Top = 57,
                Width = 280,
                ReadOnly = true,
                BorderStyle = BorderStyle.FixedSingle
            };

            var lblCopyright = new Label
            {
                Text = $"Copyright © {DateTime.Now.Year} Denis Trunin",
                Left = 20,
                Top = 95,
                Width = 350,
                TextAlign = ContentAlignment.MiddleCenter
            };

            var linkGitHub = new LinkLabel
            {
                Text = "https://github.com/TrudAX/D365FO-DB-Sync",
                Left = 20,
                Top = 125,
                Width = 350,
                TextAlign = ContentAlignment.MiddleCenter
            };
            linkGitHub.LinkClicked += (s, ev) =>
            {
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "https://github.com/TrudAX/D365FO-DB-Sync",
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Could not open link: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };

            var btnOK = new Button
            {
                Text = "OK",
                Left = 150,
                Top = 160,
                Width = 100,
                DialogResult = DialogResult.OK
            };

            aboutForm.Controls.Add(lblTitle);
            aboutForm.Controls.Add(lblVersion);
            aboutForm.Controls.Add(txtVersion);
            aboutForm.Controls.Add(lblCopyright);
            aboutForm.Controls.Add(linkGitHub);
            aboutForm.Controls.Add(btnOK);
            aboutForm.AcceptButton = btnOK;

            aboutForm.ShowDialog(this);
        }

        private void UnsubscribeOrchestratorEvents()
        {
            if (_orchestrator != null)
            {
                _orchestrator.TablesUpdated -= Orchestrator_TablesUpdated;
                _orchestrator.StatusUpdated -= Orchestrator_StatusUpdated;
                _orchestrator.TimestampsUpdated -= Orchestrator_TimestampsUpdated;
                _orchestrator.MaxRecIdsUpdated -= Orchestrator_MaxRecIdsUpdated;
            }
        }

        private void Orchestrator_TablesUpdated(object? sender, List<TableInfo> tables)
        {
            // Don't update immediately, let the timer handle it
        }

        private void Orchestrator_StatusUpdated(object? sender, string status)
        {
            UpdateStatus(status);
        }

        private void Orchestrator_TimestampsUpdated(object? sender, EventArgs e)
        {
            // Track that timestamps were updated during this execution
            _timestampsUpdatedDuringExecution = true;

            // Save configuration immediately when timestamps are updated
            if (!string.IsNullOrWhiteSpace(_currentConfig.ConfigName))
            {
                try
                {
                    _configManager.SaveConfiguration(_currentConfig);
                    // Don't log here to avoid spamming - only log at the end in ExecuteOperationAsync
                }
                catch (Exception ex)
                {
                    Log($"Warning: Could not auto-save configuration: {ex.Message}");
                }
            }
        }

        private void Orchestrator_MaxRecIdsUpdated(object? sender, EventArgs e)
        {
            // Track that MaxRecIds were updated during this execution (uses same flag as timestamps)
            _timestampsUpdatedDuringExecution = true;

            // Save configuration immediately when MaxRecIds are updated
            if (!string.IsNullOrWhiteSpace(_currentConfig.ConfigName))
            {
                try
                {
                    _configManager.SaveConfiguration(_currentConfig);
                    // Don't log here to avoid spamming - only log at the end in ExecuteOperationAsync
                }
                catch (Exception ex)
                {
                    Log($"Warning: Could not auto-save configuration: {ex.Message}");
                }
            }
        }

        private void UpdateTimer_Tick(object? sender, EventArgs e)
        {
            if (_orchestrator != null)
            {
                UpdateTablesGrid(_orchestrator.GetTables());
            }
        }

        private HashSet<string> GetFailedTableNames()
        {
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_orchestrator == null) return failed;

            foreach (var table in _orchestrator.GetTables()
                         .Where(t => t.Status == TableStatus.FetchError || t.Status == TableStatus.InsertError))
            {
                failed.Add(table.TableName);
            }
            return failed;
        }

        private int CountTables(TableStatus status) =>
            _orchestrator?.GetTables().Count(t => t.Status == status) ?? 0;

        /// <summary>
        /// "Auto retry failed": re-runs the Process Tables code path
        /// (CopyOrchestrator.ProcessTablesAsync) while tables are failed. Process Tables re-applies
        /// the current settings, resets failed tables to Pending and processes them together with
        /// the tables the auto-stop on first failure never started; Inserted tables are not copied
        /// again. Bounded by MaxAutoRetries, stops early when an attempt makes no progress (same
        /// failed tables and no new Inserted table), and never runs after the user pressed Stop.
        /// Runs on the UI thread inside ExecuteOperationAsync, before its finally block.
        /// </summary>
        private async Task AutoRetryFailedTablesAsync()
        {
            var failed = GetFailedTableNames();
            if (failed.Count == 0) return;

            if (_userStopRequested)
            {
                Log($"Auto retry skipped: stopped by user ({failed.Count} failed table(s))");
                return;
            }

            for (int attempt = 1; attempt <= MaxAutoRetries; attempt++)
            {
                var orchestrator = _orchestrator;
                if (orchestrator == null) return;

                int insertedBefore = CountTables(TableStatus.Inserted);
                int pendingBefore = CountTables(TableStatus.Pending);
                Log($"Auto retry {attempt}/{MaxAutoRetries}: {failed.Count} failed table(s) - {string.Join(", ", failed.OrderBy(n => n))}; {pendingBefore} not started - re-running Process Tables");

                // Same check as BtnProcessTables_Click, but logged instead of a blocking dialog
                var duplicates = GetStrategyDuplicates(txtStrategyOverrides.Text);
                if (duplicates.Count > 0)
                {
                    Log($"Auto retry stopped: duplicate tables in Per-Table Strategy ({string.Join(", ", duplicates)}) - fix them, then press Process Tables");
                    break;
                }

                // Apply the current UI settings first, as a Process Tables click does. The
                // timestamp textboxes are refreshed before that, since SaveConfigurationFromUI
                // copies them back into the config and the run that just ended may have written
                // new saved values.
                RefreshTimestampUI();
                SaveConfigurationFromUI();
                await Task.Run(() => orchestrator.ProcessTablesAsync());

                // Same as BtnProcessTables_Click: Process Tables re-applied the current strategy,
                // so the timestamps just written belong to it - stop re-clearing those tables
                foreach (var table in orchestrator.GetTables().Where(t => t.Status == TableStatus.Inserted))
                {
                    _pendingStrategyClears.Remove(table.TableName);
                }

                var stillFailed = GetFailedTableNames();
                int insertedAfter = CountTables(TableStatus.Inserted);
                if (stillFailed.Count == 0)
                {
                    Log($"Auto retry {attempt}/{MaxAutoRetries}: no failed tables left ({insertedAfter - insertedBefore} more table(s) inserted)");
                    break;
                }

                if (_userStopRequested)
                {
                    Log($"Auto retry stopped by user after attempt {attempt}/{MaxAutoRetries}");
                    break;
                }

                if (stillFailed.SetEquals(failed) && insertedAfter <= insertedBefore)
                {
                    Log($"Auto retry gave up after attempt {attempt}/{MaxAutoRetries}: no progress (same failed table(s), no new table inserted)");
                    break;
                }

                if (attempt == MaxAutoRetries)
                {
                    Log($"Auto retry gave up after {MaxAutoRetries} attempts");
                }

                failed = stillFailed;
            }

            // Final state after the last attempt (whatever ended the loop)
            var finalFailed = GetFailedTableNames();
            int finalPending = CountTables(TableStatus.Pending);
            if (finalFailed.Count > 0 || finalPending > 0)
            {
                string failedText = finalFailed.Count > 0
                    ? $"{finalFailed.Count} failed ({string.Join(", ", finalFailed.OrderBy(n => n))})"
                    : "0 failed";
                Log($"Auto retry finished with unprocessed tables: {failedText}, {finalPending} not started (Pending) - fix the failing table(s) and press Process Tables to continue");
            }
        }

        /// <param name="autoRetryFailed">
        /// True for Process Tables / Run All / Retry Failed: when the "Auto retry failed"
        /// checkbox is on, failed tables are retried automatically before the operation counts
        /// as finished (so post-transfer actions in the finally block see the final result).
        /// </param>
        /// <param name="longRun">
        /// True for Process Tables / Run All / Retry Failed: JIT credentials with less than an
        /// hour left are confirmed before such a run starts (see ConfirmJitValidityForRun).
        /// </param>
        private async Task ExecuteOperationAsync(Func<Task> operation, bool autoRetryFailed = false, bool longRun = false)
        {
            // Expired or soon expiring JIT credentials: ask before anything starts
            if (!ConfirmJitValidityForRun(longRun))
                return;

            try
            {
                _isExecuting = true;
                _userStopRequested = false;
                _timestampsUpdatedDuringExecution = false;  // Reset flag before execution

                // Save config from UI before every operation
                SaveConfigurationFromUI();
                _configManager.SaveConfiguration(_currentConfig);

                // A killed load can leave nonclustered indexes disabled; nothing may run until
                // they are back (see CheckDisabledIndexesAsync)
                if (!await CheckDisabledIndexesAsync())
                    return;

                UpdateButtonStates();
                _updateTimer.Start();

                await Task.Run(operation);

                // Still inside the operation: buttons stay disabled, Stop stays enabled
                if (autoRetryFailed && chkAutoRetryFailed.Checked)
                {
                    await AutoRetryFailedTablesAsync();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Log($"ERROR: {ex.Message}");
            }
            finally
            {
                _isExecuting = false;
                _updateTimer.Stop();
                UpdateButtonStates();

                // Final update
                if (_orchestrator != null)
                {
                    UpdateTablesGrid(_orchestrator.GetTables());

                    // Clear memory from completed tables
                    _orchestrator.ClearCompletedTablesMemory();

                    var tables = _orchestrator.GetTables();
                    bool allSucceeded = tables.Count > 0 &&
                        tables.All(t => t.Status == TableStatus.Inserted || t.Status == TableStatus.Excluded);

                    // Auto-execute post-transfer actions if master toggle is enabled
                    if (chkExecutePostTransferActions.Checked && allSucceeded)
                    {
                        // Auto-execute post-transfer SQL scripts if enabled
                        bool postTransferSuccess = true;
                        if (chkExecutePostTransferAuto.Checked &&
                            !string.IsNullOrWhiteSpace(txtPostTransferSql.Text))
                        {
                            Log("Auto-executing post-transfer SQL scripts...");
                            postTransferSuccess = await ExecutePostTransferScriptsAsync();
                        }

                        // Auto-execute backup if enabled and post-transfer scripts succeeded
                        bool backupSuccess = false;
                        if (chkBackupDatabaseEnabled.Checked &&
                            !string.IsNullOrWhiteSpace(txtBackupPath.Text) &&
                            postTransferSuccess)
                        {
                            Log("Auto-executing database backup...");
                            var (bSuccess, _) = await ExecuteBackupAsync();
                            backupSuccess = bSuccess;
                        }

                        // Auto-execute PowerShell if enabled and backup succeeded
                        if (chkPowerShellAutoExecute.Checked &&
                            !string.IsNullOrWhiteSpace(txtPowerShellScriptPath.Text) &&
                            backupSuccess &&
                            !string.IsNullOrWhiteSpace(_currentConfig.LastBackupPath))
                        {
                            Log("Auto-executing PowerShell script...");
                            await ExecutePowerShellAsync(_currentConfig.LastBackupPath);
                        }
                    }
                }

                // Refresh timestamp UI (they may have been updated during processing)
                RefreshTimestampUI();

                // Auto-save configuration only if timestamps were actually updated
                if (_timestampsUpdatedDuringExecution && !string.IsNullOrWhiteSpace(_currentConfig.ConfigName))
                {
                    try
                    {
                        _configManager.SaveConfiguration(_currentConfig);
                        Log($"Configuration auto-saved (timestamps updated)");
                    }
                    catch (Exception ex)
                    {
                        Log($"Warning: Could not auto-save configuration: {ex.Message}");
                    }
                }
            }
        }

        private void InitializeSystemExcludedTables()
        {
            var content = LoadDefaultSection("SystemExcludedTables");
            if (content != null)
            {
                txtSystemExcludedTables.Text = content;
                _currentConfig.SystemExcludedTables = content;
            }
        }

        private void InitializeSystemTablesGroup(string section, TextBox target, Action<string> assignConfig)
        {
            var content = LoadDefaultSection(section);
            if (content != null)
            {
                target.Text = content;
                assignConfig(content);
            }
        }

        private string? LoadDefaultSection(string sectionName)
        {
            var filePath = Helpers.DefaultValuesHelper.GetDefaultFilePath();
            if (!File.Exists(filePath))
                return null;

            return Helpers.DefaultValuesHelper.ReadSection(filePath, sectionName);
        }

        private void BtnInitSystemExcludedTables_Click(object sender, EventArgs e)
        {
            var filePath = Helpers.DefaultValuesHelper.GetDefaultFilePath();
            if (!File.Exists(filePath))
            {
                MessageBox.Show("DefaultValues.ini not found.", "Init", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var content = Helpers.DefaultValuesHelper.ReadSection(filePath, "SystemExcludedTables");
            if (content == null)
            {
                MessageBox.Show("Section [SystemExcludedTables] not found in DefaultValues.ini.", "Init", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var result = MessageBox.Show("Overwrite System Excluded Tables from DefaultValues.ini?", "Init", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result == DialogResult.Yes)
            {
                txtSystemExcludedTables.Text = content;
                _currentConfig.SystemExcludedTables = content;
                Log("System excluded tables initialized from DefaultValues.ini");
            }
        }

        private void BtnInitSystemTables_Click(object sender, EventArgs e)
            => InitSystemTablesFromIni("SystemTables", "System Tables 1", txtSystemTables, v => _currentConfig.SystemTables = v);

        private void BtnInitSystemTables2_Click(object sender, EventArgs e)
            => InitSystemTablesFromIni("SystemTables2", "System Tables 2", txtSystemTables2, v => _currentConfig.SystemTables2 = v);

        private void BtnInitSystemTables3_Click(object sender, EventArgs e)
            => InitSystemTablesFromIni("SystemTables3", "System Tables 3", txtSystemTables3, v => _currentConfig.SystemTables3 = v);

        private void InitSystemTablesFromIni(string section, string label, TextBox target, Action<string> assignConfig)
        {
            var filePath = Helpers.DefaultValuesHelper.GetDefaultFilePath();
            if (!File.Exists(filePath))
            {
                MessageBox.Show("DefaultValues.ini not found.", "Init", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var content = Helpers.DefaultValuesHelper.ReadSection(filePath, section);
            if (content == null)
            {
                MessageBox.Show($"Section [{section}] not found in DefaultValues.ini.", "Init", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var result = MessageBox.Show($"Overwrite {label} from DefaultValues.ini?", "Init", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result == DialogResult.Yes)
            {
                target.Text = content;
                assignConfig(content);
                Log($"{label} initialized from DefaultValues.ini");
            }
        }

        private void BtnInitPostTransferSql_Click(object sender, EventArgs e)
        {
            var filePath = Helpers.DefaultValuesHelper.GetDefaultFilePath();
            if (!File.Exists(filePath))
            {
                MessageBox.Show("DefaultValues.ini not found.", "Init", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var content = Helpers.DefaultValuesHelper.ReadSection(filePath, "PostTransferSql");
            if (content == null)
            {
                MessageBox.Show("Section [PostTransferSql] not found in DefaultValues.ini.", "Init", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            var result = MessageBox.Show("Overwrite Post-Transfer SQL from DefaultValues.ini?", "Init", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (result == DialogResult.Yes)
            {
                txtPostTransferSql.Text = content;
                _currentConfig.PostTransferSqlScripts = content;
                Log("Post-transfer SQL initialized from DefaultValues.ini");
            }
        }

        private void LnkMsDocumentation_LinkClicked(object sender, LinkLabelLinkClickedEventArgs e)
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://learn.microsoft.com/en-us/dynamics365/fin-ops-core/dev-itpro/database/export-database#data-elements-that-arent-exported",
                UseShellExecute = true
            });
        }

        private void BtnCopyTextBox_Click(object? sender, EventArgs e)
        {
            if (sender is Button btn && btn.Tag is TextBox txt && !string.IsNullOrEmpty(txt.Text))
            {
                Clipboard.SetText(txt.Text);
            }
        }

        private void BtnClearTimestamps_Click(object sender, EventArgs e)
        {
            var result = MessageBox.Show(
                "This will clear all stored timestamps and MaxRecIds, disabling optimization until the next successful sync.\n\n" +
                "Are you sure you want to continue?",
                "Clear Timestamps",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (result == DialogResult.Yes)
            {
                ClearAllSavedValues();
            }
        }

        /// <summary>
        /// Clear All on the Saved Values tab: drops every stored timestamp and MaxRecId.
        /// </summary>
        private void ClearAllSavedValues()
        {
            txtTier2Timestamps.Text = string.Empty;
            txtAxDBTimestamps.Text = string.Empty;
            txtMaxTransferredRecIds.Text = string.Empty;
            _currentConfig.Tier2Timestamps = string.Empty;
            _currentConfig.AxDBTimestamps = string.Empty;
            _currentConfig.MaxTransferredRecIds = string.Empty;
            Log("All timestamps and MaxRecIds cleared - optimization will be disabled until next successful sync");
        }

        private bool HasSavedValues()
        {
            return !string.IsNullOrWhiteSpace(txtTier2Timestamps.Text) ||
                   !string.IsNullOrWhiteSpace(txtAxDBTimestamps.Text) ||
                   !string.IsNullOrWhiteSpace(txtMaxTransferredRecIds.Text);
        }

        /// <summary>
        /// "Records to copy" is the default record count for every table without an explicit
        /// strategy line, so a change affects most tables. Saved values would keep them in
        /// INCREMENTAL mode and the new count would not be applied - offer to clear them.
        /// Uses Leave (not ValueChanged) so spinning through values prompts only once.
        /// </summary>
        private void NudDefaultRecordCount_Leave(object? sender, EventArgs e)
        {
            if (Disposing || IsDisposed) return;  // Never prompt while the form is closing

            int newCount = (int)nudDefaultRecordCount.Value;
            int oldCount = _currentConfig.DefaultRecordCount;
            if (newCount == oldCount) return;

            // Accept the new value now so the same edit does not prompt again
            _currentConfig.DefaultRecordCount = newCount;
            Log($"Records to copy changed: {oldCount:N0} -> {newCount:N0}");

            if (newCount < oldCount)
            {
                Log("Fewer records than before - saved values stay valid and are kept");
                return;
            }

            if (!HasSavedValues())
            {
                return;  // Nothing stored - the new count applies as is
            }

            if (_isExecuting)
            {
                Log("Saved values not cleared - an operation is running. Use Clear All on the Saved Values tab afterwards.");
                return;
            }

            var result = MessageBox.Show(
                $"'Records to copy' increased from {oldCount:N0} to {newCount:N0}.\n\n" +
                "Saved values on the Saved Values tab keep tables in INCREMENTAL mode, so the new record " +
                "count will not be applied to them until those values are cleared.\n\n" +
                "Clear all saved values now (Clear All on the Saved Values tab)?",
                "Records To Copy Changed",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Warning);

            if (result == DialogResult.Yes)
            {
                ClearAllSavedValues();
            }
            else
            {
                Log("Saved values kept - the new 'Records to copy' value will not be applied to tables that have saved values");
            }
        }

        private void BtnParseTier2ConnString_Click(object sender, EventArgs e)
        {
            // Prompt user for connection string
            using var form = new Form
            {
                Text = "Parse Connection String",
                Width = 700,
                Height = 310,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            };

            var label = new Label
            {
                Text = "Paste Tier2 connection string (supports two formats):\n" +
                       "Format 1: Server=myserver.database.windows.net;Database=mydb;User Id=myuser;Password=mypass\n" +
                       "Format 2 (three lines from LCS):\n" +
                       "  myserver.database.windows.net\\mydb\n" +
                       "  myuser\n" +
                       "  mypass",
                Left = 20,
                Top = 10,
                Width = 640,
                Height = 110,
                AutoSize = false
            };

            var textBox = new TextBox
            {
                Left = 20,
                Top = 125,
                Width = 640,
                Height = 80,
                Multiline = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false
            };

            var btnOK = new Button
            {
                Text = "Parse",
                Left = 480,
                Top = 215,
                DialogResult = DialogResult.OK
            };

            var btnCancel = new Button
            {
                Text = "Cancel",
                Left = 565,
                Top = 215,
                DialogResult = DialogResult.Cancel
            };

            form.Controls.Add(label);
            form.Controls.Add(textBox);
            form.Controls.Add(btnOK);
            form.Controls.Add(btnCancel);
            form.AcceptButton = btnOK;
            form.CancelButton = btnCancel;

            if (form.ShowDialog() == DialogResult.OK)
            {
                string connectionString = textBox.Text?.Trim() ?? string.Empty;

                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    MessageBox.Show("Connection string cannot be empty.", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return;
                }

                try
                {
                    var parsedData = ConnectionStringHelper.ParseConnectionString(connectionString);

                    if (parsedData.ContainsKey("Server") && parsedData.ContainsKey("Database"))
                    {
                        txtTier2ServerDb.Text = ConnectionStringHelper.FormatServerDatabase(
                            parsedData["Server"], 
                            parsedData["Database"]);
                    }

                    if (parsedData.ContainsKey("User Id"))
                    {
                        txtTier2Username.Text = parsedData["User Id"];
                    }

                    if (parsedData.ContainsKey("Password"))
                    {
                        txtTier2Password.Text = parsedData["Password"];
                    }

                    Log("Tier2 connection string parsed successfully");
                    MessageBox.Show("Connection string parsed successfully!", "Success", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"Error parsing connection string: {ex.Message}", "Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    Log($"ERROR parsing connection string: {ex.Message}");
                }
            }
        }

        private string? PromptForConfigName(string prompt, string defaultValue)
        {
            using var form = new Form
            {
                Text = "Configuration Name",
                Width = 400,
                Height = 150,
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            };

            var label = new Label
            {
                Text = prompt,
                Left = 20,
                Top = 20,
                Width = 350
            };

            var textBox = new TextBox
            {
                Text = defaultValue,
                Left = 20,
                Top = 45,
                Width = 340
            };

            var btnOK = new Button
            {
                Text = "OK",
                Left = 200,
                Top = 75,
                DialogResult = DialogResult.OK
            };

            var btnCancel = new Button
            {
                Text = "Cancel",
                Left = 285,
                Top = 75,
                DialogResult = DialogResult.Cancel
            };

            form.Controls.Add(label);
            form.Controls.Add(textBox);
            form.Controls.Add(btnOK);
            form.Controls.Add(btnCancel);
            form.AcceptButton = btnOK;
            form.CancelButton = btnCancel;

            return form.ShowDialog() == DialogResult.OK ? textBox.Text : null;
        }

        private ListSortDirection _lastSortDirection = ListSortDirection.Ascending;
        private string _lastSortColumn = "TableName";

        private void DgvTables_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.ColumnIndex < 0 || _tablesBindingList.Count == 0)
                return;

            var column = dgvTables.Columns[e.ColumnIndex];
            var columnName = column.DataPropertyName;

            if (string.IsNullOrEmpty(columnName))
                return;

            // Toggle sort direction if clicking same column, otherwise use ascending
            if (_lastSortColumn == columnName)
            {
                _lastSortDirection = _lastSortDirection == ListSortDirection.Ascending
                    ? ListSortDirection.Descending
                    : ListSortDirection.Ascending;
            }
            else
            {
                _lastSortDirection = ListSortDirection.Ascending;
                _lastSortColumn = columnName;
            }

            // Sort the binding list
            SortBindingList(columnName, _lastSortDirection);

            // Update column header to show sort indicator
            foreach (DataGridViewColumn col in dgvTables.Columns)
            {
                col.HeaderCell.SortGlyphDirection = SortOrder.None;
            }

            column.HeaderCell.SortGlyphDirection = _lastSortDirection == ListSortDirection.Ascending
                ? SortOrder.Ascending
                : SortOrder.Descending;
        }

        private void SortBindingList(string propertyName, ListSortDirection direction)
        {
            var items = _tablesBindingList.ToList();

            // Sort based on property name
            IOrderedEnumerable<TableInfo> sortedItems;

            switch (propertyName)
            {
                case "TableName":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.TableName)
                        : items.OrderByDescending(x => x.TableName);
                    break;
                case "TableId":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.TableId)
                        : items.OrderByDescending(x => x.TableId);
                    break;
                case "StrategyDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.StrategyDisplay)
                        : items.OrderByDescending(x => x.StrategyDisplay);
                    break;
                case "EstimatedSizeMBDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.EstimatedSizeMB)
                        : items.OrderByDescending(x => x.EstimatedSizeMB);
                    break;
                case "Tier2RowCountDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.Tier2RowCount)
                        : items.OrderByDescending(x => x.Tier2RowCount);
                    break;
                case "Tier2SizeGBDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.Tier2SizeGB)
                        : items.OrderByDescending(x => x.Tier2SizeGB);
                    break;
                case "CoverageDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.CoverageDisplay)
                        : items.OrderByDescending(x => x.CoverageDisplay);
                    break;
                case "Status":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.Status)
                        : items.OrderByDescending(x => x.Status);
                    break;
                case "RecordsFetched":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.RecordsFetched)
                        : items.OrderByDescending(x => x.RecordsFetched);
                    break;
                case "MinRecId":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.MinRecId)
                        : items.OrderByDescending(x => x.MinRecId);
                    break;
                case "FetchTimeDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.FetchTimeSeconds)
                        : items.OrderByDescending(x => x.FetchTimeSeconds);
                    break;
                case "DeleteTimeDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.DeleteTimeSeconds)
                        : items.OrderByDescending(x => x.DeleteTimeSeconds);
                    break;
                case "InsertTimeDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.InsertTimeSeconds)
                        : items.OrderByDescending(x => x.InsertTimeSeconds);
                    break;
                case "CompareTimeDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.CompareTimeSeconds)
                        : items.OrderByDescending(x => x.CompareTimeSeconds);
                    break;
                case "TotalTimeDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.TotalTimeSeconds)
                        : items.OrderByDescending(x => x.TotalTimeSeconds);
                    break;
                case "UnchangedDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.UnchangedCount)
                        : items.OrderByDescending(x => x.UnchangedCount);
                    break;
                case "ModifiedDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.ModifiedCount)
                        : items.OrderByDescending(x => x.ModifiedCount);
                    break;
                case "NewInTier2Display":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.NewInTier2Count)
                        : items.OrderByDescending(x => x.NewInTier2Count);
                    break;
                case "DeletedFromAxDbDisplay":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.DeletedFromAxDbCount)
                        : items.OrderByDescending(x => x.DeletedFromAxDbCount);
                    break;
                case "Error":
                    sortedItems = direction == ListSortDirection.Ascending
                        ? items.OrderBy(x => x.Error)
                        : items.OrderByDescending(x => x.Error);
                    break;
                default:
                    return; // Unknown property, don't sort
            }

            // Clear and refill the binding list
            _tablesBindingList.RaiseListChangedEvents = false;
            _tablesBindingList.Clear();

            foreach (var item in sortedItems)
            {
                _tablesBindingList.Add(item);
            }

            _tablesBindingList.RaiseListChangedEvents = true;
            _tablesBindingList.ResetBindings();
        }

        /// <summary>
        /// Shows the Copy strategy help in its own window. Same text as the label's tooltip,
        /// but scrollable, resizable and selectable so the examples can be copied out.
        /// </summary>
        private void LblStrategyOverrides_Click(object sender, EventArgs e)
        {
            using var helpForm = new Form
            {
                Text = "Per-Table Strategy - help",
                Width = 900,
                Height = 640,
                MinimumSize = new Size(480, 300),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.Sizable,
                MinimizeBox = false,
                ShowIcon = false
            };

            // Multiline TextBox needs real line breaks - the tooltip text uses bare \n
            var txtHelp = new TextBox
            {
                Text = StrategyHelpText.Replace("\n", Environment.NewLine),
                Multiline = true,
                ReadOnly = true,
                WordWrap = false,
                ScrollBars = ScrollBars.Both,
                Font = new Font("Consolas", 9F),
                BackColor = Color.White,
                BorderStyle = BorderStyle.None,
                Dock = DockStyle.Fill
            };

            var btnClose = new Button
            {
                Text = "Close",
                Width = 100,
                Height = 28,
                DialogResult = DialogResult.OK
            };

            // Dock the button strip first (added last), so the text box fills what is left
            var pnlButtons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom,
                Height = 44,
                FlowDirection = FlowDirection.RightToLeft,
                Padding = new Padding(0, 8, 12, 0)
            };
            pnlButtons.Controls.Add(btnClose);

            helpForm.Controls.Add(txtHelp);
            helpForm.Controls.Add(pnlButtons);
            helpForm.AcceptButton = btnClose;
            helpForm.CancelButton = btnClose;

            // The focused TextBox would otherwise come up with all text selected
            helpForm.Shown += (s, args) =>
            {
                txtHelp.SelectionStart = 0;
                txtHelp.SelectionLength = 0;
            };

            helpForm.ShowDialog(this);
        }

        private void BtnSortStrategies_Click(object sender, EventArgs e)
        {
            var text = txtStrategyOverrides.Text;
            if (string.IsNullOrWhiteSpace(text)) return;

            var sorted = text
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .OrderBy(GetStrategyTableName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            txtStrategyOverrides.Text = string.Join(Environment.NewLine, sorted);

            try
            {
                SaveConfigurationFromUI();
                _configManager.SaveConfiguration(_currentConfig);
            }
            catch (Exception ex)
            {
                Log($"Sort applied but config save failed: {ex.Message}");
            }
        }

        private void BtnClearSavedForStrategy_Click(object sender, EventArgs e)
        {
            if (_isExecuting)
            {
                MessageBox.Show("Cannot clear saved values while an operation is running.",
                    "Operation In Progress", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var tables = GetSelectedStrategyLines()
                .Select(SavedValuesHelper.GetStrategyTableName)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (tables.Count == 0)
            {
                MessageBox.Show("Select one or more lines in Per-Table Strategy first (or place the cursor on a line).",
                    "No Lines Selected", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            var result = MessageBox.Show(
                $"Clear saved timestamps and MaxRecIds for {tables.Count} table(s)?\n\n" +
                string.Join("\n", tables.Take(20)) +
                (tables.Count > 20 ? $"\n... and {tables.Count - 20} more" : "") +
                "\n\nThese tables will be fully re-compared on the next run.",
                "Clear Saved Values", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (result != DialogResult.Yes) return;

            // Pick up any pending UI edits first (this also reports changed strategy lines)
            SaveConfigurationFromUI();

            if (ClearSavedValuesForTables(tables, "requested from Copy strategy") == 0)
            {
                Log($"No saved values stored for the selected table(s): {string.Join(", ", tables)}");
                return;
            }

            try
            {
                _configManager.SaveConfiguration(_currentConfig);
            }
            catch (Exception ex)
            {
                Log($"Saved values cleared but config save failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Strategy lines covered by the current selection in the Per-Table Strategy textbox.
        /// With no selection, the line holding the caret is used.
        /// </summary>
        private List<string> GetSelectedStrategyLines()
        {
            var lines = new List<string>();
            var text = txtStrategyOverrides.Text;
            if (string.IsNullOrWhiteSpace(text)) return lines;

            int start = txtStrategyOverrides.SelectionStart;
            int length = txtStrategyOverrides.SelectionLength;

            int endIndex = length > 0 ? start + length - 1 : start;
            // A selection dragged to the start of the next line ends on the line break -
            // walk back so that line is not treated as selected
            while (endIndex > start && endIndex < text.Length && (text[endIndex] == '\r' || text[endIndex] == '\n'))
            {
                endIndex--;
            }

            int firstLine = txtStrategyOverrides.GetLineFromCharIndex(start);
            int lastLine = txtStrategyOverrides.GetLineFromCharIndex(endIndex);

            var allLines = txtStrategyOverrides.Lines;
            for (int i = firstLine; i <= lastLine && i < allLines.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(allLines[i]))
                    lines.Add(allLines[i]);
            }
            return lines;
        }

        private static string GetStrategyTableName(string line)
        {
            return SavedValuesHelper.GetStrategyTableName(line);
        }

        private static List<string> GetStrategyDuplicates(string text)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return duplicates;
            foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = GetStrategyTableName(line);
                if (!string.IsNullOrEmpty(name) && !seen.Add(name))
                    duplicates.Add(name);
            }
            return duplicates;
        }
    }
}
