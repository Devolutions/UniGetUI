using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;

namespace UniGetUI.PackageEngine.Managers.Generic.PyPI
{
    internal sealed record PyPIKeyringPayload(
        [property: JsonPropertyName("username")] string? Username,
        [property: JsonPropertyName("password")] string? Password
    );

    [JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
    [JsonSerializable(typeof(PyPIKeyringPayload))]
    internal sealed partial class PyPIKeyringJsonContext : JsonSerializerContext;

    /// <summary>
    /// Acquires PyPI index credentials non-interactively through Python's <c>keyring</c> module
    /// (preferred, matching pip) or the <c>keyring</c> CLI on <c>PATH</c>.
    /// </summary>
    internal static class PyPIKeyringClient
    {
        private const int ExitCodeKeyringImportError = 3;

        // Queries keyring.get_credential(service, username) first (which plugins such as
        // artifacts-keyring implement so username can be omitted), falling back to
        // keyring.get_password(service, username) when a username hint is available.
        private const string PythonKeyringScript =
            "import json, sys\n"
            + "try:\n"
            + "    import keyring\n"
            + "except Exception:\n"
            + "    sys.exit(3)\n"
            + "username = sys.argv[1] or None\n"
            + "for service in sys.argv[2:]:\n"
            + "    cred = None\n"
            + "    if hasattr(keyring, 'get_credential'):\n"
            + "        try:\n"
            + "            cred = keyring.get_credential(service, username)\n"
            + "        except Exception:\n"
            + "            cred = None\n"
            + "    if cred is not None and cred.username is not None and cred.password is not None:\n"
            + "        print(json.dumps({'username': cred.username, 'password': cred.password}))\n"
            + "        sys.exit(0)\n"
            + "    if username is not None:\n"
            + "        try:\n"
            + "            pw = keyring.get_password(service, username)\n"
            + "        except Exception:\n"
            + "            pw = None\n"
            + "        if pw is not None:\n"
            + "            print(json.dumps({'username': username, 'password': pw}))\n"
            + "            sys.exit(0)\n";

        internal static TimeSpan KeyringTimeout { get; set; } = TimeSpan.FromSeconds(15);

        internal static Func<Uri, string?, string?, PyPIBasicCredential?>? TEST_KeyringQueryOverride
        {
            get;
            set;
        }

        internal static IReadOnlyList<string> BuildServiceCandidates(Uri indexUri)
        {
            List<string> candidates = [];
            string baseUrl = indexUri.GetComponents(
                UriComponents.SchemeAndServer | UriComponents.Path,
                UriFormat.UriEscaped
            );
            if (!string.IsNullOrEmpty(baseUrl))
                candidates.Add(baseUrl);

            string trimmed = baseUrl.TrimEnd('/');
            if (!string.IsNullOrEmpty(trimmed) && !candidates.Contains(trimmed))
                candidates.Add(trimmed);

            if (
                !string.IsNullOrEmpty(indexUri.Authority)
                && !candidates.Contains(indexUri.Authority)
            )
                candidates.Add(indexUri.Authority);

            return candidates;
        }

        internal static PyPIBasicCredential? TryGetCredential(
            Uri indexUri,
            string? preferredUsername,
            string? pythonExecutablePath
        )
        {
            if (TEST_KeyringQueryOverride is { } overrideFn)
                return overrideFn(indexUri, preferredUsername, pythonExecutablePath);

            IReadOnlyList<string> services = BuildServiceCandidates(indexUri);
            if (services.Count == 0)
                return null;

            if (
                !string.IsNullOrWhiteSpace(pythonExecutablePath)
                && File.Exists(pythonExecutablePath)
            )
            {
                PyPIBasicCredential? fromPython = TryQueryPythonKeyring(
                    pythonExecutablePath,
                    services,
                    preferredUsername
                );
                if (fromPython is not null)
                    return fromPython;
            }

            return TryQueryKeyringCli(services, preferredUsername);
        }

        internal static PyPIBasicCredential? ParseCredentialJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return null;

            try
            {
                PyPIKeyringPayload? payload = JsonSerializer.Deserialize(
                    json.Trim(),
                    PyPIKeyringJsonContext.Default.PyPIKeyringPayload
                );
                if (
                    payload is not null
                    && !string.IsNullOrEmpty(payload.Username)
                    && payload.Password is not null
                )
                    return new PyPIBasicCredential(payload.Username, payload.Password);
            }
            catch (JsonException e)
            {
                Logger.Debug($"PyPI: keyring returned non-JSON credential output: {e.Message}");
            }

            return null;
        }

        private static PyPIBasicCredential? TryQueryPythonKeyring(
            string pythonExecutablePath,
            IReadOnlyList<string> services,
            string? preferredUsername
        )
        {
            List<string> args = ["-c", PythonKeyringScript, preferredUsername ?? ""];
            args.AddRange(services);

            SubprocessResult? result = RunSubprocess(pythonExecutablePath, args, "python keyring");
            if (result is null)
                return null;

            if (result.Value.ExitCode == ExitCodeKeyringImportError)
            {
                Logger.Debug("PyPI: Python keyring module is not installed in the active interpreter");
                return null;
            }

            if (result.Value.ExitCode != 0)
            {
                Logger.Debug(
                    $"PyPI: Python keyring exited with code {result.Value.ExitCode}: {TruncateForLog(result.Value.StdErr)}"
                );
                return null;
            }

            return ParseCredentialJson(result.Value.StdOut);
        }

        private static PyPIBasicCredential? TryQueryKeyringCli(
            IReadOnlyList<string> services,
            string? preferredUsername
        )
        {
            var (found, cliPath) = CoreTools.Which("keyring");
            if (!found || string.IsNullOrWhiteSpace(cliPath))
                return null;

            bool supportsCredsMode = true;
            foreach (string service in services)
            {
                if (supportsCredsMode)
                {
                    List<string> args = ["--mode=creds", "--output=json", "get", service];
                    if (!string.IsNullOrEmpty(preferredUsername))
                        args.Add(preferredUsername);

                    SubprocessResult? result = RunSubprocess(cliPath, args, "keyring CLI");
                    if (result is null)
                        return null;

                    if (result.Value.ExitCode == 0)
                    {
                        PyPIBasicCredential? parsed = ParseCredentialJson(result.Value.StdOut);
                        if (parsed is not null)
                            return parsed;
                        continue;
                    }

                    if (
                        result.Value.StdErr.Contains("--mode", StringComparison.OrdinalIgnoreCase)
                        || result.Value.StdErr.Contains(
                            "unrecognized arguments",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
                    {
                        supportsCredsMode = false;
                    }
                    else
                    {
                        continue;
                    }
                }

                if (!supportsCredsMode && !string.IsNullOrEmpty(preferredUsername))
                {
                    SubprocessResult? legacy = RunSubprocess(
                        cliPath,
                        ["get", service, preferredUsername],
                        "keyring CLI"
                    );
                    if (legacy is { ExitCode: 0 })
                    {
                        string password = legacy.Value.StdOut.TrimEnd('\r', '\n');
                        if (password.Length > 0)
                            return new PyPIBasicCredential(preferredUsername, password);
                    }
                }
            }

            return null;
        }

        internal static void ApplyNonInteractiveEnvironment(
            IDictionary<string, string?> environment
        )
        {
            environment["PYTHONIOENCODING"] = "utf-8";

            if (
                string.IsNullOrEmpty(
                    Environment.GetEnvironmentVariable("ARTIFACTS_KEYRING_NONINTERACTIVE_MODE")
                )
            )
                environment["ARTIFACTS_KEYRING_NONINTERACTIVE_MODE"] = "true";

            if (
                string.IsNullOrEmpty(
                    Environment.GetEnvironmentVariable(
                        "NUGET_CREDENTIALPROVIDER_FORCE_CANSHOWDIALOG_TO"
                    )
                )
            )
                environment["NUGET_CREDENTIALPROVIDER_FORCE_CANSHOWDIALOG_TO"] = "false";

            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_CLI_UI_LANGUAGE")))
                environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        }

        private readonly record struct SubprocessResult(int ExitCode, string StdOut, string StdErr);

        private static SubprocessResult? RunSubprocess(
            string executablePath,
            IReadOnlyList<string> arguments,
            string label
        )
        {
            try
            {
                using Process p = new()
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = executablePath,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    },
                };

                foreach (string arg in arguments)
                    p.StartInfo.ArgumentList.Add(arg);

                ApplyNonInteractiveEnvironment(p.StartInfo.Environment);

                var stopwatch = Stopwatch.StartNew();
                p.Start();
                // Close stdin immediately so any unexpected interactive prompt receives EOF.
                p.StandardInput.Close();

                Task<string> stdOutTask = p.StandardOutput.ReadToEndAsync();
                Task<string> stdErrTask = p.StandardError.ReadToEndAsync();

                int timeoutMs = Math.Max(1, (int)KeyringTimeout.TotalMilliseconds);
                if (!p.WaitForExit(timeoutMs))
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                    }
                    catch
                    {
                        // Process may have exited between WaitForExit and Kill.
                    }

                    Logger.Warn(
                        $"PyPI: {label} timed out after {KeyringTimeout.TotalSeconds:0} seconds"
                    );
                    return null;
                }

                int drainTimeoutMs = Math.Max(1000, timeoutMs - (int)stopwatch.ElapsedMilliseconds);
                if (!Task.WhenAll(stdOutTask, stdErrTask).Wait(drainTimeoutMs))
                {
                    Logger.Warn(
                        $"PyPI: {label} exited but left stdout/stderr open past the timeout"
                    );
                    return null;
                }

                string stdOut = stdOutTask.GetAwaiter().GetResult();
                string stdErr = stdErrTask.GetAwaiter().GetResult();
                return new SubprocessResult(p.ExitCode, stdOut, stdErr);
            }
            catch (Exception e)
            {
                Logger.Debug($"PyPI: failed to run {label}: {e.Message}");
                return null;
            }
        }

        private static string TruncateForLog(string text)
        {
            string trimmed = text.Trim();
            return trimmed.Length <= 240 ? trimmed : trimmed[..240] + "...";
        }
    }
}
