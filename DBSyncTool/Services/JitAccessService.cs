using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using Azure.Core;
using Azure.Identity;
using DBSyncTool.Helpers;
using DBSyncTool.Models;
using Microsoft.Data.SqlClient;

namespace DBSyncTool.Services
{
    /// <summary>
    /// Requests just-in-time (JIT) SQL credentials for a unified developer / sandbox environment
    /// managed in the Power Platform admin center, the same way the Visual Studio dialog
    /// "SQL Credentials for Dynamics 365 FinOps..." does: POST to the environment's Dataverse
    /// Web API action <c>msprov_getfinopssqljitaccessasync</c> with the client IP, role and reason.
    /// Not available for environments managed in Lifecycle Services (LCS).
    /// </summary>
    public static class JitAccessService
    {
        // One credential per tenant for the application session: after the first browser sign-in
        // to a tenant, later requests (other environment of that tenant, Tier2 and AxDB) get their
        // token silently from its cache.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TokenCredential> Credentials =
            new(StringComparer.OrdinalIgnoreCase);

        private const string DefaultTenant = "organizations";

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };

        // IPv4 only: the JIT firewall rule takes an IPv4 address
        private static readonly string[] PublicIpServices =
        {
            "https://api.ipify.org",
            "https://ipv4.icanhazip.com"
        };

        /// <summary>Public IPv4 address of this machine, as seen by the internet.</summary>
        public static async Task<string> GetPublicIpv4Async(CancellationToken cancellationToken)
        {
            var errors = new List<string>();
            foreach (string url in PublicIpServices)
            {
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(15));
                    string text = await Http.GetStringAsync(url, cts.Token);
                    if (JitAccessHelper.IsUsablePublicIpv4(text, out string ip))
                        return ip;
                    errors.Add($"{url}: unexpected answer '{text.Trim()}'");
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    errors.Add($"{url}: {ex.Message}");
                }
            }
            throw new InvalidOperationException("Could not determine the public IPv4 address of this machine: " +
                                                string.Join("; ", errors));
        }

        /// <summary>
        /// Tenant of the environment, from the 401 challenge Dataverse returns for a request with
        /// an empty bearer token. Signing in to that tenant (instead of the account's home
        /// tenant) is what makes guest accounts work. Null when it cannot be determined.
        /// </summary>
        public static async Task<string?> DiscoverTenantIdAsync(string normalizedEnvironmentUrl, CancellationToken cancellationToken)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, normalizedEnvironmentUrl.TrimEnd('/') + "/api/data/v9.2/");
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer");
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(TimeSpan.FromSeconds(30));
                using var response = await Http.SendAsync(request, cts.Token);
                // Raw values: the typed WwwAuthenticate collection drops this header, because
                // Dataverse sends the authorization_uri unquoted (not a valid HTTP token)
                if (response.Headers.TryGetValues("WWW-Authenticate", out var challenges))
                {
                    foreach (string challenge in challenges)
                    {
                        string? tenant = JitAccessHelper.ParseTenantIdFromChallenge(challenge);
                        if (tenant != null)
                            return tenant;
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }
            return null;
        }

        // DisableAutomaticAuthentication: GetToken never opens the browser by itself; it throws
        // AuthenticationRequiredException instead, and the interactive request then calls
        // AuthenticateAsync. This is what lets a renewal during a run stay silent.
        private static InteractiveBrowserCredential GetCredential(string tenant) =>
            (InteractiveBrowserCredential)Credentials.GetOrAdd(tenant, t => new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions
            {
                TenantId = t,
                DisableAutomaticAuthentication = true
            }));

        /// <summary>
        /// Thrown by a silent request (<c>interactive: false</c>) when a token is only available
        /// through a browser sign-in: no sign-in in this application session yet, or it expired.
        /// </summary>
        public sealed class SignInRequiredException : Exception
        {
            public SignInRequiredException(Exception inner)
                : base("A Microsoft Entra sign-in in the browser is required (no sign-in in this application session, or it expired).", inner) { }
        }

        /// <summary>
        /// Requests new JIT credentials. With <paramref name="interactive"/> it may open the
        /// browser for the Microsoft Entra sign-in (first call of the session per tenant);
        /// without it (renewal during a run) only the sign-in of this session is used and a
        /// <see cref="SignInRequiredException"/> is thrown when that is not enough.
        /// A new credential invalidates the user's previous JIT credential for the same environment.
        /// </summary>
        public static async Task<JitCredentials> RequestAsync(
            string normalizedEnvironmentUrl, string clientIpAddress, string role, string reason,
            Action<string> log, CancellationToken cancellationToken, bool interactive = true)
        {
            string? tenant = await DiscoverTenantIdAsync(normalizedEnvironmentUrl, cancellationToken);
            string how = interactive
                ? "(the browser opens for the first request of the session)"
                : "(silently, with the sign-in of this session)";
            log(tenant != null
                ? $"[JIT] Environment tenant: {tenant} - signing in to this tenant {how}"
                : $"[JIT] Environment tenant could not be determined - signing in to the account's home tenant {how}");

            var credential = GetCredential(tenant ?? DefaultTenant);
            var context = new TokenRequestContext(new[] { JitAccessHelper.BuildTokenScope(normalizedEnvironmentUrl) });
            AccessToken token;
            try
            {
                token = await credential.GetTokenAsync(context, cancellationToken);
            }
            catch (AuthenticationRequiredException ex)
            {
                if (!interactive)
                    throw new SignInRequiredException(ex);
                await credential.AuthenticateAsync(context, cancellationToken);
                token = await credential.GetTokenAsync(context, cancellationToken);
            }
            var (account, tokenTenant) = JitAccessHelper.DescribeAccessToken(token.Token);
            log($"[JIT] Signed in as {(account.Length > 0 ? account : "(unknown account)")}, tenant {(tokenTenant.Length > 0 ? tokenTenant : "(unknown)")}; " +
                $"calling {JitAccessHelper.ActionName}");

            using var request = new HttpRequestMessage(HttpMethod.Post, JitAccessHelper.BuildActionUrl(normalizedEnvironmentUrl));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.Add("OData-MaxVersion", "4.0");
            request.Headers.Add("OData-Version", "4.0");
            request.Content = new StringContent(
                JitAccessHelper.BuildRequestBody(clientIpAddress, role, reason), Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string hint = response.StatusCode switch
                {
                    System.Net.HttpStatusCode.NotFound =>
                        " - the action does not exist in this environment (only unified environments managed in the Power Platform admin center offer JIT access; check the environment URL)",
                    System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden =>
                        " - the signed-in account (see log) must be a user of this environment with the System administrator role",
                    _ => ""
                };
                throw new InvalidOperationException(
                    $"JIT request failed: HTTP {(int)response.StatusCode} {response.ReasonPhrase}: " +
                    JitAccessHelper.ExtractErrorMessage(body) + hint);
            }

            return JitAccessHelper.ParseResponse(body);
        }

        /// <summary>
        /// Waits until the new credentials can log in (the backend needs some time to create
        /// the login and the firewall rule). Tries every <paramref name="interval"/> up to
        /// <paramref name="maxWait"/>. Returns the elapsed time, or null when it never worked;
        /// <paramref name="lastError"/> holds the last login error.
        /// </summary>
        public static async Task<(TimeSpan? Elapsed, string LastError)> WaitUntilLoginWorksAsync(
            ConnectionSettings settings, bool isAzure, TimeSpan maxWait, TimeSpan interval,
            Action<string> log, CancellationToken cancellationToken)
        {
            var builder = new SqlConnectionStringBuilder(settings.BuildConnectionString(isAzure))
            {
                Pooling = false,           // do not keep failed logins in a pool
                ConnectTimeout = 15
            };
            var stopwatch = Stopwatch.StartNew();
            string lastError = string.Empty;
            int attempt = 0;
            while (true)
            {
                attempt++;
                try
                {
                    await using var connection = new SqlConnection(builder.ConnectionString);
                    await connection.OpenAsync(cancellationToken);
                    await using var command = new SqlCommand("SELECT 1", connection);
                    await command.ExecuteScalarAsync(cancellationToken);
                    return (stopwatch.Elapsed, string.Empty);
                }
                catch (SqlException ex)
                {
                    lastError = $"SqlException {ex.Number}: {ex.Message}";
                }

                if (stopwatch.Elapsed + interval > maxWait)
                    return (null, lastError);

                log($"[JIT] Login not possible yet (attempt {attempt}: {JitAccessHelper.FirstSentence(lastError)}) - retrying in {interval.TotalSeconds:0}s");
                await Task.Delay(interval, cancellationToken);
            }
        }
    }
}
