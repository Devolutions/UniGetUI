using System.Diagnostics;
using System.Text.Json.Nodes;
using UniGetUI.Core.IconEngine;
using UniGetUI.Core.Logging;
using UniGetUI.Core.Tools;
using UniGetUI.PackageEngine.Classes.Manager.BaseProviders;
using UniGetUI.PackageEngine.Interfaces;
using UniGetUI.PackageEngine.ManagerClasses.Classes;

namespace UniGetUI.PackageEngine.Managers.ScoopManager
{
    internal sealed class ScoopPkgDetailsHelper : BasePkgDetailsHelper
    {
        public ScoopPkgDetailsHelper(Scoop manager)
            : base(manager) { }

        internal static Uri? GetManifestUrl(IPackage package, ISourceFactory factory)
        {
            IManagerSource source = package.Source;
            if (source.Url is null)
                return null;

            if (source.Name.StartsWith("http"))
                return new Uri(source.Name);

            if (source.Name.Contains(":\\"))
                return new Uri("file:///" + source.Name.Replace("\\", "/"));

            if (factory.IsPlaceholder(source))
                return null;

            return new Uri(source.Url + "/blob/master/bucket/" + package.Id + ".json");
        }

        // A redirected child console prints through the OEM code page (GBK on zh_CN among
        // others), so a manifest description holding non-ASCII text reaches the UTF-8 decode
        // in GetDetails_UnSafe as mojibake, and selecting the garbled text crashes Avalonia's
        // SelectableTextBlock. The preamble is the same one the PowerShell managers put ahead
        // of their own commands, and the script runs behind it through -Command because a
        // -File invocation offers no slot for it.
        internal const string Utf8ConsolePreamble =
            "try { [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding $false } catch {};";

        internal static string BuildCatArguments(string scoopScript, string packageId) =>
            "-NoProfile -ExecutionPolicy Bypass -Command \""
            + Utf8ConsolePreamble
            + " & '"
            + scoopScript.Replace("'", "''")
            + "' cat "
            + packageId
            + "\"";

        protected override void GetDetails_UnSafe(IPackageDetails details)
        {
            try
            {
                if (GetManifestUrl(details.Package, Manager.SourcesHelper.Factory) is Uri manifestUrl)
                    details.ManifestUrl = manifestUrl;
            }
            catch (Exception ex)
            {
                Logger.Error("Cannot load package manifest URL");
                Logger.Error(ex);
            }

            string packageId = Scoop.GetPackageSpec(details.Package);

            var startInfo = new ProcessStartInfo
            {
                FileName = Manager.Status.ExecutablePath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            var (scriptFound, scoopScript) = Manager.GetExecutableFile();
            if (scriptFound)
            {
                startInfo.Arguments = BuildCatArguments(scoopScript, packageId);
            }
            else
            {
                Manager.Status.ApplyArguments(startInfo, "cat", packageId);
            }

            using Process p = new() { StartInfo = startInfo };

            IProcessTaskLogger logger = Manager.TaskLogger.CreateNew(
                Enums.LoggableTaskType.LoadPackageDetails,
                p
            );

            CoreTools.StartAndCloseStandardInput(p);
            Task<string> stdErr = ScoopProcess.ReadStdErrAsync(p);
            string JsonString = p.StandardOutput.ReadToEnd();
            logger.AddToStdOut(JsonString);
            logger.AddToStdErr(stdErr.GetAwaiter().GetResult());

            if (JsonNode.Parse(JsonString) is not JsonObject contents)
            {
                throw new InvalidOperationException("Deserialized RawInfo was null");
            }

            // Load description
            if (contents["description"] is JsonArray descriptionList)
            {
                details.Description = "";
                foreach (var line in descriptionList)
                {
                    details.Description += line + "\n";
                }
            }
            else
            {
                details.Description = contents["description"]?.ToString();
            }

            details.Version = contents["version"]?.ToString();

            // Load installer type
            if (contents["innsetup"]?.ToString() == "true")
                details.InstallerType = "Inno Setup (" + CoreTools.Translate("extracted") + ")";
            else
                details.InstallerType = CoreTools.Translate("Scoop package");

            // Load homepage and author
            if (
                Uri.TryCreate(
                    contents?["homepage"]?.ToString() ?? "",
                    UriKind.RelativeOrAbsolute,
                    out var homepageUrl
                )
            )
            {
                details.HomepageUrl = homepageUrl;

                if (homepageUrl.ToString().StartsWith("https://github.com/"))
                    details.Author = homepageUrl
                        .ToString()
                        .Replace("https://github.com/", "")
                        .Split("/")[0];
                else
                    details.Author = homepageUrl.Host.Split(".")[^2];
            }

            // Load notes
            if (contents?["notes"] is JsonArray notesList)
            {
                details.ReleaseNotes = "";
                foreach (var line in notesList)
                {
                    details.ReleaseNotes += line + "\n";
                }
            }
            else
            {
                details.ReleaseNotes = contents?["notes"]?.ToString();
            }

            if (contents?["license"] is JsonObject licenseDetails)
            {
                details.License = licenseDetails["identifier"]?.ToString();
                if (
                    Uri.TryCreate(
                        licenseDetails["url"]?.ToString(),
                        UriKind.RelativeOrAbsolute,
                        out var licenseUrl
                    )
                )
                    details.LicenseUrl = licenseUrl;
            }
            else
            {
                details.License = contents?["license"]?.ToString();
            }

            // Load installers
            if (contents?["url"] is JsonArray urlList)
            {
                // Only one installer
                if (
                    Uri.TryCreate(
                        urlList[0]?.ToString(),
                        UriKind.RelativeOrAbsolute,
                        out var installerUrl
                    )
                )
                    details.InstallerUrl = installerUrl;

                details.InstallerHash = (contents?["hash"] as JsonArray)?[0]?.ToString();
            }
            else if (contents?["url"] is JsonValue value)
            {
                // Multiple installers
                if (
                    Uri.TryCreate(
                        value.ToString(),
                        UriKind.RelativeOrAbsolute,
                        out var installerUrl
                    )
                )
                    details.InstallerUrl = installerUrl;

                details.InstallerHash = contents?["hash"]?.ToString();
            }
            else if (contents?["architecture"] is JsonObject archNode)
            {
                // Architecture-based installer
                string arch = archNode.ContainsKey("64bit") ? "64bit" : archNode.First().Key;

                if (
                    Uri.TryCreate(
                        archNode[arch]?["url"]?.ToString(),
                        UriKind.RelativeOrAbsolute,
                        out var installerUrl
                    )
                )
                    details.InstallerUrl = installerUrl;

                details.InstallerHash = archNode[arch]?["hash"]?.ToString();
            }

            if (details.InstallerUrl is not null)
                details.InstallerSize = CoreTools.GetFileSizeAsLong(details.InstallerUrl);

            // Load release notes URL
            if (
                contents?["checkver"] is JsonObject checkver
                && Uri.TryCreate(
                    checkver["url"]?.ToString(),
                    UriKind.RelativeOrAbsolute,
                    out var releaseNotesUrl
                )
            )
                details.ReleaseNotesUrl = releaseNotesUrl;

            details.Dependencies.Clear();
            _getDepends(details, contents);
            _getSuggests(details, contents);

            logger.Close(0);
        }

        private static void _getSuggests(IPackageDetails details, JsonObject? contents)
        {
            foreach (var rawDep in (contents?["suggest"]?.AsObject() ?? []))
            {
                List<string> innerDeps = [];

                if (rawDep.Value is JsonValue value)
                    innerDeps.Add(value.GetValue<string>());
                else
                {
                    foreach (var iDep in rawDep.Value?.AsArray() ?? [])
                    {
                        string? val = iDep?.GetValue<string>();
                        if (val is not null)
                            innerDeps.Add(val);
                    }
                }

                foreach (var val in innerDeps)
                    details.Dependencies.Add(
                        new()
                        {
                            Name = val,
                            Version = "",
                            Mandatory = false,
                        }
                    );
            }
        }

        private static void _getDepends(IPackageDetails details, JsonObject? contents)
        {
            var node = contents?["depends"];
            List<string> innerDeps = [];

            if (node is JsonValue value)
                innerDeps.Add(value.GetValue<string>());
            else
            {
                foreach (var iDep in node?.AsArray() ?? [])
                {
                    string? val = iDep?.GetValue<string>();
                    if (val is not null)
                        innerDeps.Add(val);
                }
            }

            foreach (var val in innerDeps)
                details.Dependencies.Add(
                    new()
                    {
                        Name = val,
                        Version = "",
                        Mandatory = true,
                    }
                );
        }

        protected override CacheableIcon? GetIcon_UnSafe(IPackage package)
        {
            throw new NotImplementedException();
        }

        protected override IReadOnlyList<Uri> GetScreenshots_UnSafe(IPackage package)
        {
            throw new NotImplementedException();
        }

        protected override string? GetInstallLocation_UnSafe(IPackage package)
        {
            // Honor custom Scoop roots (SCOOP / SCOOP_GLOBAL) and both user and global installs,
            // returning the first that actually exists.
            string?[] roots =
            [
                Environment.GetEnvironmentVariable("SCOOP"),
                Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop"),
                Environment.GetEnvironmentVariable("SCOOP_GLOBAL"),
                Path.Join(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "scoop"
                ),
            ];

            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root))
                    continue;
                var path = Path.Join(root, "apps", package.Id, "current");
                if (Directory.Exists(path))
                    return path;
            }

            return null;
        }

        protected override IReadOnlyList<string> GetInstallableVersions_UnSafe(IPackage package) => [];
    }
}
