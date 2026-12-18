using System.Diagnostics;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Classes;

namespace UniGetUI.PackageEngine.Managers.ChocolateyManager
{
    internal sealed class ChocolateySourceHelper : BaseSourceHelper
    {
        private const string AuthenticatedMarker = "(Authenticated)";

        public ChocolateySourceHelper(Chocolatey manager)
            : base(manager) { }

        public override string[] GetAddSourceParameters(IManagerSource source)
        {
            return
            [
                "source",
                "add",
                "--name",
                source.Name,
                "--source",
                source.Url.ToString(),
                "-y",
            ];
        }

        public override string[] GetRemoveSourceParameters(IManagerSource source)
        {
            return ["source", "remove", "--name", source.Name, "-y"];
        }

        protected override OperationVeredict _getAddSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        )
        {
            return ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;
        }

        protected override OperationVeredict _getRemoveSourceOperationVeredict(
            IManagerSource source,
            int ReturnCode,
            string[] Output
        )
        {
            return ReturnCode == 0 ? OperationVeredict.Success : OperationVeredict.Failure;
        }

        protected override IReadOnlyList<IManagerSource> GetSources_UnSafe() =>
            ParseSources(RunSourceList().Lines);

        /// <summary>
        /// Every source <c>choco install</c> and <c>choco upgrade</c> may use, under the name its
        /// configuration gives it and, for the community feed, also under the name UniGetUI shows.
        /// Throws when the list cannot be read, rather than leaving a source out.
        /// </summary>
        internal IReadOnlyList<LocalCommandSource> ListConfiguredSources(CancellationToken cancellationToken = default)
        {
            int exitCode;
            List<string> lines;
            try
            {
                (exitCode, lines) = RunSourceList(cancellationToken);
            }
            catch (Exception ex) when (ex is not (InvalidOperationException or OperationCanceledException))
            {
                // choco.exe missing or not accessible: the sources cannot be read.
                throw new InvalidOperationException($"Could not run choco source list: {ex.Message}", ex);
            }
            if (exitCode is not 0)
                throw new InvalidOperationException($"choco source list exited with code {exitCode}");
            return ParseConfiguredSources(lines);
        }

        internal static IReadOnlyList<LocalCommandSource> ParseConfiguredSources(IEnumerable<string> lines)
        {
            List<LocalCommandSource> sources = [];
            foreach (string line in lines)
            {
                if (string.IsNullOrEmpty(line) || !line.Contains(" - ") || !line.Contains("| "))
                    continue;

                string entry = line.Trim().Split('|')[0].Trim();
                // "name - location": a name or location that contains " - " itself cannot be told
                // apart, and asking the policy about the wrong name could miss a rule.
                if (entry.Split(" - ").Length != 2)
                    throw new InvalidOperationException($"Cannot tell the name of the Chocolatey source from its location in: {line.Trim()}");
                string[] parts = entry.Split(" - ", 2);
                string url = ExtractSourceUrl(parts[1]);
                sources.Add(new LocalCommandSource(parts[0].Trim(), url));
                if (url is "https://community.chocolatey.org/api/v2/" or "https://chocolatey.org/api/v2/")
                    sources.Add(new LocalCommandSource("community", "https://community.chocolatey.org/api/v2/"));
            }

            return [.. sources.Distinct()];
        }

        private (int ExitCode, List<string> Lines) RunSourceList(CancellationToken cancellationToken = default)
        {
            using Process p = new()
            {
                StartInfo = new()
                {
                    FileName = Manager.Status.ExecutablePath,
                    Arguments =
                        Manager.Status.ExecutableCallArgs
                        + " source list "
                        + Chocolatey.GetProxyArgument(),
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = Manager.OutputEncoding,
                    StandardErrorEncoding = Manager.OutputEncoding,
                },
            };

            IProcessTaskLogger logger = Manager.TaskLogger.CreateNew(
                LoggableTaskType.ListSources,
                p
            );
            p.Start();
            // A listing that is no longer wanted (it took too long) does not leave choco running.
            using CancellationTokenRegistration stop = cancellationToken.Register(() =>
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
                {
                    // It has exited already, or a descendant cannot be stopped: the listing still ends as cancelled.
                }
            });

            string? line;
            List<string> lines = [];
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                logger.AddToStdOut(line);
                lines.Add(line);
            }

            logger.AddToStdErr(p.StandardError.ReadToEnd());
            p.WaitForExit();
            logger.Close(p.ExitCode);
            cancellationToken.ThrowIfCancellationRequested();

            return (p.ExitCode, lines);
        }

        internal IReadOnlyList<IManagerSource> ParseSources(IEnumerable<string> lines)
        {
            List<ManagerSource> sources = [];

            foreach (string line in lines)
            {
                try
                {
                    if (string.IsNullOrEmpty(line))
                    {
                        continue;
                    }

                    if (line.Contains(" - ") && line.Contains("| "))
                    {
                        string[] parts = line.Trim().Split('|')[0].Trim().Split(" - ", 2);
                        string url = ExtractSourceUrl(parts[1]);
                        if (
                            url == "https://community.chocolatey.org/api/v2/"
                            || url == "https://chocolatey.org/api/v2/"
                        )
                        {
                            sources.Add(
                                new ManagerSource(
                                    Manager,
                                    "community",
                                    new Uri("https://community.chocolatey.org/api/v2/")
                                )
                            );
                        }
                        else
                        {
                            sources.Add(
                                new ManagerSource(Manager, parts[0].Trim(), new Uri(url))
                            );
                        }
                    }
                }
                catch
                {
                    continue;
                }
            }

            return sources;
        }

        private static string ExtractSourceUrl(string value)
        {
            string url = value.Trim();
            if (url.EndsWith(AuthenticatedMarker, StringComparison.Ordinal))
                url = url[..^AuthenticatedMarker.Length].TrimEnd();

            return url;
        }
    }
}
