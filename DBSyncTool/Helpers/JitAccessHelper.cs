using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace DBSyncTool.Helpers
{
    /// <summary>
    /// Temporary SQL credentials returned by the Dataverse action
    /// <c>msprov_getfinopssqljitaccessasync</c> (just-in-time database access of a unified
    /// developer / sandbox environment managed in the Power Platform admin center).
    /// </summary>
    public sealed record JitCredentials(
        string Server,
        string Database,
        string Username,
        string Password,
        DateTimeOffset? Expiration,
        string Role,
        string IpAddress);

    /// <summary>
    /// Pure helpers for the "Request JIT" buttons: environment URL validation, request body,
    /// response parsing and error messages. No I/O, so it can be tested without an environment.
    /// The HTTP call and the sign-in live in <see cref="Services.JitAccessService"/>.
    /// </summary>
    public static class JitAccessHelper
    {
        /// <summary>Dataverse Web API action that issues the JIT SQL credentials.</summary>
        public const string ActionName = "msprov_getfinopssqljitaccessasync";

        public const string RoleReader = "Reader";
        public const string RoleWriter = "Writer";

        /// <summary>Appended to a server name returned without a domain.</summary>
        public const string DefaultSqlServerSuffix = ".database.windows.net";

        /// <summary>
        /// Normalizes the Dataverse environment URL to <c>https://host/</c>.
        /// Accepts the URL with or without scheme, path or trailing slash.
        /// Returns null and an error message when the input cannot be used.
        /// </summary>
        public static string? NormalizeEnvironmentUrl(string? input, out string error)
        {
            error = string.Empty;
            string text = (input ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                error = "Enter the environment URL (Power Platform admin center > environment > Environment URL, e.g. https://myenv.crm4.dynamics.com).";
                return null;
            }

            if (!text.Contains("://", StringComparison.Ordinal))
                text = "https://" + text;

            if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                string.IsNullOrEmpty(uri.Host) || !uri.Host.Contains('.'))
            {
                error = $"'{input}' is not a valid environment URL (expected e.g. https://myenv.crm4.dynamics.com).";
                return null;
            }

            if (uri.Host.Contains(".operations.", StringComparison.OrdinalIgnoreCase) ||
                uri.Host.Contains(".axcloud.", StringComparison.OrdinalIgnoreCase))
            {
                error = $"'{uri.Host}' is the finance and operations URL. Enter the Dataverse environment URL instead " +
                        "(Power Platform admin center > environment > Environment URL, e.g. https://myenv.crm4.dynamics.com).";
                return null;
            }

            return $"https://{uri.Host.ToLowerInvariant()}/";
        }

        /// <summary>Web API URL of the JIT action for a normalized environment URL.</summary>
        public static string BuildActionUrl(string normalizedEnvironmentUrl)
            => normalizedEnvironmentUrl.TrimEnd('/') + "/api/data/v9.2/" + ActionName;

        /// <summary>Token scope for the environment's Dataverse Web API.</summary>
        public static string BuildTokenScope(string normalizedEnvironmentUrl)
            => normalizedEnvironmentUrl.TrimEnd('/') + "/.default";

        public static string BuildRequestBody(string clientIpAddress, string role, string reason)
        {
            return JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["sqljitclientipaddress"] = clientIpAddress,
                ["sqljitrole"] = role,
                ["sqljitreason"] = reason
            });
        }

        /// <summary>
        /// Parses the action response. Throws <see cref="InvalidOperationException"/> when a
        /// required value (server, database, username, password) is missing.
        /// </summary>
        public static JitCredentials ParseResponse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string Get(string name)
            {
                foreach (var property in root.EnumerateObject())
                {
                    if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                        return property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.ToString();
                }
                return string.Empty;
            }

            string server = Get("servername");
            string database = Get("databasename");
            string username = Get("sqljitusername");
            string password = Get("sqljitpassword");

            var missing = new List<string>();
            if (server.Length == 0) missing.Add("servername");
            if (database.Length == 0) missing.Add("databasename");
            if (username.Length == 0) missing.Add("sqljitusername");
            if (password.Length == 0) missing.Add("sqljitpassword");
            if (missing.Count > 0)
                throw new InvalidOperationException($"The JIT response does not contain {string.Join(", ", missing)}.");

            DateTimeOffset? expiration = null;
            string expirationText = Get("sqljitexpiration");
            if (DateTimeOffset.TryParse(expirationText, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed))
                expiration = parsed;

            return new JitCredentials(server, database, username, password, expiration,
                Get("sqljitrole"), Get("ipaddress"));
        }

        /// <summary>
        /// Value for the Server\Database field. The server gets the Azure SQL domain when the
        /// response returned a bare server name.
        /// </summary>
        public static string BuildServerDatabase(string server, string database)
        {
            string host = server.Trim();
            if (!host.Contains('.'))
                host += DefaultSqlServerSuffix;
            return $"{host}\\{database.Trim()}";
        }

        /// <summary>
        /// Extracts the message of a Dataverse error body (<c>{"error":{"code":..,"message":..}}</c>);
        /// falls back to the (shortened) raw body.
        /// </summary>
        public static string ExtractErrorMessage(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return "(no response body)";
            try
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("error", out var error))
                {
                    string message = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
                    string code = error.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
                    if (message.Length > 0)
                        return code.Length > 0 ? $"{message} (code {code})" : message;
                }
            }
            catch (JsonException)
            {
                // not JSON - use the raw text
            }
            string text = body.Trim();
            return text.Length > 500 ? text.Substring(0, 500) + "..." : text;
        }

        /// <summary>
        /// Tenant ID from a Dataverse 401 challenge, e.g.
        /// <c>Bearer authorization_uri=https://login.microsoftonline.com/{tenant}/oauth2/authorize, resource_id=...</c>.
        /// Null when the header has no tenant GUID.
        /// </summary>
        public static string? ParseTenantIdFromChallenge(string? wwwAuthenticate)
        {
            if (string.IsNullOrWhiteSpace(wwwAuthenticate))
                return null;
            var match = System.Text.RegularExpressions.Regex.Match(wwwAuthenticate,
                @"authorization_uri\s*=\s*""?https://[^/\s""]+/(?<tenant>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(/|""|,|\s|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["tenant"].Value.ToLowerInvariant() : null;
        }

        /// <summary>
        /// Signed-in account (upn / preferred_username / unique_name / email) and tenant (tid)
        /// read from the payload of a JWT access token, for the log. Empty strings when unknown.
        /// The signature is not checked - this is display information only.
        /// </summary>
        public static (string Account, string TenantId) DescribeAccessToken(string? jwt)
        {
            try
            {
                var parts = (jwt ?? string.Empty).Split('.');
                if (parts.Length < 2)
                    return ("", "");
                string payload = parts[1].Replace('-', '+').Replace('_', '/');
                payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
                using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
                string Claim(string name) =>
                    doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                string account = new[] { "upn", "preferred_username", "unique_name", "email" }
                    .Select(Claim).FirstOrDefault(s => s.Length > 0) ?? "";
                return (account, Claim("tid"));
            }
            catch (Exception ex) when (ex is FormatException or JsonException)
            {
                return ("", "");
            }
        }

        /// <summary>Remaining JIT validity: "11h 58m left", "42m left", "&lt;1m left" or "expired".</summary>
        public static string FormatRemaining(TimeSpan remaining)
        {
            if (remaining <= TimeSpan.Zero)
                return "expired";
            if (remaining < TimeSpan.FromMinutes(1))
                return "<1m left";
            int totalMinutes = (int)remaining.TotalMinutes;   // floor: never shows more than is left
            return totalMinutes >= 60
                ? $"{totalMinutes / 60}h {totalMinutes % 60:00}m left"
                : $"{totalMinutes}m left";
        }

        /// <summary>Minutes before expiry at which the countdown warns (log line, color).</summary>
        public static readonly int[] ExpiryWarningMinutes = { 60, 15 };

        /// <summary>
        /// 0 = fine, 1 = less than 60 min left, 2 = less than 15 min left, 3 = expired.
        /// A warning is logged each time the level rises.
        /// </summary>
        public static int ExpiryLevel(TimeSpan remaining)
        {
            if (remaining <= TimeSpan.Zero)
                return ExpiryWarningMinutes.Length + 1;
            int level = 0;
            foreach (int minutes in ExpiryWarningMinutes)
                if (remaining < TimeSpan.FromMinutes(minutes))
                    level++;
            return level;
        }

        /// <summary>
        /// Remaining JIT validity (minutes) below which starting a long run (Process Tables,
        /// Run All, Retry Failed) asks for confirmation.
        /// </summary>
        public const int MinimumMinutesForLongRun = 60;

        /// <summary>
        /// Remaining JIT validity (minutes) below which a running Process Tables / Retry Failed
        /// replaces the credentials between two tables. All tables in flight finish first (a new
        /// JIT credential revokes the previous login at once, open sessions included), so the
        /// other workers idle until the longest running table is done.
        /// </summary>
        public const int RenewDuringRunBelowMinutes = 60;

        /// <summary>
        /// Minimum time between two renewal attempts for one connection: a failed attempt, or
        /// credentials that are issued with less than the lead time, must not pause the run
        /// before every table.
        /// </summary>
        public const int MinMinutesBetweenRenewals = 15;

        /// <summary>
        /// True when the JIT credentials of a connection should be renewed now, during a run:
        /// they have a known expiry (null = not JIT / entered by hand), less than
        /// <see cref="RenewDuringRunBelowMinutes"/> minutes are left (or they already expired),
        /// and the last attempt is at least <see cref="MinMinutesBetweenRenewals"/> minutes ago.
        /// </summary>
        public static bool ShouldRenewDuringRun(DateTimeOffset? expiration, DateTimeOffset now, DateTimeOffset? lastAttempt)
        {
            if (!expiration.HasValue)
                return false;
            if (lastAttempt.HasValue && now - lastAttempt.Value < TimeSpan.FromMinutes(MinMinutesBetweenRenewals))
                return false;
            return expiration.Value - now < TimeSpan.FromMinutes(RenewDuringRunBelowMinutes);
        }

        /// <summary>
        /// Reason not to start an operation with these JIT credentials, or null when they are
        /// fine: they already expired (any operation), or less than
        /// <see cref="MinimumMinutesForLongRun"/> minutes are left for a long run.
        /// </summary>
        public static string? DescribeRunRisk(string connectionName, DateTimeOffset expiration, DateTimeOffset now, bool longRun)
        {
            var remaining = expiration - now;
            string until = expiration.ToLocalTime().ToString("HH:mm");
            if (remaining <= TimeSpan.Zero)
                return $"{connectionName}: the JIT credentials expired at {until}.";
            if (longRun && remaining < TimeSpan.FromMinutes(MinimumMinutesForLongRun))
                return $"{connectionName}: the JIT credentials are valid for only {FormatRemaining(remaining).Replace(" left", "")} more (until {until}).";
            return null;
        }

        /// <summary>First sentence of an error message (single line, at most <paramref name="maxLength"/> characters), for repeated log lines.</summary>
        public static string FirstSentence(string? message, int maxLength = 160)
        {
            string text = (message ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            int end = text.IndexOf(". ", StringComparison.Ordinal);
            if (end > 0)
                text = text.Substring(0, end + 1);
            return text.Length > maxLength ? text.Substring(0, maxLength) + "..." : text;
        }

        /// <summary>True for a public (routable) IPv4 address - the SQL firewall rule needs one.</summary>
        public static bool IsUsablePublicIpv4(string? text, out string normalized)
        {
            normalized = string.Empty;
            if (!IPAddress.TryParse((text ?? string.Empty).Trim(), out var ip) ||
                ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
                return false;

            byte[] b = ip.GetAddressBytes();
            bool isPrivate = b[0] == 10 ||
                             (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                             (b[0] == 192 && b[1] == 168) ||
                             (b[0] == 169 && b[1] == 254) ||
                             b[0] == 0;
            if (isPrivate)
                return false;

            normalized = ip.ToString();
            return true;
        }
    }
}
