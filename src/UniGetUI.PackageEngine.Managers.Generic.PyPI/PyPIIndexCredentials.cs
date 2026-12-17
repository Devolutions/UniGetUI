using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.ManagerClasses.Classes;

namespace UniGetUI.PackageEngine.Managers.Generic.PyPI
{
    /// <summary>
    /// Resolves and applies Basic authentication for custom PyPI simple indexes using inline URL
    /// credentials, <c>.netrc</c> / <c>_netrc</c>, and 401-triggered non-interactive <c>keyring</c>
    /// lookups with per-index single-flight locking, TTL caching, and same-origin protection.
    /// </summary>
    internal static class PyPIIndexCredentials
    {
        private readonly record struct CachedCredential(
            PyPIBasicCredential Credential,
            DateTimeOffset ExpiresAt
        );

        private static readonly ConcurrentDictionary<string, CachedCredential> _cachedCredentials =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, DateTimeOffset> _failureCooldowns =
            new(StringComparer.OrdinalIgnoreCase);

        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _indexLocks =
            new(StringComparer.OrdinalIgnoreCase);

        internal static TimeSpan CredentialCacheTtl { get; set; } = TimeSpan.FromMinutes(15);

        internal static TimeSpan FailureCooldown { get; set; } = TimeSpan.FromMinutes(2);

        internal static void TEST_ResetState()
        {
            _cachedCredentials.Clear();
            _failureCooldowns.Clear();
            _indexLocks.Clear();
            CredentialCacheTtl = TimeSpan.FromMinutes(15);
            FailureCooldown = TimeSpan.FromMinutes(2);
        }

        internal static bool IsSameOrigin(Uri a, Uri b) =>
            string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
            && a.Port == b.Port;

        internal static void ApplyBasicAuth(
            HttpRequestMessage request,
            Uri indexUri,
            PyPIBasicCredential? credential
        )
        {
            if (credential is not { } cred || request.RequestUri is not { } target)
                return;

            if (!IsSameOrigin(indexUri, target))
                return;

            string raw = cred.Username + ":" + cred.Password;
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(raw))
            );
        }

        internal static (
            PyPIBasicCredential? InlineCredential,
            string? PreferredUsername,
            bool HasInlinePassword
        ) ParseUrlCredentials(Uri indexUri)
        {
            if (string.IsNullOrEmpty(indexUri.UserInfo))
                return (null, null, false);

            string[] parts = indexUri.UserInfo.Split(':', 2);
            string username = Uri.UnescapeDataString(parts[0]);
            if (parts.Length > 1)
            {
                string password = Uri.UnescapeDataString(parts[1]);
                return (new PyPIBasicCredential(username, password), username, true);
            }

            return (new PyPIBasicCredential(username, ""), username, false);
        }

        private static string GetCacheKey(string displayUrl, string? preferredUsername) =>
            string.IsNullOrEmpty(preferredUsername)
                ? displayUrl
                : $"{preferredUsername}\0{displayUrl}";

        internal static (HttpResponseMessage Response, PyPIBasicCredential? AppliedCredential) Send(
            HttpClient client,
            Uri indexUri,
            string displayUrl,
            string acceptHeader,
            TimeSpan responseTimeout,
            string? pythonExecutablePath,
            INativeTaskLogger? logger
        )
        {
            var (inlineCredential, preferredUsername, hasInlinePassword) =
                ParseUrlCredentials(indexUri);
            string cacheKey = GetCacheKey(displayUrl, preferredUsername);

            PyPIBasicCredential? initialCredential;
            bool usedCachedKeyring = false;
            bool allowKeyringOn401;

            if (hasInlinePassword)
            {
                initialCredential = inlineCredential;
                allowKeyringOn401 = false;
            }
            else if (
                PyPINetrc.TryGetCredential(indexUri, preferredUsername) is { } netrcCredential
            )
            {
                initialCredential = netrcCredential;
                allowKeyringOn401 = true;
            }
            else if (TryGetCachedCredential(cacheKey, out PyPIBasicCredential cached))
            {
                initialCredential = cached;
                usedCachedKeyring = true;
                allowKeyringOn401 = true;
            }
            else
            {
                initialCredential = inlineCredential;
                allowKeyringOn401 = true;
            }

            Uri requestUri = new(displayUrl);
            HttpResponseMessage response = SendOnce(
                client,
                indexUri,
                requestUri,
                displayUrl,
                acceptHeader,
                responseTimeout,
                initialCredential
            );

            if (
                response.StatusCode != HttpStatusCode.Unauthorized
                || !allowKeyringOn401
                || string.Equals(
                    displayUrl,
                    PyPIIndexClient.DefaultIndexUrl,
                    StringComparison.OrdinalIgnoreCase
                )
                || !IsSameOrigin(indexUri, requestUri)
            )
            {
                return (response, initialCredential);
            }

            PyPIBasicCredential? retryCredential = AcquireKeyringCredentialOn401(
                indexUri,
                displayUrl,
                cacheKey,
                preferredUsername,
                pythonExecutablePath,
                initialCredential,
                usedCachedKeyring,
                logger
            );

            if (retryCredential is null)
                return (response, initialCredential);

            response.Dispose();

            HttpResponseMessage retryResponse = SendOnce(
                client,
                indexUri,
                requestUri,
                displayUrl,
                acceptHeader,
                responseTimeout,
                retryCredential
            );

            if (retryResponse.StatusCode == HttpStatusCode.Unauthorized)
            {
                InvalidateIfMatching(cacheKey, retryCredential.Value);
                RecordFailureCooldown(
                    cacheKey,
                    $"PyPI: {displayUrl} rejected non-interactive keyring credentials (401 Unauthorized). "
                        + "Sign in interactively with pip/keyring if authentication is required.",
                    logger
                );
            }

            return (retryResponse, retryCredential);
        }

        private static PyPIBasicCredential? AcquireKeyringCredentialOn401(
            Uri indexUri,
            string displayUrl,
            string cacheKey,
            string? preferredUsername,
            string? pythonExecutablePath,
            PyPIBasicCredential? attemptedCredential,
            bool usedCachedKeyring,
            INativeTaskLogger? logger
        )
        {
            SemaphoreSlim gate = _indexLocks.GetOrAdd(cacheKey, static _ => new SemaphoreSlim(1, 1));
            gate.Wait();
            try
            {
                // If another concurrent request already populated or refreshed the cache with a
                // different credential while we waited, reuse it without invoking keyring again.
                if (
                    TryGetCachedCredential(cacheKey, out PyPIBasicCredential concurrent)
                    && concurrent != attemptedCredential
                )
                    return concurrent;

                if (IsInFailureCooldown(cacheKey))
                    return null;

                if (usedCachedKeyring && attemptedCredential is { } stale)
                    InvalidateIfMatching(cacheKey, stale);

                PyPIBasicCredential? acquired = PyPIKeyringClient.TryGetCredential(
                    indexUri,
                    preferredUsername,
                    pythonExecutablePath
                );

                if (acquired is { } fresh && fresh != attemptedCredential)
                {
                    _cachedCredentials[cacheKey] = new CachedCredential(
                        fresh,
                        DateTimeOffset.UtcNow + CredentialCacheTtl
                    );
                    _failureCooldowns.TryRemove(cacheKey, out _);
                    return fresh;
                }

                RecordFailureCooldown(
                    cacheKey,
                    usedCachedKeyring
                        ? $"PyPI: could not refresh non-interactive keyring credentials for {displayUrl} after 401 Unauthorized"
                        : $"PyPI: no non-interactive keyring credentials available for {displayUrl}",
                    logger,
                    asDebug: !usedCachedKeyring
                );
                return null;
            }
            finally
            {
                gate.Release();
            }
        }

        private static HttpResponseMessage SendOnce(
            HttpClient client,
            Uri indexUri,
            Uri requestUri,
            string displayUrl,
            string acceptHeader,
            TimeSpan responseTimeout,
            PyPIBasicCredential? credential
        )
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, requestUri);
            request.Headers.TryAddWithoutValidation("Accept", acceptHeader);
            ApplyBasicAuth(request, indexUri, credential);

            using CancellationTokenSource timeout = new(responseTimeout);
            try
            {
                return client.Send(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    timeout.Token
                );
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"{displayUrl} did not answer within {responseTimeout.TotalSeconds:0} seconds"
                );
            }
        }

        private static bool TryGetCachedCredential(
            string displayUrl,
            out PyPIBasicCredential credential
        )
        {
            if (_cachedCredentials.TryGetValue(displayUrl, out CachedCredential cached))
            {
                if (DateTimeOffset.UtcNow < cached.ExpiresAt)
                {
                    credential = cached.Credential;
                    return true;
                }

                _cachedCredentials.TryRemove(
                    new KeyValuePair<string, CachedCredential>(displayUrl, cached)
                );
            }

            credential = default;
            return false;
        }

        private static void InvalidateIfMatching(
            string displayUrl,
            PyPIBasicCredential credential
        )
        {
            if (
                _cachedCredentials.TryGetValue(displayUrl, out CachedCredential cached)
                && cached.Credential == credential
            )
            {
                _cachedCredentials.TryRemove(
                    new KeyValuePair<string, CachedCredential>(displayUrl, cached)
                );
            }
        }

        private static bool IsInFailureCooldown(string displayUrl)
        {
            if (_failureCooldowns.TryGetValue(displayUrl, out DateTimeOffset until))
            {
                if (DateTimeOffset.UtcNow < until)
                    return true;

                _failureCooldowns.TryRemove(
                    new KeyValuePair<string, DateTimeOffset>(displayUrl, until)
                );
            }

            return false;
        }

        private static void RecordFailureCooldown(
            string displayUrl,
            string message,
            INativeTaskLogger? logger,
            bool asDebug = false
        )
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;
            bool wasInCooldown =
                _failureCooldowns.TryGetValue(displayUrl, out DateTimeOffset existing)
                && now < existing;
            _failureCooldowns[displayUrl] = now + FailureCooldown;

            if (wasInCooldown)
                return;

            if (asDebug)
            {
                Logger.Debug(message);
                return;
            }

            if (logger is not null)
                logger.Log(message);
            else
                Logger.Warn(message);
        }
    }
}
