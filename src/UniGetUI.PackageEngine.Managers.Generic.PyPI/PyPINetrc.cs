using System.Text;
using UniGetUI.Core.Logging;

namespace UniGetUI.PackageEngine.Managers.Generic.PyPI
{
    internal readonly record struct PyPIBasicCredential(string Username, string Password);

    /// <summary>
    /// Reads Basic authentication entries from a user's <c>.netrc</c> / <c>_netrc</c> file,
    /// matching pip/requests lookup order (<c>$NETRC</c>, then <c>~/.netrc</c> / <c>~/_netrc</c>).
    /// </summary>
    internal static class PyPINetrc
    {
        /// <summary>
        /// When non-null, overrides the netrc path used for lookup. Set to an empty string in
        /// tests to disable reading the machine's real <c>.netrc</c>.
        /// </summary>
        internal static string? TEST_NetrcPathOverride { get; set; }

        internal static PyPIBasicCredential? TryGetCredential(
            Uri uri,
            string? preferredUsername = null
        )
        {
            if (string.IsNullOrEmpty(uri.Host))
                return null;

            string? path = ResolveNetrcPath();
            if (path is null)
                return null;

            try
            {
                string content = File.ReadAllText(path);
                return Parse(content, uri.Host, preferredUsername);
            }
            catch (Exception e)
            {
                Logger.Debug($"PyPI: could not read netrc file '{path}': {e.Message}");
                return null;
            }
        }

        internal static string? ResolveNetrcPath()
        {
            if (TEST_NetrcPathOverride is not null)
            {
                return TEST_NetrcPathOverride.Length > 0 && File.Exists(TEST_NetrcPathOverride)
                    ? TEST_NetrcPathOverride
                    : null;
            }

            string? envPath = Environment.GetEnvironmentVariable("NETRC");
            if (!string.IsNullOrWhiteSpace(envPath))
                return File.Exists(envPath) ? envPath : null;

            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home))
                return null;

            string dotNetrc = Path.Join(home, ".netrc");
            if (File.Exists(dotNetrc))
                return dotNetrc;

            string underscoreNetrc = Path.Join(home, "_netrc");
            return File.Exists(underscoreNetrc) ? underscoreNetrc : null;
        }

        internal static PyPIBasicCredential? Parse(
            string content,
            string host,
            string? preferredUsername = null
        )
        {
            if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(host))
                return null;

            Dictionary<string, (string? Login, string? Password)> machines = new(
                StringComparer.OrdinalIgnoreCase
            );
            (string? Login, string? Password)? defaultEntry = null;

            string? currentMachine = null;
            bool inDefault = false;
            string? currentLogin = null;
            string? currentPassword = null;

            void CommitCurrent()
            {
                if (currentMachine is not null)
                    machines[currentMachine] = (currentLogin, currentPassword);
                else if (inDefault)
                    defaultEntry = (currentLogin, currentPassword);
            }

            int pos = 0;
            while (TryReadToken(content, ref pos, allowComments: true, out string token))
            {
                if (token.Equals("machine", StringComparison.OrdinalIgnoreCase))
                {
                    CommitCurrent();
                    inDefault = false;
                    currentLogin = null;
                    currentPassword = null;
                    currentMachine = TryReadToken(
                        content,
                        ref pos,
                        allowComments: false,
                        out string machineName
                    )
                        ? machineName
                        : null;
                }
                else if (token.Equals("default", StringComparison.OrdinalIgnoreCase))
                {
                    CommitCurrent();
                    currentMachine = null;
                    inDefault = true;
                    currentLogin = null;
                    currentPassword = null;
                }
                else if (token.Equals("login", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryReadToken(content, ref pos, allowComments: false, out string login))
                        currentLogin = login;
                }
                else if (token.Equals("password", StringComparison.OrdinalIgnoreCase))
                {
                    if (TryReadToken(content, ref pos, allowComments: false, out string password))
                        currentPassword = password;
                }
                else if (token.Equals("account", StringComparison.OrdinalIgnoreCase))
                {
                    _ = TryReadToken(content, ref pos, allowComments: false, out _);
                }
                else if (token.Equals("macdef", StringComparison.OrdinalIgnoreCase))
                {
                    // Consume macro name, then skip lines until an empty line per netrc grammar.
                    _ = TryReadToken(content, ref pos, allowComments: false, out _);
                    SkipMacdefBody(content, ref pos);
                }
            }

            CommitCurrent();

            (string? Login, string? Password) matched;
            if (machines.TryGetValue(host, out var hostEntry))
                matched = hostEntry;
            else if (defaultEntry is { } fallback)
                matched = fallback;
            else
                return null;

            if (matched.Login is null || matched.Password is null)
                return null;

            if (
                !string.IsNullOrEmpty(preferredUsername)
                && !string.Equals(matched.Login, preferredUsername, StringComparison.Ordinal)
            )
                return null;

            return new PyPIBasicCredential(matched.Login, matched.Password);
        }

        private static bool TryReadToken(
            string content,
            ref int pos,
            bool allowComments,
            out string token
        )
        {
            int len = content.Length;
            while (pos < len)
            {
                char c = content[pos];
                if (char.IsWhiteSpace(c))
                {
                    pos++;
                    continue;
                }

                if (allowComments && c == '#')
                {
                    while (pos < len && content[pos] != '\n')
                        pos++;
                    continue;
                }

                break;
            }

            if (pos >= len)
            {
                token = "";
                return false;
            }

            if (content[pos] == '"')
            {
                pos++;
                var sb = new StringBuilder();
                while (pos < len)
                {
                    char c = content[pos++];
                    if (c == '"')
                        break;
                    if (c == '\\' && pos < len)
                        sb.Append(content[pos++]);
                    else
                        sb.Append(c);
                }
                token = sb.ToString();
                return true;
            }

            var unquoted = new StringBuilder();
            while (pos < len && !char.IsWhiteSpace(content[pos]))
            {
                char c = content[pos++];
                if (c == '\\')
                {
                    if (pos < len)
                        unquoted.Append(content[pos++]);
                }
                else
                {
                    unquoted.Append(c);
                }
            }

            token = unquoted.ToString();
            return true;
        }

        private static void SkipMacdefBody(string content, ref int pos)
        {
            int len = content.Length;
            // Advance to end of the macdef header line.
            while (pos < len && content[pos] != '\n')
                pos++;
            if (pos < len)
                pos++;

            // A macdef block terminates at the first empty line.
            while (pos < len)
            {
                int lineStart = pos;
                while (pos < len && content[pos] != '\n')
                    pos++;
                int lineEnd = pos;
                if (lineEnd > lineStart && content[lineEnd - 1] == '\r')
                    lineEnd--;
                if (pos < len)
                    pos++;

                if (lineEnd == lineStart)
                    break;
            }
        }
    }
}
