using System.Buffers;
using System.Collections;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using UniGetUI.Core.Classes;
using UniGetUI.Core.Data;
using UniGetUI.Core.Language;
using UniGetUI.Core.Logging;
using UniGetUI.Core.SettingsEngine;
using UniGetUI.PackageEngine.Enums;
#if WINDOWS
using Windows.Networking.Connectivity;
#endif

namespace UniGetUI.Core.Tools
{
    public static class CoreTools
    {
        public static HttpClientHandler GenericHttpClientParameters
        {
            get
            {
                Uri? proxyUri = null;
                IWebProxy? proxy = null;
                ICredentials? creds = null;

                if (Settings.Get(Settings.K.EnableProxy))
                    proxyUri = Settings.GetProxyUrl();
                if (Settings.Get(Settings.K.EnableProxyAuth))
                    creds = Settings.GetProxyCredentials();
                if (proxyUri is not null)
                    proxy = new WebProxy() { Address = proxyUri, Credentials = creds };

                return new()
                {
                    AutomaticDecompression = DecompressionMethods.All,
                    AllowAutoRedirect = true,
                    UseProxy = (proxy is not null),
                    Proxy = proxy,
                };
            }
        }

        private static LanguageEngine LanguageEngine = new();

        static CoreTools()
        {
            LoadStaticTranslation();
        }

        /// <summary>
        /// Translate a string to the current language
        /// </summary>
        /// <param name="text">The string to translate</param>
        /// <returns>The translated string if available, the original string otherwise</returns>
        public static string Translate(string text)
        {
            return LanguageEngine.Translate(text);
        }

        public static string Translate(string text, Dictionary<string, object?> dict)
        {
            return LanguageEngine.Translate(text, dict);
        }

        public static string Translate(string text, params object[] values)
        {
            Dictionary<string, object?> dict = [];
            foreach ((object item, int index) in values.Select((item, index) => (item, index)))
            {
                dict.Add(index.ToString(), item);
            }

            return Translate(text, dict);
        }

        public static void ReloadLanguageEngineInstance(string ForceLanguage = "")
        {
            LanguageEngine = new LanguageEngine(ForceLanguage);
            LoadStaticTranslation();
        }

        /// <summary>
        /// Splits a translated string at the first sentence boundary so it renders on two
        /// readable lines. Handles both Latin (". ") and CJK ("。") separators. Strings that
        /// already contain a translator-provided line break are returned unchanged.
        /// </summary>
        public static string FormatAsTwoLines(string text)
        {
            if (text.Contains('\n'))
                return text;

            var idx = text.IndexOf(". ", StringComparison.Ordinal);
            if (idx >= 0)
                return text[..(idx + 1)] + "\n" + text[(idx + 2)..];
            idx = text.IndexOf('。');
            if (idx >= 0 && idx < text.Length - 1)
                return text[..(idx + 1)] + "\n" + text[(idx + 1)..];
            return text;
        }

        /// <summary>
        /// Translates a string into the operating system's UI language, independently of the
        /// language currently selected in UniGetUI. Used for the "System language" entry of the
        /// language selector so it appears in the language it would actually resolve to.
        /// Falls back to the current app language if the system language cannot be loaded.
        /// </summary>
        public static string TranslateInSystemLanguage(string text)
        {
            try
            {
                string systemLocale = CultureInfo.CurrentUICulture.ToString().Replace("-", "_");
                if (string.IsNullOrWhiteSpace(systemLocale))
                    systemLocale = "en";

                return new LanguageEngine(systemLocale).Translate(text);
            }
            catch (Exception ex)
            {
                Logger.Warn("Could not translate string into the system language; falling back to the app language");
                Logger.Warn(ex);
                return Translate(text);
            }
        }

        private static void LoadStaticTranslation()
        {
            string localScopeName = CoreTools.Translate("User | Local");
            string globalScopeName = CoreTools.Translate("Machine | Global");

            CommonTranslations.ScopeNames[PackageScope.Local] = localScopeName;
            CommonTranslations.ScopeNames[PackageScope.Global] = globalScopeName;

            CommonTranslations.InvertedScopeNames.Clear();
            CommonTranslations.InvertedScopeNames.Add(globalScopeName, PackageScope.Global);
            CommonTranslations.InvertedScopeNames.Add(localScopeName, PackageScope.Local);
        }

        /// <summary>
        /// Dummy function to capture the strings that need to be translated but the translation is handled by a custom widget
        /// </summary>
        public static string AutoTranslated(string text)
        {
            return text;
        }

        /// <summary>
        /// Launches the self executable on a new process and kills the current process
        /// </summary>
        public static void RelaunchProcess()
        {
            Logger.Debug("Launching process: " + CoreData.UniGetUIExecutableFile);
            if (!TryScheduleRelaunchAfterExit())
            {
                return;
            }

            Logger.Warn("About to kill process");
            Environment.Exit(0);
        }

        /// <summary>
        /// Starts the helper that relaunches UniGetUI once this process exits. Returns false, and
        /// logs why, when the helper could not be started; the caller should then keep running.
        /// </summary>
        public static bool TryScheduleRelaunchAfterExit(
            string? executablePath = null,
            IReadOnlyList<string>? arguments = null
        )
        {
            executablePath ??= CoreData.UniGetUIExecutableFile;
            ProcessStartInfo startInfo = CreateRelaunchStartInfo(
                Environment.ProcessId,
                executablePath,
                arguments
            );
            Logger.Debug($"Scheduling a relaunch of {executablePath} through {startInfo.FileName}");
            return TryStartRelaunchHelper(startInfo);
        }

        internal static bool TryStartRelaunchHelper(ProcessStartInfo startInfo)
        {
            try
            {
                using var process = Process.Start(startInfo);
                return process is not null;
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
            {
                Logger.Error($"Could not start the relaunch helper {startInfo.FileName}:");
                Logger.Error(ex);
                return false;
            }
        }

        /// <summary>
        /// Builds the detached process that waits for <paramref name="currentProcessId"/> to exit and
        /// then starts <paramref name="executablePath"/>: PowerShell on Windows, a /bin/sh helper
        /// elsewhere (the same shape the self-updater uses), which opens the .app bundle on macOS.
        /// </summary>
        internal static ProcessStartInfo CreateRelaunchStartInfo(
            int currentProcessId,
            string executablePath,
            IReadOnlyList<string>? arguments = null
        )
        {
            arguments ??= [];
            if (OperatingSystem.IsWindows())
            {
                string escapedExecutablePath = executablePath.Replace("'", "''");
                string command =
                    $"Wait-Process -Id {currentProcessId}; Start-Process -FilePath '{escapedExecutablePath}'";

                if (arguments.Count == 0)
                {
                    return new ProcessStartInfo
                    {
                        FileName = "powershell.exe",
                        Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{command}\"",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                }

                string argumentLine = string.Join(" ", arguments.Select(EscapeCommandLineArgument));
                command += $" -ArgumentList '{argumentLine.Replace("'", "''")}'";
                return new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments =
                        "-NoProfile -WindowStyle Hidden -EncodedCommand "
                        + Convert.ToBase64String(Encoding.Unicode.GetBytes(command)),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
            }

            // Positional arguments ($1=pid, $2=executable, $3=bundle or empty) keep the paths out of
            // the script text. The wait has no cap, like Wait-Process on Windows: launching while the
            // old process is alive would hand off to it through the single-instance guard and exit.
            // If open rejects the bundle, the executable is started directly.
            const string script = """
                pid="$1"; exe="$2"; bundle="$3"; shift 3
                while kill -0 "$pid" 2>/dev/null; do sleep 0.2; done
                if [ -n "$bundle" ]; then
                  /usr/bin/open -na "$bundle" --args "$@" || "$exe" "$@" >/dev/null 2>&1 &
                else
                  "$exe" "$@" >/dev/null 2>&1 &
                fi
                """;

            var startInfo = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add(script);
            startInfo.ArgumentList.Add("sh");
            startInfo.ArgumentList.Add(currentProcessId.ToString(CultureInfo.InvariantCulture));
            startInfo.ArgumentList.Add(executablePath);
            startInfo.ArgumentList.Add(
                OperatingSystem.IsMacOS() ? FindAppBundle(executablePath) ?? "" : ""
            );
            foreach (string argument in arguments)
                startInfo.ArgumentList.Add(argument);
            return startInfo;
        }

        /// <summary>
        /// Returns the .app bundle that contains <paramref name="executablePath"/>, or null when the
        /// executable is not inside one.
        /// </summary>
        internal static string? FindAppBundle(string executablePath)
        {
            for (
                string? directory = Path.GetDirectoryName(executablePath);
                directory is not null;
                directory = Path.GetDirectoryName(directory)
            )
            {
                if (Path.GetFileName(directory).EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                {
                    return directory;
                }
            }

            return null;
        }

        /// <summary>
        /// Finds an executable in path and returns its location
        /// </summary>
        /// <param name="command">The executable alias to find</param>
        /// <returns>A tuple containing: a boolean that represents whether the path was found or not; the path to the file if found.</returns>
        public static async Task<Tuple<bool, string>> WhichAsync(string command)
        {
            return await Task.Run(() => Which(command));
        }

        public static List<string> WhichMultiple(string command, bool updateEnv = true)
        {
            command = command.Replace(";", "").Replace("&", "").Trim();
            Logger.Debug($"Begin \"which\" search for command {command}");

            _ = updateEnv;

            if (string.IsNullOrWhiteSpace(command))
            {
                Logger.ImportantInfo($"Command {command} was not found on the system");
                return [];
            }

            string pathValue = GetSearchPath();

            List<string> lines = FindExecutableMatches(command, pathValue);
            if (lines.Count is 0)
            {
                Logger.ImportantInfo($"Command {command} was not found on the system");
                return [];
            }

            Logger.Debug(
                $"Command {command} was found on {lines[0]} (with {lines.Count - 1} more occurrences)"
            );
            return lines;
        }

        public static Tuple<bool, string> Which(string command, bool updateEnv = true)
        {
            var paths = WhichMultiple(command, updateEnv);
            return new(paths.Any(), paths.Any() ? paths[0] : "");
        }

        /// <summary>
        /// Formats a given package id as a name, capitalizing words and replacing separators with spaces
        /// </summary>
        /// <param name="name">A string containing the Id of a package</param>
        /// <returns>The formatted string</returns>
        public static string FormatAsName(string name)
        {
            name = name.Replace(".install", "")
                .Replace(".portable", "")
                .Replace("-", " ")
                .Replace("_", " ")
                .Split("/")[^1]
                .Split(":")[0];
            string newName = "";
            for (int i = 0; i < name.Length; i++)
            {
                if (
                    i == 0
                    || name[i - 1] == ' '
                    || name[i - 1] == '[' /* for vcpkg options */
                )
                {
                    newName += name[i].ToString().ToUpper();
                }
                else
                {
                    newName += name[i];
                }
            }

            newName = newName.Replace(" [", "[").Replace("[", " [");
            return newName;
        }

        /// <summary>
        /// Generates a random string composed of alphanumeric characters and numbers
        /// </summary>
        /// <param name="length">The length of the string</param>
        /// <returns>A string</returns>
        public static string RandomString(int length)
        {
            Random random = new();
            const string pool = "abcdefghijklmnopqrstuvwxyz0123456789";
            IEnumerable<char> chars = Enumerable
                .Range(0, length)
                .Select(_ => pool[random.Next(0, pool.Length)]);
            return new string(chars.ToArray());
        }

        /// <summary>
        /// Launches a .bat or .cmd file for the given filename
        /// </summary>
        /// <param name="path">The path of the batch file</param>
        /// <param name="WindowTitle">The title of the window</param>
        /// <param name="RunAsAdmin">Whether the batch file should be launched elevated or not</param>
        public static async Task LaunchBatchFile(
            string path,
            string WindowTitle = "",
            bool RunAsAdmin = false
        )
        {
            try
            {
                using Process p = new();
                if (OperatingSystem.IsWindows())
                {
                    p.StartInfo.FileName = "cmd.exe";
                    p.StartInfo.Arguments = "/C start \"" + WindowTitle + "\" \"" + path + "\"";
                    p.StartInfo.UseShellExecute = true;
                    p.StartInfo.Verb = RunAsAdmin ? "runas" : "";
                }
                else
                {
                    p.StartInfo.FileName = "/bin/sh";
                    p.StartInfo.ArgumentList.Add(path);
                    p.StartInfo.UseShellExecute = false;
                }

                p.StartInfo.CreateNoWindow = true;
                p.Start();
                await p.WaitForExitAsync();
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
            }
        }

        /// <summary>
        /// Checks whether the current process has administrator privileges
        /// </summary>
        /// <returns>True if the process has administrator privileges</returns>
        public static bool IsAdministrator()
        {
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    return string.Equals(Environment.UserName, "root", StringComparison.Ordinal);
                }

                return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(
                    WindowsBuiltInRole.Administrator
                );
            }
            catch (Exception e)
            {
                Logger.Warn("Could not check if user is administrator");
                Logger.Warn(e);
                return false;
            }
        }

        /// <summary>
        /// Checks whether the current process is running inside an MSIX package (Store / sideloaded).
        /// </summary>
        /// <returns>True when packaged, false when running unpackaged or on a non-Windows platform.</returns>
        public static bool IsPackagedApp()
        {
            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                int len = 0;
                int rc = GetCurrentPackageFullName(ref len, IntPtr.Zero);
                return rc != APPMODEL_ERROR_NO_PACKAGE;
            }
            catch
            {
                return false;
            }
        }

        private const int APPMODEL_ERROR_NO_PACKAGE = 15700;

        [DllImport("kernel32.dll", SetLastError = false)]
        private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, IntPtr packageFullName);

        public static Task<long> GetFileSizeAsLongAsync(Uri? url) =>
            Task.Run(() => GetFileSizeAsLong(url));

        public static long GetFileSizeAsLong(Uri? url)
        {
            if (url is null)
                return 0;

            if (url.IsFile)
            {
                Logger.Warn(
                    $"Refusing to measure the file system address {url}: this helper answers "
                        + "for network addresses only, and its callers take the address from "
                        + "package metadata"
                );
                return 0;
            }

            try
            {
                using HttpClient client = new(CoreTools.GenericHttpClientParameters);
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                using HttpResponseMessage response = client.Send(request);
                return response.Content.Headers.ContentLength ?? 0;
            }
            catch (Exception e)
            {
                Logger.Warn($"Could not load file size for url={url}");
                Logger.Warn(e);
            }

            return 0;
        }

        public static string GetFileName(Uri url)
        {
            try
            {
                if (url.IsFile)
                    return Path.GetFileName(url.LocalPath);

                var handler = CoreTools.GenericHttpClientParameters;
                handler.AllowAutoRedirect = false;
                using HttpClient client = new(handler);
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                using HttpResponseMessage response = client.Send(request);

                if (
                    response.StatusCode
                    is HttpStatusCode.Moved
                    or HttpStatusCode.Redirect
                    or HttpStatusCode.RedirectMethod
                    or HttpStatusCode.TemporaryRedirect
                    or HttpStatusCode.PermanentRedirect
                )
                {
                    return GetFileName(
                        response.Headers.Location
                        ?? throw new HttpRequestException(
                            "A redirect code was returned but no new location was given"
                        )
                    );
                }

                return response.Content.Headers.ContentDisposition?.FileName
                       ?? Path.GetFileName(url.LocalPath);
            }
            catch (Exception e)
            {
                Logger.Warn($"Failed to retrieve file name for URL: {url}");
                Logger.Warn(e);
                return string.Empty;
            }
        }

        public static Task<string> GetFileNameAsync(Uri url) => Task.Run(() => GetFileName(url));

        public struct Version : IComparable, IComparable<Version>, IEquatable<Version>
        {
            public static readonly Version Null = new(-1, -1, -1, -1);

            public readonly BigInteger Major;
            public readonly BigInteger Minor;
            public readonly BigInteger Patch;
            public readonly BigInteger Remainder;

            /// <summary>
            /// Segments past the fourth, with trailing zeroes trimmed so that equal versions
            /// always carry an identical array. Null when the version has four segments or fewer.
            /// These are compared too, so that versions differing only past the fourth segment
            /// (e.g. a build revision on a four-part version: 1.2.3.4_1 vs 1.2.3.4_2) order
            /// correctly instead of collapsing into Remainder.
            /// </summary>
            private readonly BigInteger[]? _extraSegments;

            public Version(
                BigInteger major,
                BigInteger minor = default,
                BigInteger patch = default,
                BigInteger remainder = default
            )
                : this(major, minor, patch, remainder, null) { }

            private Version(
                BigInteger major,
                BigInteger minor,
                BigInteger patch,
                BigInteger remainder,
                BigInteger[]? extraSegments
            )
            {
                Major = major;
                Minor = minor;
                Patch = patch;
                Remainder = remainder;
                _extraSegments = extraSegments;
            }

            /// <summary>
            /// Builds a Version from an arbitrary number of segments. Segments past the fourth are
            /// retained for comparison rather than being folded into Remainder.
            /// </summary>
            internal static Version FromSegments(IReadOnlyList<BigInteger> segments)
            {
                int count = segments.Count;
                while (count > 4 && segments[count - 1] == 0)
                    count--;

                BigInteger[]? extra = null;
                if (count > 4)
                {
                    extra = new BigInteger[count - 4];
                    for (int i = 4; i < count; i++)
                        extra[i - 4] = segments[i];
                }

                return new Version(
                    Segment(segments, 0),
                    Segment(segments, 1),
                    Segment(segments, 2),
                    Segment(segments, 3),
                    extra
                );

                static BigInteger Segment(IReadOnlyList<BigInteger> values, int index) =>
                    index < values.Count ? values[index] : BigInteger.Zero;
            }

            private BigInteger ExtraSegment(int index) =>
                _extraSegments is not null && index < _extraSegments.Length
                    ? _extraSegments[index]
                    : BigInteger.Zero;

            public int CompareTo(object? other_) => other_ is Version other ? CompareTo(other) : 0;

            public int CompareTo(Version other)
            {
                int major = Major.CompareTo(other.Major);
                if (major != 0)
                    return major;

                int minor = Minor.CompareTo(other.Minor);
                if (minor != 0)
                    return minor;

                int patch = Patch.CompareTo(other.Patch);
                if (patch != 0)
                    return patch;

                int remainder = Remainder.CompareTo(other.Remainder);
                if (remainder != 0)
                    return remainder;

                int extraCount = Math.Max(
                    _extraSegments?.Length ?? 0,
                    other._extraSegments?.Length ?? 0
                );
                for (int i = 0; i < extraCount; i++)
                {
                    int extra = ExtraSegment(i).CompareTo(other.ExtraSegment(i));
                    if (extra != 0)
                        return extra;
                }

                return 0;
            }

            /// <summary>
            /// The 1-based position of the most significant segment that differs from
            /// <paramref name="other"/>, or 0 when both versions are equal. Differences past the
            /// fourth segment all report 4, as they are the least significant change there is.
            /// </summary>
            public int FirstDifferingComponent(Version other)
            {
                if (Major != other.Major) return 1;
                if (Minor != other.Minor) return 2;
                if (Patch != other.Patch) return 3;
                if (Remainder != other.Remainder) return 4;
                return CompareTo(other) == 0 ? 0 : 4;
            }

            public static bool operator ==(Version left, Version right) =>
                left.CompareTo(right) == 0;

            public static bool operator !=(Version left, Version right) =>
                left.CompareTo(right) != 0;

            public static bool operator >=(Version left, Version right) =>
                left.CompareTo(right) >= 0;

            public static bool operator <=(Version left, Version right) =>
                left.CompareTo(right) <= 0;

            public static bool operator >(Version left, Version right) => left.CompareTo(right) > 0;

            public static bool operator <(Version left, Version right) => left.CompareTo(right) < 0;

            public bool Equals(Version other) => CompareTo(other) == 0;

            public override bool Equals(object? obj) => obj is Version other && Equals(other);

            public override int GetHashCode()
            {
                // Trailing zeroes are trimmed from _extraSegments, so equal versions hash equally.
                HashCode hash = new();
                hash.Add(Major);
                hash.Add(Minor);
                hash.Add(Patch);
                hash.Add(Remainder);
                foreach (BigInteger segment in _extraSegments ?? [])
                    hash.Add(segment);
                return hash.ToHashCode();
            }
        }

        /// <summary>
        /// Converts a string into a double floating-point number.
        /// </summary>
        /// <param name="version">Any string</param>
        /// <returns>The best approximation of the string as a Version</returns>
        public static Version VersionStringToStruct(string version)
        {
            try
            {
                // '_' is a segment separator too: package managers use it to append a build
                // revision to an upstream version (e.g. Homebrew's `18.4_1`). Without it, the
                // revision digits get concatenated into the previous segment (18.41), which
                // compares as greater than later upstream releases (18.6) and hides updates.
                char[] separators = ['.', '-', '/', '#', '_'];

                // The ambiguity check below deliberately does NOT split on '_', so that a version
                // whose underscore introduces a pre-release tag rather than a numeric revision
                // ("2.0.0_rc1") keeps reporting as unknown, exactly as it did before '_' became a
                // separator. Parsing it instead would rank the pre-release above the final release
                // and hide the 2.0.0_rc1 -> 2.0.0 update. A numeric revision ("18.4_1") still
                // passes, because '_' is neither a digit nor a letter and so trips no flag.
                char[] ambiguityCheckSeparators = ['.', '-', '/', '#'];

                string[] segments = version.Split(
                    ambiguityCheckSeparators,
                    StringSplitOptions.RemoveEmptyEntries
                );
                foreach (var segment in segments)
                {
                    bool seenDigit = false;
                    bool seenLetterAfterDigit = false;
                    bool seenDigitAfterLetter = false;
                    foreach (char c in segment)
                    {
                        if (char.IsDigit(c))
                        {
                            if (seenLetterAfterDigit)
                                seenDigitAfterLetter = true;
                            seenDigit = true;
                        }
                        else if (char.IsLetter(c) && seenDigit)
                        {
                            seenLetterAfterDigit = true;
                        }
                    }

                    if (seenDigit && seenLetterAfterDigit && seenDigitAfterLetter)
                    {
                        Logger.Warn(
                            $"Version string {version} appears to contain non-numeric characters within a numeric segment and will be treated as unknown");
                        return CoreTools.Version.Null;
                    }
                }

                // Collect every segment rather than capping at four. Capping used to append the
                // surplus digits to the fourth segment, which inflated it: 1.2.3.4_1 became
                // 1.2.3.41 and so compared as greater than the newer 1.2.3.5, hiding the update.
                List<BigInteger> numbers = [];
                StringBuilder digits = new();
                bool gapInSegment = false;
                bool spliced = false;
                bool first = true;

                foreach (char c in version)
                {
                    if (char.IsDigit(c))
                    {
                        spliced |= gapInSegment;
                        digits.Append(c);
                    }
                    else if (!first && separators.Contains(c))
                    {
                        numbers.Add(ParseVersionSegment(digits.ToString(), spliced));
                        digits.Clear();
                        gapInSegment = false;
                        spliced = false;
                    }
                    else if (digits.Length > 0)
                    {
                        gapInSegment = true;
                    }
                    first = false;
                }

                numbers.Add(ParseVersionSegment(digits.ToString(), spliced));
                return Version.FromSegments(numbers);
            }
            catch
            {
                Logger.Warn($"Failed to parse version {version} to float");
                return CoreTools.Version.Null;
            }
        }

        private static BigInteger ParseVersionSegment(string digits, bool spliced)
        {
            if (spliced)
                return int.TryParse(digits, out int small) ? small : BigInteger.Zero;

            if (long.TryParse(digits, out long value))
                return value;

            return BigInteger.TryParse(
                digits,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out BigInteger large
            )
                ? large
                : BigInteger.Zero;
        }

        /// <summary>The version without a leading numeric epoch: "1:2.4" (dpkg, rpm, MacPorts) or "1!2.4" (PEP 440).</summary>
        public static string WithoutEpoch(string version)
        {
            int epoch = version.IndexOfAny([':', '!']);
            return epoch > 0 && !version.AsSpan(0, epoch).ContainsAnyExceptInRange('0', '9')
                ? version[(epoch + 1)..]
                : version;
        }

        public static BigInteger? GetMajorVersion(string version)
        {
            ReadOnlySpan<char> text = version.AsSpan().Trim().TrimStart("<>= ");
            int epoch = text.IndexOfAny(':', '!');
            if (epoch > 0 && !text[..epoch].ContainsAnyExceptInRange('0', '9'))
                text = text[(epoch + 1)..];
            if (text.Length > 1 && text[0] is 'v' or 'V' && char.IsAsciiDigit(text[1]))
                text = text[1..];

            int end = text.IndexOfAnyExceptInRange('0', '9');
            ReadOnlySpan<char> digits = end < 0 ? text : text[..end];
            if (digits.IsEmpty)
                return null;
            return BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        }

        public static BigInteger? MajorVersionOf(string version)
        {
            Version parsed = VersionStringToStruct(version);
            return parsed != Version.Null && version.AsSpan().ContainsAnyInRange('0', '9')
                ? parsed.Major
                : GetMajorVersion(version);
        }

        public static System.Version NormalizeVersionForComparison(System.Version version)
        {
            return version.Revision >= 0
                ? new System.Version(version.Major, version.Minor, version.Build)
                : version;
        }

        /// <summary>
        /// Returns the query that can be safely passed as a command-line parameter
        /// </summary>
        /// <param name="query">The query to make safe</param>
        /// <returns>The safe version of the query</returns>
        public static string EnsureSafeQueryString(string query)
        {
            StringBuilder builder = new();
            foreach (char character in query)
            {
                if (char.IsControl(character))
                    continue;

                if (
                    character
                    is ';'
                        or '&'
                        or '|'
                        or '>'
                        or '<'
                        or '%'
                        or '"'
                        or '~'
                        or '?'
                        or '\''
                        or '\\'
                        or '`'
                        or '$'
                        or '('
                        or ')'
                        or '{'
                        or '}'
                        or '['
                        or ']'
                        or '#'
                        or '!'
                        or '^'
                )
                    continue;

                builder.Append(character);
            }

            return builder.ToString();
        }

        /// <summary>
        /// Returns null if the string is empty
        /// </summary>
        /// <param name="value">The string to check</param>
        /// <returns>a string? instance</returns>
        public static string? GetStringOrNull(string? value)
        {
            if (value == "")
            {
                return null;
            }

            return value;
        }

        /// <summary>
        /// Returns a new Uri if the string is not empty. Returns null otherwise
        /// </summary>
        /// <param name="url">The null, empty or valid string</param>
        /// <returns>an Uri? instance</returns>
        public static Uri? GetUriOrNull(string? url)
        {
            if (url is "" or null)
            {
                return null;
            }

            return new Uri(url);
        }

        // Grants every process the right to set the foreground window, bypassing the
        // foreground lock so a UAC consent prompt can surface in front. ASFW_ANY = -1.
        private const int ASFW_ANY = -1;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        /// <summary>
        /// Windows: hand our foreground rights to the imminent UAC consent prompt so it surfaces
        /// in front instead of only flashing the taskbar (#5146). Windows decides whether we
        /// still hold that privilege and grants nothing once another app owns the foreground.
        /// Either way this only ever lets the consent UI come forward; it never activates our
        /// own window, so a minimized UniGetUI stays minimized (#5102). No-op elsewhere.
        /// Must be called immediately before launching the elevator.
        /// </summary>
        public static void PrepareForegroundForElevation()
        {
            if (!OperatingSystem.IsWindows())
                return;

            AllowSetForegroundWindow(ASFW_ANY);
        }

        /// <summary>
        /// Enables GSudo cache for the current process
        /// </summary>
        private static readonly SemaphoreSlim _uacCacheLock = new(1, 1);

        private static bool _uacCacheHeld;

        private static long _uacCacheGeneration;

        public static long UACCacheGeneration => Interlocked.Read(ref _uacCacheGeneration);

        /// <returns>False when sudo refused or was not given the password, so asking it again
        /// would only show another prompt; true otherwise.</returns>
        public static async Task<bool> CacheUACForCurrentProcess(
            CancellationToken cancellationToken = default
        )
        {
            if (Settings.Get(Settings.K.ProhibitElevation))
            {
                Logger.Error(
                    "Elevation is prohibited, CacheUACForCurrentProcess() call will be ignored"
                );
                return true;
            }

            var elevatorName = Path.GetFileName(CoreData.ElevatorPath);

            // pkexec prompts on every invocation and has no caching protocol.
            if (elevatorName == "pkexec")
                return true;

            bool isSessionCache = elevatorName != "sudo";
            bool validated = true;

            // Another operation's prompt may hold the lock for as long as it stays unanswered.
            await _uacCacheLock.WaitAsync(cancellationToken);
            try
            {
                if (isSessionCache && _uacCacheHeld)
                {
                    if (await ProbeElevationCacheAsync() is not ElevationCacheState.Unavailable)
                        return true;

                    Logger.Warn(
                        "The administrator rights cache is no longer reachable, it will be requested again"
                    );
                    _uacCacheHeld = false;
                    _elevationCacheWaitTimedOut = false;
                    Interlocked.Increment(ref _uacCacheGeneration);
                }

                Logger.Info("Caching admin rights for process id " + Environment.ProcessId);

                // sudo: -v validates/extends the cached timestamp.
                // Prepend -A only when the SUDO_ASKPASS helper is configured.
                // gsudo / UniGetUI Elevator.exe: use the gsudo cache protocol.
                string cacheArgs = elevatorName == "sudo"
                    ? (CoreData.ElevatorArgs.Contains("-A") ? "-Av" : "-v")
                    : "cache on --pid " + Environment.ProcessId + " -d 1";

                using Process p = new()
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = CoreData.ElevatorPath,
                        Arguments = cacheArgs,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    },
                };

                // When admin-rights caching is enabled, the UAC consent prompt is raised here.
                // Surface it in front instead of letting it flash unnoticed in the taskbar (#5146).
                PrepareForegroundForElevation();

                p.Start();

                // Canceling the operation closes the prompt, which is all this process is doing.
                using CancellationTokenRegistration closePrompt = cancellationToken.Register(() =>
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or AggregateException)
                    {
                    }
                });

                Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                Task<string> stderr = p.StandardError.ReadToEndAsync();
                await Task.WhenAll(stdout, stderr);
                await p.WaitForExitAsync();

                string output = string
                    .Join(
                        Environment.NewLine,
                        new[] { stdout.Result, stderr.Result }.Where(line =>
                            !string.IsNullOrWhiteSpace(line)
                        )
                    )
                    .Trim();

                if (p.ExitCode != 0)
                {
                    _uacCacheHeld = false;
                    validated = isSessionCache;
                    Logger.Error(
                        $"The elevator could not cache administrator rights (exit code {p.ExitCode}). "
                            + "Every operation that requires elevation will ask for consent separately."
                    );
                    if (output.Length > 0)
                        Logger.Error(output);
                }
                else if (
                    isSessionCache
                    && await WaitForElevationCacheAsync() is ElevationCacheState.Unavailable
                )
                {
                    _uacCacheHeld = false;
                    Logger.Error(
                        "The elevator reported success but no administrator rights cache became "
                            + $"reachable for process id {Environment.ProcessId}. Every operation "
                            + "that requires elevation will ask for consent separately."
                    );
                    if (output.Length > 0)
                        Logger.Error(output);
                }
                else
                {
                    _uacCacheHeld = true;
                    Interlocked.Increment(ref _uacCacheGeneration);

                    Logger.Info(
                        $"The elevator cached administrator rights for process id {Environment.ProcessId}"
                    );
                    if (output.Length > 0)
                        Logger.Info(output);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Failed to cache administrator rights for the current process");
                Logger.Error(ex);
            }
            finally
            {
                _uacCacheLock.Release();
            }

            return validated;
        }

        private enum ElevationCacheState
        {
            Available,
            Unavailable,
            Unknown,
        }

        private static bool _elevationCacheProbeUnsupported;

        private static bool _elevationCacheProbeFailureLogged;

        private static bool _elevationCacheWaitTimedOut;

        private static async Task<ElevationCacheState> WaitForElevationCacheAsync()
        {
            ElevationCacheState state = await ProbeElevationCacheAsync();

            if (_elevationCacheWaitTimedOut)
                return state;

            int[] retryDelays = [250, 500, 1000, 2000, 4000];

            foreach (int delay in retryDelays)
            {
                if (state is not ElevationCacheState.Unavailable)
                    return state;

                await Task.Delay(delay);
                state = await ProbeElevationCacheAsync();
            }

            _elevationCacheWaitTimedOut = state is ElevationCacheState.Unavailable;
            return state;
        }

        private static async Task<ElevationCacheState> ProbeElevationCacheAsync()
        {
            if (
                !OperatingSystem.IsWindows()
                || _elevationCacheProbeUnsupported
                || CoreData.ElevatorPath.Length is 0
            )
                return ElevationCacheState.Unknown;

            try
            {
                using Process p = new()
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = CoreData.ElevatorPath,
                        Arguments = "status CacheAvailable",
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    },
                };

                p.Start();
                p.StandardInput.Close();

                Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                Task<string> stderr = p.StandardError.ReadToEndAsync();
                Task reads = Task.WhenAll(stdout, stderr);
                _ = reads.ContinueWith(
                    completed => _ = completed.Exception,
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default
                );

                using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
                try
                {
                    await p.WaitForExitAsync(cts.Token);
                    await reads.WaitAsync(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                    }
                    catch (Exception killEx)
                        when (killEx is InvalidOperationException or NotSupportedException)
                    {
                        Logger.Debug(killEx);
                    }

                    Logger.Warn("The elevator did not report the administrator rights cache status");
                    return ElevationCacheState.Unknown;
                }

                if (bool.TryParse(stdout.Result.Trim(), out bool available))
                    return available
                        ? ElevationCacheState.Available
                        : ElevationCacheState.Unavailable;

                string error = stderr.Result.Trim();

                if (error.Contains("not a valid Status Key", StringComparison.OrdinalIgnoreCase))
                    _elevationCacheProbeUnsupported = true;

                if (!_elevationCacheProbeFailureLogged)
                {
                    _elevationCacheProbeFailureLogged = true;
                    Logger.Warn(
                        $"The elevator did not report the administrator rights cache status (exit code {p.ExitCode})"
                    );
                    if (error.Length > 0)
                        Logger.Warn(error);
                }

                return ElevationCacheState.Unknown;
            }
            catch (Exception ex)
            {
                Logger.Warn("Failed to read the administrator rights cache status");
                Logger.Warn(ex);
                return ElevationCacheState.Unknown;
            }
        }

        /// <summary>
        /// Forgets that an elevation cache is held, without releasing it. The next operation
        /// that needs elevation will ask the elevator again; that request is free and silent
        /// when the session is still alive, and re-establishes it when it is not.
        /// </summary>
        public static async Task<bool> InvalidateUACCacheState(long? expectedGeneration = null)
        {
            await _uacCacheLock.WaitAsync();
            try
            {
                _elevationCacheWaitTimedOut = false;

                if (expectedGeneration is long expected
                    && (expected != _uacCacheGeneration || !_uacCacheHeld))
                    return false;

                _uacCacheHeld = false;
                Interlocked.Increment(ref _uacCacheGeneration);
                return true;
            }
            finally
            {
                _uacCacheLock.Release();
            }
        }

        /// <summary>
        /// Reset UAC cache for the current process
        /// </summary>
        public static async Task<bool> ResetUACForCurrentProcess(long? expectedGeneration = null)
        {
            if (Settings.Get(Settings.K.ProhibitElevation))
            {
                Logger.Error(
                    "Elevation is prohibited, ResetUACForCurrentProcess() call will be ignored"
                );
                return false;
            }

            var elevatorName = Path.GetFileName(CoreData.ElevatorPath);

            // pkexec prompts on every invocation and has no caching protocol.
            if (elevatorName == "pkexec")
            {
                return false;
            }

            // sudo: -K removes all cached timestamps.
            // gsudo / UniGetUI Elevator.exe: use the gsudo cache protocol.
            string resetArgs = elevatorName == "sudo"
                ? "-K"
                : "cache off --pid " + Environment.ProcessId;

            await _uacCacheLock.WaitAsync();
            try
            {
                _elevationCacheWaitTimedOut = false;

                if (expectedGeneration is long expected
                    && (expected != _uacCacheGeneration || !_uacCacheHeld))
                    return false;

                _uacCacheHeld = false;
                Interlocked.Increment(ref _uacCacheGeneration);

                Logger.Info(
                    "Resetting administrator rights cache for process id " + Environment.ProcessId
                );

                using Process p = new()
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = CoreData.ElevatorPath,
                        Arguments = resetArgs,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        RedirectStandardInput = true,
                        CreateNoWindow = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8,
                    },
                };

                p.Start();

                Task<string> stdout = p.StandardOutput.ReadToEndAsync();
                Task<string> stderr = p.StandardError.ReadToEndAsync();
                await Task.WhenAll(stdout, stderr);
                await p.WaitForExitAsync();

                if (p.ExitCode != 0)
                {
                    Logger.Warn(
                        $"The elevator could not release the administrator rights cache (exit code {p.ExitCode})"
                    );
                    string output = string
                        .Join(
                            Environment.NewLine,
                            new[] { stdout.Result, stderr.Result }.Where(line =>
                                !string.IsNullOrWhiteSpace(line)
                            )
                        )
                        .Trim();
                    if (output.Length > 0)
                        Logger.Warn(output);
                }

                return true;
            }
            catch (Exception ex)
            {
                Logger.Error("Failed to release the administrator rights cache");
                Logger.Error(ex);
                return true;
            }
            finally
            {
                _uacCacheLock.Release();
            }
        }

        /// <summary>
        /// Returns the hash of the given string in the form of a long integer.
        /// The long integer is built with the first half of the MD5 sum of the given string
        /// </summary>
        /// <param name="inputString">A non-empty string</param>
        /// <returns>A long integer containing the first half of the bytes resulting from MD5 summing inputString</returns>
        public static long HashStringAsLong(string inputString)
        {
            byte[] bytes = MD5.HashData(Encoding.UTF8.GetBytes(inputString));
            return BitConverter.ToInt64(bytes, 0);
        }

        /// <summary>
        /// Creates a symbolic link between directories
        /// </summary>
        /// <param name="linkPath">The location of the link to be created</param>
        /// <param name="targetPath">The location of the real folder where to point</param>
        public static void CreateSymbolicLinkDir(string linkPath, string targetPath)
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);

            if (!Directory.Exists(linkPath))
            {
                throw new InvalidOperationException(
                    $"The symbolic link '{linkPath}' was not created successfully."
                );
            }
        }

        /// <summary>
        /// Will check whether the given folder is a symbolic link
        /// </summary>
        /// <param name="path">The folder to check</param>
        /// <exception cref="FileNotFoundException"></exception>
        public static bool IsSymbolicLinkDir(string path)
        {
            if (!Directory.Exists(path) && !File.Exists(path))
            {
                throw new FileNotFoundException("The specified path does not exist.", path);
            }

            var attributes = File.GetAttributes(path);
            return (attributes & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint;
        }

        /// <summary>
        /// Returns the updated environment variables on a new ProcessStartInfo object
        /// </summary>
        /// <returns></returns>
        public static ProcessStartInfo UpdateEnvironmentVariables()
        {
            return UpdateEnvironmentVariables(new ProcessStartInfo());
        }

        /// <summary>
        /// Returns the updated environment variables on the returned ProcessStartInfo object
        /// </summary>
        /// <returns></returns>
        public static ProcessStartInfo UpdateEnvironmentVariables(ProcessStartInfo info)
        {
            if (!OperatingSystem.IsWindows())
            {
                foreach (DictionaryEntry env in Environment.GetEnvironmentVariables())
                {
                    info.Environment[env.Key?.ToString() ?? "UNKNOWN"] = env.Value?.ToString();
                }

                return info;
            }

            foreach (
                DictionaryEntry env in Environment.GetEnvironmentVariables(
                    EnvironmentVariableTarget.Machine
                )
            )
            {
                info.Environment[env.Key?.ToString() ?? "UNKNOWN"] = env.Value?.ToString();
            }

            foreach (
                DictionaryEntry env in Environment.GetEnvironmentVariables(
                    EnvironmentVariableTarget.User
                )
            )
            {
                string key = env.Key.ToString() ?? "";
                string newValue = env.Value?.ToString() ?? "";
                if (
                    info.Environment.TryGetValue(key, out string? oldValue)
                    && oldValue is not null
                    && oldValue.Contains(';')
                    && newValue != ""
                )
                {
                    info.Environment[key] = oldValue + ";" + newValue;
                }
                else
                {
                    info.Environment[key] = newValue;
                }
            }

            return info;
        }

        /// <summary>
        /// Runs a command and returns its trimmed standard output. <paramref name="timeout"/> is the
        /// total budget; the command and the children it still owns are killed once it elapses.
        /// </summary>
        /// <remarks>
        /// A descendant that outlives the command itself cannot be reached: the OS reparents it as
        /// soon as the root exits, so it stays out of the process tree while still holding the
        /// output pipe open. Such a call times out and reports failure instead of returning output.
        /// </remarks>
        public static bool TryReadStandardOutput(
            ProcessStartInfo startInfo,
            TimeSpan timeout,
            out string output
        )
        {
            output = "";
            Process? process = null;
            Task<string>? reader = null;
            var budget = Stopwatch.StartNew();
            try
            {
                process = Process.Start(startInfo);
                if (process is null)
                    return false;

                // StandardOutput.ReadToEnd() blocks until the child closes stdout, which a hung
                // child never does, making any later WaitForExit(timeout) unreachable. Wait on
                // the read itself instead, and kill the child so the pipe gets released.
                reader = process.StandardOutput.ReadToEndAsync();
                if (!reader.Wait(timeout))
                {
                    // An exited root means a descendant inherited stdout and is holding it open;
                    // it is already reparented, so killing the tree below cannot reach it.
                    string cause = process.HasExited
                        ? "it exited but something it started still holds its output open"
                        : "it did not respond in time and will be terminated";
                    Logger.Warn(
                        $"Could not read the output of '{startInfo.FileName}' within "
                            + $"{timeout.TotalSeconds:0.#}s: {cause}"
                    );
                    return false;
                }

                // stdout reached EOF, so the output is complete whether or not the child has left
                // yet. Give it what remains of the budget to exit on its own; the finally kills it
                // otherwise, so a child that drops stdout early cannot stretch the wait past it.
                TimeSpan remaining = timeout - budget.Elapsed;
                if (remaining > TimeSpan.Zero)
                    process.WaitForExit((int)remaining.TotalMilliseconds);

                output = reader.Result.Trim();
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn($"Could not read the output of '{startInfo.FileName}':");
                Logger.Warn(ex);
                return false;
            }
            finally
            {
                try
                {
                    if (process is not null && !process.HasExited)
                        process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Best effort: the process may have exited on its own in the meantime.
                }

                // Dispose() leaves StandardOutput open (we read it in sync mode), so an abandoned
                // read ends by itself once the killed child's pipe hits EOF. Observe it regardless.
                reader?.ContinueWith(static t => _ = t.Exception, TaskScheduler.Default);
                process?.Dispose();
            }
        }

        /// <summary>
        /// Waits until the device reports internet access, giving up after
        /// <see cref="InternetWaitTimeout"/> so that a wrong answer from the system never blocks loading forever
        /// </summary>
        public static async Task WaitForInternetConnection() =>
            await TaskRecycler<int>.RunOrAttachAsync_VOID(
                InternetConnectionWaitOverride.Value ?? _waitForInternetConnection
            ).ConfigureAwait(false);

        internal static readonly AsyncLocal<Action?> InternetConnectionWaitOverride = new();

        private static readonly TimeSpan InternetWaitTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan HttpCheckTimeout = TimeSpan.FromSeconds(5);
        private const string ConnectivityTestUrl = "http://www.msftconnecttest.com/connecttest.txt";
        private const string ConnectivityTestBody = "Microsoft Connect Test";

        private static bool _systemReportsInternetAccess()
        {
#if WINDOWS
            var profile = NetworkInformation.GetInternetConnectionProfile();
            return profile?.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess;
#else
            return NetworkInterface.GetIsNetworkAvailable();
#endif
        }

        private static bool _tryHttpConnectivityCheck(TimeSpan budget)
        {
            var handler = GenericHttpClientParameters;
            handler.AllowAutoRedirect = false;
            return HttpConnectivityCheck(handler, new Uri(ConnectivityTestUrl), budget);
        }

        /// <summary>
        /// Fetches the connectivity test page and returns whether it came back as expected within
        /// <paramref name="budget"/> (at most <see cref="HttpCheckTimeout"/>). Once SendAsync has returned its
        /// task, the call stops waiting at that limit even if the request does not react to cancellation, and
        /// leaves the request to end on its own.
        /// </summary>
        internal static bool HttpConnectivityCheck(HttpMessageHandler handler, Uri url, TimeSpan budget)
        {
            TimeSpan limit = budget < HttpCheckTimeout ? budget : HttpCheckTimeout;
            try
            {
                return HttpConnectivityCheckAsync(handler, url, limit).WaitAsync(limit).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
                // WaitAsync throws once the limit has passed, and any other failure is no connection either
                return false;
            }
        }

        private static async Task<bool> HttpConnectivityCheckAsync(HttpMessageHandler handler, Uri url, TimeSpan limit)
        {
            try
            {
                using HttpClient client = new(handler)
                {
                    Timeout = limit,
                    MaxResponseContentBufferSize = 1024,
                };
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                using HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                    return false;

                // A captive portal can answer 200 too, so the page itself has to be the expected one
                using var reader = new StreamReader(response.Content.ReadAsStream());
                return reader.ReadToEnd().Trim() == ConnectivityTestBody;
            }
            catch (Exception)
            {
                // Any failure, including the timeout, means the endpoint could not be reached
                return false;
            }
        }

        public static void _waitForInternetConnection()
        {
            if (Settings.Get(Settings.K.DisableWaitForInternetConnection))
                return;

            Logger.Debug("Checking for internet connectivity...");
            WaitForConnectivity(
                _systemReportsInternetAccess,
                _tryHttpConnectivityCheck,
                InternetWaitTimeout,
                TimeSpan.FromSeconds(1)
            );
        }

        /// <summary>
        /// Polls until the system or the HTTP check reports connectivity, or until
        /// <paramref name="timeout"/> has elapsed. The HTTP check is told how much of the timeout
        /// is left. Returns whether connectivity was established.
        /// </summary>
        internal static bool WaitForConnectivity(
            Func<bool> systemReportsInternet,
            Func<TimeSpan, bool> httpCheckSucceeds,
            TimeSpan timeout,
            TimeSpan pollInterval
        )
        {
            var stopwatch = Stopwatch.StartNew();
            bool internetLost = false;

            while (true)
            {
                if (systemReportsInternet())
                {
                    Logger.Debug("Internet connectivity was established.");
                    return true;
                }

                // NCSI may be stale (common Windows 10 bug); verify with a real HTTP request
                TimeSpan remaining = timeout - stopwatch.Elapsed;
                if (remaining > TimeSpan.Zero && httpCheckSucceeds(remaining))
                {
                    Logger.Debug(
                        "Internet connectivity was established (HTTP check passed, NCSI was stale)."
                    );
                    return true;
                }

                remaining = timeout - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    Logger.Warn(
                        $"Internet connectivity check timed out after {timeout.TotalSeconds}s, proceeding anyway."
                    );
                    return false;
                }

                if (!internetLost)
                {
                    Logger.Warn(
                        "User is not connected to the internet, waiting for an internet connection to be available..."
                    );
                    internetLost = true;
                }

                Thread.Sleep(remaining < pollInterval ? remaining : pollInterval);
            }
        }

        public static string TextProgressGenerator(int length, int progressPercent, string? extra)
        {
            int done = (int)((progressPercent / 100.0) * (length));
            int rest = length - done;

            StringBuilder builder = new StringBuilder()
                .Append('[')
                .Append('#', done)
                .Append('.', rest)
                .Append("] ")
                .Append(progressPercent)
                .Append('%');

            if (extra is not null)
            {
                builder.Append(" (").Append(extra).Append(')');
            }

            return builder.ToString();
        }

        public static string FormatAsSize(long number, int decimals = 1)
        {
            const double KiloByte = 1024d;
            const double MegaByte = 1024d * 1024d;
            const double GigaByte = 1024d * 1024d * 1024d;
            const double TeraByte = 1024d * 1024d * 1024d * 1024d;

            if (number >= TeraByte)
            {
                return $"{(number / TeraByte).ToString($"F{decimals}")} TB";
            }

            if (number >= GigaByte)
            {
                return $"{(number / GigaByte).ToString($"F{decimals}")} GB";
            }

            if (number >= MegaByte)
            {
                return $"{(number / MegaByte).ToString($"F{decimals}")} MB";
            }

            if (number >= KiloByte)
            {
                return $"{(number / KiloByte).ToString($"F{decimals}")} KB";
            }

            return $"{number} Bytes";
        }

        public static async Task ShowFileOnExplorer(string path)
        {
            try
            {
                if (!File.Exists(path))
                    throw new FileNotFoundException($"The file {path} was not found");

                if (!OperatingSystem.IsWindows())
                {
                    Launch(Path.GetDirectoryName(path));
                    return;
                }

                using Process p = new()
                {
                    StartInfo = new()
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select, \"{path}\"",
                        UseShellExecute = true,
                        CreateNoWindow = true,
                    },
                };
                p.Start();
                await p.WaitForExitAsync();
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
            }
        }

        public static void Launch(string? path)
        {
            try
            {
                if (path is null)
                    return;

                using var p = new Process()
                {
                    StartInfo = new() { FileName = path, UseShellExecute = true, CreateNoWindow = true, },
                };
                p.Start();
            }
            catch (Exception ex)
            {
                Logger.Error(ex);
            }
        }

        public static string GetCurrentLocale()
        {
            return LanguageEngine?.Locale ?? "Unset/Unknown";
        }

        private static readonly HashSet<char> _illegalPathChars = BuildIllegalPathChars();

        private static HashSet<char> BuildIllegalPathChars()
        {
            HashSet<char> characters = new(Path.GetInvalidFileNameChars());

            foreach (char character in @"""<>|:*?\/")
                characters.Add(character);

            for (char character = (char)0; character < (char)32; character++)
                characters.Add(character);

            return characters;
        }

        private static readonly HashSet<string> _reservedDeviceNames = BuildReservedDeviceNames();

        private static HashSet<string> BuildReservedDeviceNames()
        {
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase)
            {
                "CON",
                "PRN",
                "AUX",
                "NUL",
            };

            for (int index = 0; index <= 9; index++)
            {
                names.Add($"COM{index}");
                names.Add($"LPT{index}");
            }

            foreach (char superscript in "\u00b9\u00b2\u00b3")
            {
                names.Add($"COM{superscript}");
                names.Add($"LPT{superscript}");
            }

            return names;
        }

        public static string MakeValidFileName(string name)
        {
            string sanitized = string.Concat(name.Where(x => !_illegalPathChars.Contains(x)));

            if (sanitized.Length is 0)
                return sanitized;

            if (sanitized.All(character => character is '.' || char.IsWhiteSpace(character)))
                return "_";

            string trimmed = sanitized.TrimEnd('.', ' ');

            if (trimmed.Length is 0)
                return "_";

            return _reservedDeviceNames.Contains(trimmed.Split('.')[0]) ? $"_{trimmed}" : trimmed;
        }

        public const int MaxPackageVersionLength = 128;
        public const int MaxPackageIdentifierLength = 256;

        private static readonly SearchValues<char> _commandLineSensitiveCharacters =
            SearchValues.Create(";&|$`()[]{}<>'\"%!^#\r\n\t\v\f ");

        public static bool IsCommandLineInertValue(string value) =>
            !value.AsSpan().ContainsAny(_commandLineSensitiveCharacters);

        /// <summary>
        /// Whether a package identifier can be placed on any command line without being read as an
        /// option or splitting into further arguments. Quoting is not enough on its own: a quoted
        /// argument still binds as an option when it starts with a dash. Applies to every manager,
        /// including those whose command line is not interpreted by a shell.
        /// </summary>
        public static bool IsOptionSafeIdentifier(string identifier, bool quotedByTheSink = false)
        {
            if (identifier.Length is 0)
                return false;

            if (identifier[0] is '-' or '/')
                return false;

            foreach (char character in identifier)
            {
                if (char.IsControl(character))
                    return false;

                // Whitespace only splits an identifier into further arguments where the sink emits
                // it bare. WinGet quotes it, and its Add/Remove-programs identifiers legitimately
                // contain spaces, for example "ARP\Machine\X86\Microsoft Copilot".
                if (!quotedByTheSink && char.IsWhiteSpace(character))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Whether a value can be placed on a command line without being read as an option. Unlike
        /// an identifier it may contain spaces, because the sinks that accept such values quote
        /// them; WinGet publishes versions such as "2021 Update".
        /// </summary>
        public static bool IsOptionSafeValue(string value)
        {
            if (value.Length is 0)
                return true;

            if (value[0] is '-' or '/')
                return false;

            foreach (char character in value)
            {
                if (char.IsControl(character))
                    return false;
            }

            return true;
        }

        /// <summary>
        /// Starts a process and closes its standard input straight away, for callers that have
        /// nothing to write to it.
        /// <para>
        /// The PowerShell shims that ship with npm and Scoop pipe $input to the real program
        /// whenever $MyInvocation.ExpectingInput is set, which it is whenever standard input is
        /// not a console - a redirected pipe, or one inherited from a parent that has none of its
        /// own, as in the headless daemon. Enumerating $input does not return until that pipe is
        /// closed, so a shim invoked with the pipe left open never runs at all. Closing it makes
        /// the pipeline enumerate empty and the shim run immediately.
        /// </para>
        /// </summary>
        public static void StartAndCloseStandardInput(Process process)
        {
            process.Start();

            if (process.StartInfo.RedirectStandardInput)
            {
                process.StandardInput.Close();
            }
        }

        private static readonly SearchValues<char> _processNameSensitiveCharacters =
            SearchValues.Create("\"%!&|<>^");

        /// <summary>
        /// Whether a process image name can be placed inside a quoted argument of a command string
        /// that cmd.exe will parse, as the exported installation script does.
        /// <para>
        /// A double quote ends the quoting, and cmd expands %NAME% before it parses the command,
        /// inside double quotes included, so an expansion whose value carries a quote and a
        /// separator injects further commands. Delayed expansion of !NAME! is off by default but a
        /// user can enable it. The remaining separators are inert inside intact quoting and are
        /// refused as insurance; none of them, nor a leading option marker, is usable in a real
        /// image name anyway.
        /// </para>
        /// </summary>
        public static bool IsSafeProcessImageName(string name)
        {
            if (name.Length is 0)
                return false;

            if (name[0] is '-' or '/')
                return false;

            foreach (char character in name)
            {
                if (char.IsControl(character))
                    return false;
            }

            return !name.AsSpan().ContainsAny(_processNameSensitiveCharacters);
        }

        public static bool IsValidPackageVersion(string version)
        {
            if (version.Length is 0 or > MaxPackageVersionLength)
                return false;

            if (!char.IsAsciiLetterOrDigit(version[0]))
                return false;

            foreach (char character in version)
            {
                if (
                    !char.IsAsciiLetterOrDigit(character)
                    && character is not ('.' or '_' or '+' or '-' or '~' or ':')
                )
                    return false;
            }

            return true;
        }

        public static bool IsValidPackageIdentifier(string identifier)
        {
            if (identifier.Length is 0 or > MaxPackageIdentifierLength)
                return false;

            if (identifier[0] is '@')
            {
                if (identifier.Length < 2 || !char.IsLetterOrDigit(identifier[1]))
                    return false;
            }
            else if (!char.IsLetterOrDigit(identifier[0]))
            {
                return false;
            }

            foreach (char character in identifier)
            {
                if (
                    !char.IsLetterOrDigit(character)
                    && character
                        is not ('.' or '_' or '+' or '-' or '~' or ':' or '@' or '/' or '^' or '*' or '=')
                )
                    return false;
            }

            return true;
        }

        private const string LauncherProbeMarker = "UNIGETUI_LAUNCHER_OK";

        private const int LauncherProbeTimeout = 20000;

        private static readonly ConcurrentDictionary<string, bool> _launcherProbeCache = new();

        /// <summary>
        /// Runs the operation launcher once to confirm it can actually execute before the manager
        /// commits to the -File launch path. A machine-wide execution policy overrides the
        /// -ExecutionPolicy argument, and antivirus or a broken deployment can block the script
        /// too, so the mechanism is verified rather than assumed. Callers fall back to the
        /// concatenated -Command form when this returns false.
        /// </summary>
        public static bool PowerShellLauncherWorks(string powerShellPath, string launcherPath)
        {
            if (!File.Exists(launcherPath))
                return false;

            return _launcherProbeCache.GetOrAdd(
                $"{powerShellPath}|{launcherPath}",
                _ => ProbePowerShellLauncher(powerShellPath, launcherPath)
            );
        }

        private static bool ProbePowerShellLauncher(string powerShellPath, string launcherPath)
        {
            try
            {
                using Process process = new();
                process.StartInfo.FileName = powerShellPath;
                foreach (
                    string argument in new[]
                    {
                        "-NoProfile",
                        "-ExecutionPolicy",
                        "Bypass",
                        "-File",
                        launcherPath,
                        "plain",
                        "Write-Output",
                        LauncherProbeMarker,
                    }
                )
                {
                    process.StartInfo.ArgumentList.Add(argument);
                }

                process.StartInfo.UseShellExecute = false;
                process.StartInfo.RedirectStandardOutput = true;
                process.StartInfo.RedirectStandardError = true;
                process.StartInfo.CreateNoWindow = true;
                process.Start();

                // Both pipes have to be drained while waiting, not before: reading to the end first
                // blocks until the child closes the stream, which makes the timeout unreachable,
                // and leaving the other pipe unread deadlocks the child once it fills.
                Task<string> stdout = process.StandardOutput.ReadToEndAsync();
                Task<string> stderr = process.StandardError.ReadToEndAsync();

                if (!process.WaitForExit(LauncherProbeTimeout))
                {
                    Logger.Warn(
                        "The PowerShell operation launcher probe timed out; falling back to -Command"
                    );
                    try
                    {
                        process.Kill(true);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
                    {
                        // The process ended between the wait and the kill.
                    }

                    return false;
                }

                Task reads = Task.WhenAll(stdout, stderr);
                reads.ContinueWith(
                    completed => _ = completed.Exception,
                    TaskContinuationOptions.OnlyOnFaulted
                );

                string output = reads.Wait(LauncherProbeTimeout) ? stdout.Result : "";

                bool works = process.ExitCode is 0 && output.Contains(LauncherProbeMarker);
                if (!works)
                    Logger.Warn(
                        $"The PowerShell operation launcher could not be executed (exit {process.ExitCode}); falling back to -Command"
                    );

                return works;
            }
            catch (Exception ex)
            {
                Logger.Warn("The PowerShell operation launcher probe failed");
                Logger.Warn(ex);
                return false;
            }
        }

        /// <summary>Quotes a value as one word for a POSIX shell (sh, bash, zsh).</summary>
        public static string QuoteForPosixShell(string value) =>
            "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

        /// <summary>Escapes a value for use inside a double-quoted AppleScript string.</summary>
        public static string EscapeAppleScriptString(string value) =>
            value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

        public static string EscapePowerShellSingleQuoted(string value)
        {
            StringBuilder builder = new();
            builder.Append('\'');
            foreach (char character in value)
            {
                if (character is '"' || char.IsControl(character))
                    continue;

                if (IsPowerShellSingleQuote(character))
                    builder.Append(character);

                builder.Append(character);
            }
            builder.Append('\'');
            return builder.ToString();
        }

        public static string EscapePowerShellSingleQuotedContent(string value)
        {
            StringBuilder builder = new();
            foreach (char character in value)
            {
                if (IsPowerShellSingleQuote(character))
                    builder.Append(character);

                builder.Append(character);
            }
            return builder.ToString();
        }

        private static bool IsPowerShellSingleQuote(char character) =>
            character is '\'' or '‘' or '’' or '‚' or '‛';

        public static string EscapeCommandLineArgument(string argument)
        {
            StringBuilder builder = new();
            builder.Append('"');
            int i = 0;
            while (i < argument.Length)
            {
                int backslashes = 0;
                while (i < argument.Length && argument[i] == '\\')
                {
                    i++;
                    backslashes++;
                }

                if (i == argument.Length)
                {
                    builder.Append('\\', backslashes * 2);
                }
                else if (argument[i] == '"')
                {
                    builder.Append('\\', backslashes * 2 + 1);
                    builder.Append('"');
                    i++;
                }
                else
                {
                    builder.Append('\\', backslashes);
                    builder.Append(argument[i]);
                    i++;
                }
            }
            builder.Append('"');
            return builder.ToString();
        }

        // Safely wait for a task that may throw an exception we don't care about
        public static async void FinalizeDangerousTask(Task t)
        {
            try
            {
                await t.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error($"Task {t} crashed with exception:");
                Logger.Error(ex);
            }
        }

        private static List<string> FindExecutableMatches(string command, string pathValue)
        {
            List<string> matches = [];
            HashSet<string> seen = new(
                OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal
            );

            if (HasDirectoryComponent(command))
            {
                AddExecutableMatches(
                    matches,
                    seen,
                    Path.GetDirectoryName(command) ?? string.Empty,
                    Path.GetFileName(command)
                );
                return matches;
            }

            foreach (string directory in EnumerateSearchDirectories(pathValue))
            {
                AddExecutableMatches(matches, seen, directory, command);
            }

            return matches;
        }

        private static void AddExecutableMatches(
            List<string> matches,
            HashSet<string> seen,
            string directory,
            string command
        )
        {
            string searchDirectory = NormalizeSearchDirectory(directory);
            if (searchDirectory.Length is 0)
            {
                return;
            }

            foreach (string candidateName in EnumerateCandidateFileNames(command))
            {
                TryAddExecutablePath(Path.Combine(searchDirectory, candidateName), matches, seen);
            }
        }

        private static IEnumerable<string> EnumerateSearchDirectories(string pathValue)
        {
            foreach (string pathEntry in pathValue.Split(Path.PathSeparator))
            {
                string normalizedEntry = NormalizeSearchDirectory(pathEntry);
                if (Path.IsPathFullyQualified(normalizedEntry))
                {
                    yield return normalizedEntry;
                }
            }
        }

        private static string NormalizeSearchDirectory(string? pathEntry)
        {
            if (string.IsNullOrWhiteSpace(pathEntry))
            {
                return string.Empty;
            }

            return pathEntry.Trim().Trim('"');
        }

        private static IEnumerable<string> EnumerateCandidateFileNames(string command)
        {
            if (!OperatingSystem.IsWindows() || Path.HasExtension(command))
            {
                yield return command;
                yield break;
            }

            foreach (string extension in GetWindowsExecutableExtensions())
            {
                yield return command + extension;
            }
        }

        private static IReadOnlyList<string> GetWindowsExecutableExtensions()
        {
            List<string> extensions = (
                    Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD"
                )
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(extension => extension.Trim())
                .Where(extension => !string.IsNullOrWhiteSpace(extension))
                .Select(extension => extension.StartsWith('.') ? extension : "." + extension)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return extensions.Count > 0 ? extensions : [".COM", ".EXE", ".BAT", ".CMD"];
        }

        private static void TryAddExecutablePath(
            string candidatePath,
            List<string> matches,
            HashSet<string> seen
        )
        {
            if (!File.Exists(candidatePath) || !IsExecutablePath(candidatePath))
            {
                return;
            }

            string fullPath = Path.GetFullPath(candidatePath);
            if (seen.Add(fullPath))
            {
                matches.Add(fullPath);
            }
        }

        private static bool IsExecutablePath(string candidatePath)
        {
            if (OperatingSystem.IsWindows())
            {
                return true;
            }

            try
            {
                const UnixFileMode ExecutableBits =
                    UnixFileMode.UserExecute
                    | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherExecute;

                return (File.GetUnixFileMode(candidatePath) & ExecutableBits) is not 0;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
            catch (NotSupportedException)
            {
                return false;
            }
        }

        private static bool HasDirectoryComponent(string command) =>
            Path.IsPathRooted(command)
            || command.Contains(Path.DirectorySeparatorChar)
            || command.Contains(Path.AltDirectorySeparatorChar);

        private static string GetSearchPath()
        {
            if (!OperatingSystem.IsWindows())
            {
                string currentPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                if (IsRunningInWsl())
                {
                    currentPath = RemoveWindowsHostPathEntries(currentPath);
                }

                return currentPath;
            }

            string separator = Path.PathSeparator.ToString();
            string pathValue =
            (
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User)
                ?? string.Empty
            ) + separator;
            pathValue +=
            (
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)
                ?? string.Empty
            ) + separator;
            pathValue +=
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Process)
                ?? string.Empty;
            return pathValue.Replace(separator + separator, separator).Trim(Path.PathSeparator);
        }

        private static bool IsRunningInWsl()
        {
            if (!OperatingSystem.IsLinux())
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WSL_DISTRO_NAME")))
            {
                return true;
            }

            return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WSL_INTEROP"));
        }

        private static string RemoveWindowsHostPathEntries(string pathValue)
        {
            if (string.IsNullOrWhiteSpace(pathValue))
            {
                return string.Empty;
            }

            string separator = Path.PathSeparator.ToString();
            IEnumerable<string> filteredEntries = pathValue
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Trim())
                .Where(entry => !IsWindowsHostMountPath(entry));

            return string.Join(separator, filteredEntries);
        }

        private static bool IsWindowsHostMountPath(string pathEntry)
        {
            if (!pathEntry.StartsWith("/mnt/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (pathEntry.Length < 6)
            {
                return false;
            }

            char driveLetter = pathEntry[5];
            if (!char.IsAsciiLetter(driveLetter))
            {
                return false;
            }

            return pathEntry.Length == 6 || pathEntry[6] == '/';
        }
    }
}
