using System.ComponentModel;
using System.Diagnostics;
using UniGetUI.Core.Logging;
using UniGetUI.PackageEngine.Classes.Manager;
using UniGetUI.PackageEngine.Classes.Manager.Providers;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.Interfaces.ManagerProviders;
using UniGetUI.PackageEngine.ManagerClasses.Classes;

namespace UniGetUI.PackageEngine.Managers.PowerShellManager
{
    internal sealed class PowerShellSourceHelper : BaseSourceHelper
    {
        public PowerShellSourceHelper(PowerShell manager)
            : base(manager) { }

        // Redirected output otherwise uses the OEM code page, which garbles non-ASCII repository
        // names, and the policy would be asked about a name the repository does not have.
        internal const string SourceListingCommand =
            "try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch {};"
            + " $null = Get-Command Get-PSRepository -ErrorAction Stop; $Error.Clear();"
            + " Get-PSRepository | Format-Table -Property Name,@{N='SourceLocation';E={If ($_.Uri) {$_.Uri.AbsoluteUri} Else {$_.SourceLocation}}}"
            + ManagerTable.UntruncatedTableTail
            + "; if ($Error.Count -gt 0) { [Console]::Error.WriteLine(($Error | Out-String)); exit 1 }";

        public override string[] GetAddSourceParameters(IManagerSource source)
        {
            if (source.Url.ToString() == "https://www.powershellgallery.com/api/v2")
            {
                return ["Register-PSRepository", "-Default"];
            }

            return
            [
                "Register-PSRepository",
                "-Name",
                source.Name,
                "-SourceLocation",
                source.Url.ToString(),
            ];
        }

        public override string[] GetRemoveSourceParameters(IManagerSource source)
        {
            return ["Unregister-PSRepository", "-Name", source.Name];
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

        protected override IReadOnlyList<IManagerSource> GetSources_UnSafe() => ReadSources(CancellationToken.None);

        /// <summary>
        /// The registered repositories, for the Agent's policy to be asked about each: read anew,
        /// and stopped (with the process it runs) when <paramref name="cancellationToken"/> fires.
        /// </summary>
        internal IReadOnlyList<LocalCommandSource> ListConfiguredSources(CancellationToken cancellationToken) =>
            [.. ReadSources(cancellationToken).Select(source => new LocalCommandSource(source.Name, source.Url?.OriginalString))];

        private IReadOnlyList<IManagerSource> ReadSources(CancellationToken cancellationToken)
        {
            using Process p = new()
            {
                StartInfo = new()
                {
                    FileName = Manager.Status.ExecutablePath,
                    Arguments =
                        Manager.Status.ExecutableCallArgs
                        + " \"" + SourceListingCommand + "\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                },
            };

            IProcessTaskLogger logger = Manager.TaskLogger.CreateNew(
                LoggableTaskType.ListSources,
                p
            );

            Manager.PrepareProcessEnvironment(p.StartInfo.Environment);
            p.Start();
            using CancellationTokenRegistration stop = cancellationToken.Register(() =>
            {
                try
                {
                    p.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException or AggregateException)
                {
                    // It already exited, or cannot be stopped: the listing still fails as cancelled.
                    Logger.Debug($"Could not stop the repository listing of {Manager.DisplayName}: {ex.Message}");
                }
            });
            Task<string> stderr = p.StandardError.ReadToEndAsync();

            string? line;
            List<string> lines = [];
            while ((line = p.StandardOutput.ReadLine()) is not null)
            {
                logger.AddToStdOut(line);
                lines.Add(line);
            }

            string error = stderr.GetAwaiter().GetResult();
            logger.AddToStdErr(error);
            p.WaitForExit();
            logger.Close(p.ExitCode);
            cancellationToken.ThrowIfCancellationRequested();

            if (p.ExitCode != 0)
                throw new InvalidOperationException(
                    $"{Manager.Name} exited with code {p.ExitCode} while listing repositories: {error.Trim()}"
                    + " Run Get-PSRepository in Windows PowerShell to diagnose the repository configuration."
                );

            return ParseSources(lines);
        }

        internal IReadOnlyList<IManagerSource> ParseSources(IEnumerable<string> lines)
        {
            List<IManagerSource> sources = [];
            IReadOnlyList<int>? columns = null;

            foreach (string line in lines)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (columns is null)
                {
                    columns = ManagerTable.ReadColumnStarts(line);
                    continue;
                }

                string name = ManagerTable.ReadColumn(line, columns, 0);
                string location = ManagerTable.ReadColumn(line, columns, 1);

                if (name.Length is 0 || location.Length is 0)
                {
                    continue;
                }

                if (!Uri.TryCreate(location, UriKind.Absolute, out Uri? url))
                {
                    Logger.Warn(
                        $"Could not read the location \"{location}\" of the "
                            + $"{Manager.Name} repository {name}"
                    );
                    continue;
                }

                sources.Add(new ManagerSource(Manager, name, url));
            }

            return sources;
        }
    }
}
