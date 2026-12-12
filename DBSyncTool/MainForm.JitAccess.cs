using DBSyncTool.Helpers;
using DBSyncTool.Models;
using DBSyncTool.Services;

namespace DBSyncTool
{
    /// <summary>
    /// "Request JIT" buttons on the Connection tab: request just-in-time SQL credentials for
    /// the Tier2 (Reader) and AxDB (Writer) connection from a unified environment managed in
    /// the Power Platform admin center and fill them into the connection fields.
    /// Kept in its own partial class (controls created in code, not in the designer file) so the
    /// feature stays self-contained.
    /// </summary>
    public partial class MainForm
    {
        // Maximum time to wait until new JIT credentials can log in, and the probe interval
        private static readonly TimeSpan JitLoginMaxWait = TimeSpan.FromMinutes(3);
        private static readonly TimeSpan JitLoginProbeInterval = TimeSpan.FromSeconds(10);

        private sealed class JitTarget
        {
            public required string Name { get; init; }          // "Tier2" / "AxDB"
            public required string Role { get; init; }          // Reader / Writer
            public required bool IsAzure { get; init; }         // as the data service builds it
            public required TextBox EnvironmentUrl { get; init; }
            public required Button RequestButton { get; init; }
            public required Label Status { get; init; }
            public required TextBox ServerDatabase { get; init; }
            public required TextBox Username { get; init; }
            public required TextBox Password { get; init; }
            public required Func<int> ConnectionTimeout { get; init; }
            public required Func<ConnectionSettings> SavedSettings { get; init; }  // in _currentConfig
            public CancellationTokenSource? Running { get; set; }

            // Expiry of the JIT credentials and the Username/Password they belong to: the
            // countdown only applies while the fields still hold exactly these values
            public DateTimeOffset? Expiration { get; set; }
            public string JitUsername { get; set; } = string.Empty;
            public string JitPassword { get; set; } = string.Empty;
            public int WarnedLevel { get; set; }                    // JitAccessHelper.ExpiryLevel already logged

            // Automatic renewal during a run (read from worker threads, hence volatile / Ticks):
            // a Request JIT succeeded in this application session, so a token is available
            // without the browser; and when the last renewal was attempted
            private volatile bool _signedInThisSession;
            private long _lastRenewalAttemptTicks;
            public bool SignedInThisSession { get => _signedInThisSession; set => _signedInThisSession = value; }
            public DateTimeOffset? LastRenewalAttempt
            {
                get
                {
                    long ticks = Interlocked.Read(ref _lastRenewalAttemptTicks);
                    return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
                }
                set => Interlocked.Exchange(ref _lastRenewalAttemptTicks, value?.UtcTicks ?? 0);
            }

            public bool HasActiveJit =>
                Expiration.HasValue && Username.Text == JitUsername && Password.Text == JitPassword;
        }

        private JitTarget _jitTier2 = null!;
        private JitTarget _jitAxDb = null!;

        // Countdown of the JIT validity next to the Config dropdown (visible on every tab)
        private Label _lblJitCountdown = null!;
        private System.Windows.Forms.Timer _jitCountdownTimer = null!;

        private const string JitButtonText = "Request JIT";

        // AutoScaleDimensions set in MainForm.Designer.cs (the base of the coordinates below)
        private static readonly SizeF DesignerAutoScaleDimensions = new(7F, 15F);

        private void InitializeJitAccessControls()
        {
            var toolTip = new ToolTip { AutoPopDelay = 30000 };

            // Tier2: free space right of the timeouts
            var txtTier2EnvUrl = new TextBox
            {
                Name = "txtTier2EnvUrl",
                Location = new Point(720, 97),
                Size = new Size(190, 23),
                PlaceholderText = "Environment URL (for JIT)"
            };
            var btnTier2Jit = new Button
            {
                Name = "btnTier2RequestJit",
                Location = new Point(720, 126),
                Size = new Size(90, 25),
                Text = JitButtonText,
                UseVisualStyleBackColor = true
            };
            var lblTier2Jit = new Label
            {
                Name = "lblTier2JitStatus",
                Location = new Point(815, 131),
                AutoSize = true
            };

            // AxDB: below the command timeout
            var lblAxDbEnvUrl = new Label
            {
                Location = new Point(930, 160),
                AutoSize = true,
                Text = "Environment URL:"
            };
            var txtAxDbEnvUrl = new TextBox
            {
                Name = "txtAxDbEnvUrl",
                Location = new Point(1080, 157),
                Size = new Size(180, 23),
                PlaceholderText = "for JIT"
            };
            var btnAxDbJit = new Button
            {
                Name = "btnAxDbRequestJit",
                Location = new Point(1080, 186),
                Size = new Size(90, 25),
                Text = JitButtonText,
                UseVisualStyleBackColor = true
            };
            var lblAxDbJit = new Label
            {
                Name = "lblAxDbJitStatus",
                Location = new Point(1175, 191),
                AutoSize = true
            };

            var jitControls = new Control[]
            {
                txtTier2EnvUrl, btnTier2Jit, lblTier2Jit,
                lblAxDbEnvUrl, txtAxDbEnvUrl, btnAxDbJit, lblAxDbJit
            };
            // The designer controls were already auto-scaled (AutoScaleMode.Font) in
            // InitializeComponent, after which AutoScaleDimensions holds the current values.
            // Scale these by the same factor, relative to the designer's base dimensions, so the
            // designer coordinates above line up on high-DPI displays.
            var scale = new SizeF(
                CurrentAutoScaleDimensions.Width / DesignerAutoScaleDimensions.Width,
                CurrentAutoScaleDimensions.Height / DesignerAutoScaleDimensions.Height);
            foreach (var control in jitControls)
            {
                if (control is Label)
                    control.Location = new Point((int)Math.Round(control.Left * scale.Width), (int)Math.Round(control.Top * scale.Height));
                else
                    control.Scale(scale);
            }
            tabConnection.Controls.AddRange(jitControls);

            // Countdown next to the Config dropdown, so it is visible on every tab
            _lblJitCountdown = new Label
            {
                Name = "lblJitCountdown",
                AutoSize = true,
                Visible = false,
                Font = new Font(Font, FontStyle.Bold)
            };
            _lblJitCountdown.Location = new Point(cmbConfig.Right + (int)Math.Round(20 * scale.Width),
                cmbConfig.Top + (cmbConfig.Height - _lblJitCountdown.PreferredHeight) / 2);
            Controls.Add(_lblJitCountdown);
            _lblJitCountdown.BringToFront();
            toolTip.SetToolTip(_lblJitCountdown,
                "Remaining validity of the JIT SQL credentials (Connection tab > Request JIT).\r\n" +
                "Connections opened with expired credentials fail; request new ones before a long run.");

            _jitCountdownTimer = new System.Windows.Forms.Timer { Interval = 15000 };
            _jitCountdownTimer.Tick += (_, _) => UpdateJitCountdown();
            _jitCountdownTimer.Start();
            FormClosing += (_, _) => _jitCountdownTimer.Stop();

            const string urlHelp =
                "Dataverse URL of the environment, used only by the Request JIT button.\r\n" +
                "Power Platform admin center > Environments > environment > Environment URL,\r\n" +
                "e.g. https://myenv.crm4.dynamics.com (not the ...operations.dynamics.com URL).\r\n" +
                "JIT access exists only for unified environments managed in the Power Platform\r\n" +
                "admin center; for LCS environments request the credentials in LCS.";
            toolTip.SetToolTip(txtTier2EnvUrl, urlHelp);
            toolTip.SetToolTip(txtAxDbEnvUrl, urlHelp);
            toolTip.SetToolTip(lblAxDbEnvUrl, urlHelp);

            const string buttonHelp =
                "Requests just-in-time SQL credentials ({0}) for this connection and fills in\r\n" +
                "Server\\Database, Username and Password, like Visual Studio's\r\n" +
                "'SQL Credentials for Dynamics 365 FinOps...'. The first request opens the browser\r\n" +
                "for the Microsoft Entra sign-in; you need the System administrator role in the\r\n" +
                "environment. The firewall rule is created for this machine's public IPv4 address.\r\n" +
                "A new request invalidates your previous JIT credentials for that environment.\r\n" +
                "Click again while it runs to cancel.";
            toolTip.SetToolTip(btnTier2Jit, string.Format(buttonHelp, "Reader"));
            toolTip.SetToolTip(btnAxDbJit, string.Format(buttonHelp, "Writer"));

            _jitTier2 = new JitTarget
            {
                Name = "Tier2",
                Role = JitAccessHelper.RoleReader,
                IsAzure = true,
                EnvironmentUrl = txtTier2EnvUrl,
                RequestButton = btnTier2Jit,
                Status = lblTier2Jit,
                ServerDatabase = txtTier2ServerDb,
                Username = txtTier2Username,
                Password = txtTier2Password,
                ConnectionTimeout = () => (int)nudTier2ConnTimeout.Value,
                SavedSettings = () => _currentConfig.Tier2Connection
            };
            _jitAxDb = new JitTarget
            {
                Name = "AxDB",
                Role = JitAccessHelper.RoleWriter,
                IsAzure = false,
                EnvironmentUrl = txtAxDbEnvUrl,
                RequestButton = btnAxDbJit,
                Status = lblAxDbJit,
                ServerDatabase = txtAxDbServerDb,
                Username = txtAxDbUsername,
                Password = txtAxDbPassword,
                ConnectionTimeout = () => 15,
                SavedSettings = () => _currentConfig.AxDbConnection
            };

            btnTier2Jit.Click += async (_, _) => await RequestJitAsync(_jitTier2);
            btnAxDbJit.Click += async (_, _) => await RequestJitAsync(_jitAxDb);
        }

        private void LoadJitSettingsIntoUI()
        {
            _jitTier2.EnvironmentUrl.Text = _currentConfig.Tier2Connection.EnvironmentUrl;
            _jitAxDb.EnvironmentUrl.Text = _currentConfig.AxDbConnection.EnvironmentUrl;
            _jitTier2.Status.Text = string.Empty;
            _jitAxDb.Status.Text = string.Empty;
            foreach (var target in new[] { _jitTier2, _jitAxDb })
            {
                var saved = target.SavedSettings();
                SetJitExpiration(target, saved.JitExpiration, saved.Username, saved.Password, logWarnings: false);
            }
        }

        private void SaveJitSettingsFromUI()
        {
            _currentConfig.Tier2Connection.EnvironmentUrl = _jitTier2.EnvironmentUrl.Text.Trim();
            _currentConfig.AxDbConnection.EnvironmentUrl = _jitAxDb.EnvironmentUrl.Text.Trim();
            // The expiry belongs to the JIT credentials only - drop it when they were replaced by hand
            _currentConfig.Tier2Connection.JitExpiration = _jitTier2.HasActiveJit ? _jitTier2.Expiration : null;
            _currentConfig.AxDbConnection.JitExpiration = _jitAxDb.HasActiveJit ? _jitAxDb.Expiration : null;
        }

        /// <summary>
        /// Starts (or clears, with null) the countdown for a connection. The current level is
        /// taken as already warned when <paramref name="logWarnings"/> is false (loading a config).
        /// </summary>
        private void SetJitExpiration(JitTarget target, DateTimeOffset? expiration, string username, string password, bool logWarnings)
        {
            target.Expiration = expiration;
            target.JitUsername = username;
            target.JitPassword = password;
            target.WarnedLevel = expiration.HasValue && !logWarnings
                ? JitAccessHelper.ExpiryLevel(expiration.Value - DateTimeOffset.Now)
                : 0;
            UpdateJitCountdown();
        }

        /// <summary>
        /// Refreshes the countdown (timer tick, every 15 s): the status label of each connection,
        /// the label next to the Config dropdown, and a log warning when less than 60 / 15 minutes
        /// are left or the credentials expired.
        /// </summary>
        private void UpdateJitCountdown()
        {
            if (_lblJitCountdown == null)
                return;

            var parts = new List<string>();
            int worstLevel = 0;
            foreach (var target in new[] { _jitAxDb, _jitTier2 })
            {
                if (!target.HasActiveJit)
                {
                    if (target.Running == null && target.Expiration.HasValue)
                        target.Status.Text = string.Empty;   // credentials replaced by hand
                    continue;
                }

                var expiration = target.Expiration!.Value;
                var remaining = expiration - DateTimeOffset.Now;
                string left = JitAccessHelper.FormatRemaining(remaining);
                string until = expiration.ToLocalTime().ToString("HH:mm");
                int level = JitAccessHelper.ExpiryLevel(remaining);
                worstLevel = Math.Max(worstLevel, level);

                parts.Add(remaining <= TimeSpan.Zero
                    ? $"{target.Name}: expired at {until}"
                    : $"{target.Name}: {left} (until {until})");
                if (target.Running == null)
                {
                    target.Status.Text = left;
                    target.Status.ForeColor = LevelColor(level, SystemColors.ControlText);
                }

                if (level > target.WarnedLevel)
                {
                    target.WarnedLevel = level;
                    Log(level > JitAccessHelper.ExpiryWarningMinutes.Length
                        ? $"[JIT] {target.Name}: WARNING - the JIT credentials expired at {until}; new connections fail. Request new ones (Connection tab > Request JIT) when no operation is running"
                        : $"[JIT] {target.Name}: WARNING - the JIT credentials expire in {left.Replace(" left", "")} (at {until}); request new ones before starting a long run");
                }
            }

            _lblJitCountdown.Visible = parts.Count > 0;
            _lblJitCountdown.Text = "JIT  " + string.Join("   ·   ", parts);
            _lblJitCountdown.ForeColor = LevelColor(worstLevel, Color.SeaGreen);
        }

        private static Color LevelColor(int level, Color normal) => level switch
        {
            0 => normal,
            1 => Color.DarkOrange,
            _ => Color.Firebrick
        };

        /// <summary>
        /// Asked before an operation starts: JIT credentials that already expired (any
        /// operation) or expire within <see cref="JitAccessHelper.MinimumMinutesForLongRun"/>
        /// minutes (long runs: Process Tables, Run All, Retry Failed) can let the run fail
        /// halfway. Returns false when the user decides not to start. Credentials entered by
        /// hand have no known expiry and are not checked.
        /// </summary>
        private bool ConfirmJitValidityForRun(bool longRun)
        {
            var now = DateTimeOffset.Now;
            var risks = new List<string?>();
            foreach (var target in new[] { _jitTier2, _jitAxDb }.Where(target => target.HasActiveJit))
            {
                var expiration = target.Expiration!.Value;
                string? risk = JitAccessHelper.DescribeRunRisk(target.Name, expiration, now, longRun);
                // A long run renews credentials that are still valid by itself (see
                // RenewJitDuringRunAsync) - say so instead of asking
                bool renewable = longRun && expiration > now && CanRenewJitDuringRun(target, target.EnvironmentUrl.Text);
                if (longRun && expiration > now)
                {
                    Log(renewable
                        ? $"[JIT] {target.Name}: credentials valid until {expiration.ToLocalTime():HH:mm} - renewed automatically during the run when less than {JitAccessHelper.RenewDuringRunBelowMinutes} min are left"
                        : $"[JIT] {target.Name}: credentials valid until {expiration.ToLocalTime():HH:mm} - no automatic renewal during the run (needs the environment URL and a Request JIT in this application session)");
                }
                if (risk != null && !renewable)
                    risks.Add(risk);
            }
            if (risks.Count == 0)
                return true;

            foreach (var risk in risks)
                Log($"[JIT] WARNING - {risk}");

            var answer = MessageBox.Show(
                string.Join("\n", risks) + "\n\n" +
                "A run that still needs a connection after the credentials expired fails. " +
                "Request new ones first (Connection tab > Request JIT).\n\nStart anyway?",
                "JIT credentials", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (answer == DialogResult.Yes)
            {
                Log("[JIT] Starting anyway (confirmed by the user)");
                return true;
            }

            Log("[JIT] Operation not started - request new JIT credentials first");
            return false;
        }

        /// <summary>No new credentials while an operation runs: its connections use the current ones.</summary>
        private void UpdateJitButtonStates()
        {
            foreach (var target in new[] { _jitTier2, _jitAxDb })
                target.RequestButton.Enabled = target.Running != null || !_isExecuting;
        }

        /// <summary>
        /// Writes the environment URL and the new credentials of this connection to the
        /// configuration file right away (only these four values: other unsaved edits on the
        /// form are not saved, so no strategy prompts run here). The old JIT password stops
        /// working with the new request, so it must not survive in the file.
        /// </summary>
        private void SaveJitCredentials(JitTarget target, string environmentUrl)
        {
            try
            {
                var saved = target.SavedSettings();
                saved.EnvironmentUrl = environmentUrl;
                saved.ServerDatabase = target.ServerDatabase.Text;
                saved.Username = target.Username.Text;
                saved.Password = target.Password.Text;
                saved.JitExpiration = target.Expiration;
                _configManager.SaveConfiguration(_currentConfig);
                Log($"[JIT] {target.Name}: Environment URL and credentials saved to configuration '{_currentConfig.ConfigName}'");
            }
            catch (Exception ex)
            {
                Log($"[JIT] {target.Name}: WARNING - credentials filled in but the configuration could not be saved ({ex.Message}); use Save");
            }
        }

        private async Task RequestJitAsync(JitTarget target)
        {
            // A second click while the request runs cancels it
            if (target.Running != null)
            {
                target.Running.Cancel();
                return;
            }

            if (_isExecuting)
            {
                MessageBox.Show("New credentials cannot be requested while an operation is running.",
                    "Request JIT", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string? environmentUrl = JitAccessHelper.NormalizeEnvironmentUrl(target.EnvironmentUrl.Text, out string urlError);
            if (environmentUrl == null)
            {
                MessageBox.Show(urlError, $"Request JIT - {target.Name}", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                target.EnvironmentUrl.Focus();
                return;
            }
            target.EnvironmentUrl.Text = environmentUrl.TrimEnd('/');

            using var cts = new CancellationTokenSource();
            target.Running = cts;
            target.RequestButton.Text = "Cancel";
            target.Status.Text = "requesting...";
            string reason = $"DBSyncTool {target.Name} connection ({target.Role})";

            try
            {
                Log("─────────────────────────────────────────────");
                Log($"[JIT] {target.Name}: requesting {target.Role} credentials from {environmentUrl}");

                string ip = await JitAccessService.GetPublicIpv4Async(cts.Token);
                Log($"[JIT] {target.Name}: public IPv4 of this machine (firewall rule): {ip}");

                var credentials = await JitAccessService.RequestAsync(environmentUrl, ip, target.Role, reason, Log, cts.Token);
                target.SignedInThisSession = true;   // a run can now renew these credentials without the browser

                target.ServerDatabase.Text = JitAccessHelper.BuildServerDatabase(credentials.Server, credentials.Database);
                target.Username.Text = credentials.Username;
                target.Password.Text = credentials.Password;

                string expiry = credentials.Expiration.HasValue
                    ? credentials.Expiration.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                    : "unknown";
                Log($"[JIT] {target.Name}: received credentials - server {credentials.Server}, database {credentials.Database}, " +
                    $"user {credentials.Username}, role {(credentials.Role.Length > 0 ? credentials.Role : target.Role)}, " +
                    $"firewall IP {(credentials.IpAddress.Length > 0 ? credentials.IpAddress : ip)}, valid until {expiry} (local time)");
                SetJitExpiration(target, credentials.Expiration, credentials.Username, credentials.Password, logWarnings: true);
                SaveJitCredentials(target, environmentUrl.TrimEnd('/'));

                target.Status.Text = "waiting for login...";
                var probeSettings = new ConnectionSettings
                {
                    ServerDatabase = target.ServerDatabase.Text,
                    Username = credentials.Username,
                    Password = credentials.Password,
                    ConnectionTimeout = Math.Max(target.ConnectionTimeout(), 15)
                };
                var (elapsed, lastError) = await JitAccessService.WaitUntilLoginWorksAsync(
                    probeSettings, target.IsAzure, JitLoginMaxWait, JitLoginProbeInterval, Log, cts.Token);

                if (elapsed.HasValue)
                {
                    Log($"[JIT] {target.Name}: login verified after {elapsed.Value.TotalSeconds:0}s - credentials are ready");
                    target.Status.Text = credentials.Expiration.HasValue ? string.Empty : "ready (expiry unknown)";
                }
                else
                {
                    Log($"[JIT] {target.Name}: WARNING - login still fails after {JitLoginMaxWait.TotalMinutes:0} min ({lastError}). " +
                        "The credentials are filled in; try the connection again later.");
                    target.Status.Text = "login not verified";
                }
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                Log($"[JIT] {target.Name}: cancelled");
                target.Status.Text = "cancelled";
            }
            catch (Exception ex)
            {
                string message = ex is Azure.Identity.AuthenticationFailedException
                    ? $"Sign-in failed: {ex.Message}"
                    : ex.Message;
                Log($"[JIT] {target.Name}: ERROR - {message}");
                target.Status.Text = "failed";
                MessageBox.Show(message, $"Request JIT - {target.Name}", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                target.Running = null;
                target.RequestButton.Text = JitButtonText;
                UpdateJitButtonStates();
                if (target.Status.Text.Length == 0)
                    UpdateJitCountdown();   // success: show the countdown in the status label
            }
        }

        // ---- Automatic renewal during a run ----

        /// <summary>
        /// Lets Process Tables / Retry Failed of this orchestrator replace JIT credentials that
        /// are about to expire: the orchestrator pauses between two tables (the tables in
        /// flight finish first, because a new JIT credential revokes the previous login at once,
        /// open sessions included),
        /// calls <see cref="RenewJitDuringRunAsync"/> and reconnects with the new credentials.
        /// </summary>
        private void AttachJitRenewal(CopyOrchestrator orchestrator)
        {
            orchestrator.CredentialRenewalDue = () =>
            {
                var now = DateTimeOffset.Now;
                return IsJitRenewalDue(_jitTier2, now) || IsJitRenewalDue(_jitAxDb, now);
            };
            orchestrator.RenewCredentialsAsync = RenewJitDuringRunAsync;
        }

        /// <summary>
        /// Renewal without the browser is possible for a connection whose credentials came
        /// from a Request JIT in this application session (so a sign-in token is cached) and
        /// that has an environment URL.
        /// </summary>
        private static bool CanRenewJitDuringRun(JitTarget target, string environmentUrl) =>
            target.SignedInThisSession && !string.IsNullOrWhiteSpace(environmentUrl);

        /// <summary>
        /// Called from worker threads: reads only the saved configuration (the operation saved
        /// the form into it when it started; JitExpiration is null there for credentials that
        /// were entered by hand), never a control.
        /// </summary>
        private bool IsJitRenewalDue(JitTarget target, DateTimeOffset now)
        {
            var saved = target.SavedSettings();
            return CanRenewJitDuringRun(target, saved.EnvironmentUrl) &&
                   JitAccessHelper.ShouldRenewDuringRun(saved.JitExpiration, now, target.LastRenewalAttempt);
        }

        /// <summary>
        /// Requests new credentials for every connection that is due, silently (sign-in of this
        /// session; the browser never opens during a run). Called by the orchestrator while no
        /// table is in flight. Writes them to the configuration (the orchestrator rebuilds its
        /// data services from it), the configuration file and the form, then waits until the
        /// new login works. Never throws for a failed renewal: the run continues with the
        /// credentials it has and the next attempt follows after
        /// <see cref="JitAccessHelper.MinMinutesBetweenRenewals"/> minutes.
        /// </summary>
        private async Task RenewJitDuringRunAsync(CancellationToken cancellationToken)
        {
            foreach (var target in new[] { _jitTier2, _jitAxDb })
            {
                var now = DateTimeOffset.Now;
                if (!IsJitRenewalDue(target, now))
                    continue;
                target.LastRenewalAttempt = now;

                var saved = target.SavedSettings();
                string validUntil = saved.JitExpiration!.Value.ToLocalTime().ToString("HH:mm");
                try
                {
                    string? environmentUrl = JitAccessHelper.NormalizeEnvironmentUrl(saved.EnvironmentUrl, out string urlError);
                    if (environmentUrl == null)
                        throw new InvalidOperationException(urlError);

                    Log("─────────────────────────────────────────────");
                    Log($"[JIT] {target.Name}: credentials expire at {validUntil} - requesting new {target.Role} credentials from {environmentUrl} (automatic renewal, the run is paused)");

                    string ip = await JitAccessService.GetPublicIpv4Async(cancellationToken);
                    var credentials = await JitAccessService.RequestAsync(
                        environmentUrl, ip, target.Role, $"DBSyncTool {target.Name} connection ({target.Role})",
                        Log, cancellationToken, interactive: false);

                    // From here on the old credentials no longer work: configuration first
                    saved.ServerDatabase = JitAccessHelper.BuildServerDatabase(credentials.Server, credentials.Database);
                    saved.Username = credentials.Username;
                    saved.Password = credentials.Password;
                    saved.JitExpiration = credentials.Expiration;
                    try
                    {
                        _configManager.SaveConfiguration(_currentConfig);
                    }
                    catch (Exception ex)
                    {
                        Log($"[JIT] {target.Name}: WARNING - the new credentials could not be saved to the configuration file ({ex.Message})");
                    }
                    RunOnUiThread(() =>
                    {
                        target.ServerDatabase.Text = saved.ServerDatabase;
                        target.Username.Text = credentials.Username;
                        target.Password.Text = credentials.Password;
                        SetJitExpiration(target, credentials.Expiration, credentials.Username, credentials.Password, logWarnings: true);
                    });

                    string expiry = credentials.Expiration.HasValue
                        ? credentials.Expiration.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                        : "unknown";
                    Log($"[JIT] {target.Name}: received new credentials - user {credentials.Username}, firewall IP " +
                        $"{(credentials.IpAddress.Length > 0 ? credentials.IpAddress : ip)}, valid until {expiry} (local time)");

                    var probeSettings = new ConnectionSettings
                    {
                        ServerDatabase = saved.ServerDatabase,
                        Username = credentials.Username,
                        Password = credentials.Password,
                        ConnectionTimeout = Math.Max(saved.ConnectionTimeout, 15)
                    };
                    var (elapsed, lastError) = await JitAccessService.WaitUntilLoginWorksAsync(
                        probeSettings, target.IsAzure, JitLoginMaxWait, JitLoginProbeInterval, Log, cancellationToken);
                    Log(elapsed.HasValue
                        ? $"[JIT] {target.Name}: login verified after {elapsed.Value.TotalSeconds:0}s - the run continues with the new credentials"
                        : $"[JIT] {target.Name}: WARNING - login with the new credentials still fails after {JitLoginMaxWait.TotalMinutes:0} min ({lastError}); the run continues and may fail");
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;   // Stop / auto-stop
                }
                catch (JitAccessService.SignInRequiredException)
                {
                    target.SignedInThisSession = false;   // no further attempts in this run
                    Log($"[JIT] {target.Name}: WARNING - automatic renewal needs a browser sign-in, which is not done during a run. " +
                        $"The run continues with the current credentials (valid until {validUntil}); use Request JIT before the next run");
                }
                catch (Exception ex)
                {
                    Log($"[JIT] {target.Name}: WARNING - automatic renewal failed ({JitAccessHelper.FirstSentence(ex.Message)}). " +
                        $"The run continues with the current credentials (valid until {validUntil}); next attempt in {JitAccessHelper.MinMinutesBetweenRenewals} min");
                }
            }
        }

        private void RunOnUiThread(Action action)
        {
            try
            {
                if (InvokeRequired)
                    Invoke(action);
                else
                    action();
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // The form is closing
            }
        }
    }
}
