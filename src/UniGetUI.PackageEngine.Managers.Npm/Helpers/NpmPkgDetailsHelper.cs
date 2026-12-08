using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using UniGetUI.Core.IconEngine;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Enums;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;

namespace UniGetUI.PackageEngine.Managers.NpmManager
{
    internal sealed class NpmPkgDetailsHelper : BasePkgDetailsHelper
    {
        public NpmPkgDetailsHelper(Npm manager)
            : base(manager) { }

        protected override void GetDetails_UnSafe(IPackageDetails details)
        {
            try
            {
                var identifier = NpmPackageIdentifier.Parse(details.Package.Id);
                details.InstallerType = "Tarball";
                details.ManifestUrl = new Uri(
                    $"https://www.npmjs.com/package/{identifier.GetRegistryName()}"
                );
                details.ReleaseNotesUrl = new Uri(
                    $"https://www.npmjs.com/package/{identifier.GetRegistryName()}?activeTab=versions"
                );

                using Process p = new();
                p.StartInfo = new ProcessStartInfo
                {
                    FileName = Manager.Status.ExecutablePath,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                    WorkingDirectory = Environment.GetFolderPath(
                        Environment.SpecialFolder.UserProfile
                    ),
                    StandardOutputEncoding = System.Text.Encoding.UTF8,
                };
                Manager.Status.ApplyArguments(
                    p.StartInfo,
                    "show",
                    identifier.GetRegistryName(),
                    "--json"
                );

                IProcessTaskLogger logger = Manager.TaskLogger.CreateNew(
                    LoggableTaskType.LoadPackageDetails,
                    p
                );
                CoreTools.StartAndCloseStandardInput(p);

                string strContents = p.StandardOutput.ReadToEnd();
                logger.AddToStdOut(strContents);
                JsonObject? contents = JsonNode.Parse(strContents) as JsonObject;

                details.Version = contents?["version"]?.ToString();
                details.License = contents?["license"]?.ToString();
                details.Description = contents?["description"]?.ToString();

                if (
                    Uri.TryCreate(
                        contents?["homepage"]?.ToString() ?? "",
                        UriKind.RelativeOrAbsolute,
                        out var homepageUrl
                    )
                )
                    details.HomepageUrl = homepageUrl;

                details.Publisher = (contents?["maintainers"] as JsonArray)?[0]?.ToString();
                details.Author = contents?["author"]?.ToString();
                details.UpdateDate = contents?["time"]?[
                    contents?["dist-tags"]?["latest"]?.ToString() ?? details.Package.VersionString
                ]?.ToString();

                if (
                    Uri.TryCreate(
                        contents?["dist"]?["tarball"]?.ToString() ?? "",
                        UriKind.RelativeOrAbsolute,
                        out var installerUrl
                    )
                )
                    details.InstallerUrl = installerUrl;

                if (
                    int.TryParse(
                        contents?["dist"]?["unpackedSize"]?.ToString() ?? "",
                        NumberStyles.Any,
                        CultureInfo.InvariantCulture,
                        out int installerSize
                    )
                )
                    details.InstallerSize = installerSize;

                details.InstallerHash = contents?["dist"]?["integrity"]?.ToString();

                details.Dependencies.Clear();
                HashSet<string> addedDeps = new();
                foreach (var rawDep in (contents?["dependencies"]?.AsObject() ?? []))
                {
                    if (addedDeps.Contains(rawDep.Key))
                        continue;
                    addedDeps.Add(rawDep.Key);

                    details.Dependencies.Add(
                        new()
                        {
                            Name = rawDep.Key,
                            Version = rawDep.Value?.GetValue<string>() ?? "",
                            Mandatory = true,
                        }
                    );
                }

                foreach (var rawDep in (contents?["devDependencies"]?.AsObject() ?? []))
                {
                    if (addedDeps.Contains(rawDep.Key))
                        continue;
                    addedDeps.Add(rawDep.Key);

                    details.Dependencies.Add(
                        new()
                        {
                            Name = rawDep.Key,
                            Version = rawDep.Value?.GetValue<string>() ?? "",
                            Mandatory = false,
                        }
                    );
                }

                foreach (var rawDep in (contents?["peerDependencies"]?.AsObject() ?? []))
                {
                    if (addedDeps.Contains(rawDep.Key))
                        continue;
                    addedDeps.Add(rawDep.Key);

                    details.Dependencies.Add(
                        new()
                        {
                            Name = rawDep.Key,
                            Version = rawDep.Value?.GetValue<string>() ?? "",
                            Mandatory = false,
                        }
                    );
                }

                logger.AddToStdErr(p.StandardError.ReadToEnd());
                p.WaitForExit();
                logger.Close(p.ExitCode);
            }
            catch (Exception e)
            {
                Logger.Error(e);
            }

            return;
        }

        protected override CacheableIcon? GetIcon_UnSafe(IPackage package)
        {
            throw new NotImplementedException();
        }

        protected override IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package)
        {
            throw new NotImplementedException();
        }

        protected override string? GetOwnedInstallLocation_UnSafe(IPackage package) =>
            GetInstallLocation_UnSafe(package);

        protected override string? GetInstallLocation_UnSafe(IPackage package)
        {
            var identifier = NpmPackageIdentifier.Parse(package.Id);
            if (package.OverridenOptions.Scope is PackageScope.Local)
                return Path.Join(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "node_modules",
                    identifier.GetInstallLocationName()
                );
            // ApplicationData already resolves to the Roaming folder; npm's default global prefix
            // is %AppData%\npm, so global modules live under %AppData%\npm\node_modules.
            return Path.Join(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "npm",
                "node_modules",
                identifier.GetInstallLocationName()
            );
        }

        protected override IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package)
        {
            var identifier = NpmPackageIdentifier.Parse(package.Id);
            var startInfo = new ProcessStartInfo
            {
                FileName = Manager.Status.ExecutablePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                WorkingDirectory = Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile
                ),
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            Manager.Status.ApplyArguments(
                startInfo,
                "show",
                identifier.GetRegistryName(),
                "versions",
                "--json"
            );

            using Process p = new() { StartInfo = startInfo };

            IProcessTaskLogger logger = Manager.TaskLogger.CreateNew(
                LoggableTaskType.LoadPackageVersions,
                p
            );
            CoreTools.StartAndCloseStandardInput(p);

            string strContents = p.StandardOutput.ReadToEnd();
            logger.AddToStdOut(strContents);
            JsonArray? rawVersions = JsonNode.Parse(strContents) as JsonArray;

            List<string> versions = [];
            foreach (JsonNode? raw_ver in rawVersions ?? [])
            {
                if (raw_ver is not null)
                    versions.Add(raw_ver.ToString());
            }

            logger.AddToStdErr(p.StandardError.ReadToEnd());
            p.WaitForExit();
            logger.Close(p.ExitCode);

            return versions;
        }
    }
}
