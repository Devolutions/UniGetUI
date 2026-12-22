# UniGetUI - Copilot Instructions

## Project Overview

UniGetUI is an Avalonia desktop app (C#/.NET 10) providing a GUI for CLI package managers (WinGet, Scoop, Chocolatey, Pip, Npm, .NET Tool, PowerShell Gallery, Cargo, Vcpkg).

Solution entry points:
- `src/UniGetUI.Windows.slnx` - official Windows solution; builds the Avalonia app and Windows-specific package-manager integrations
- `src/UniGetUI.Avalonia.slnx` - cross-platform Avalonia solution

## Architecture

The codebase follows a **layered, modular structure** with ~40 projects:

- **`UniGetUI.Avalonia/`** - Avalonia entry point, AXAML pages, controls, and app shell (`Program.cs`, `Views/MainWindow.axaml`)
- **`SharedAssets/`** - shared app icons, symbols, and utility scripts used by packaging
- **`UniGetUI.Core.*`** - Shared infrastructure: `Logger`, `Settings`, `Tools` (includes `CoreTools.Translate()`), `IconEngine`, `LanguageEngine`
- **`UniGetUI.PackageEngine.Interfaces`** - Contracts: `IPackageManager`, `IPackage`, `IManagerSource`, `IPackageDetails`
- **`UniGetUI.PackageEngine.PackageManagerClasses`** - Base implementations: `PackageManager` (abstract), `Package`, helpers (`BasePkgDetailsHelper`, `BasePkgOperationHelper`, `BaseSourceHelper`)
- **`UniGetUI.PackageEngine.Managers.*`** - Concrete manager implementations (one project per manager: `WinGet`, `Scoop`, `Chocolatey`, `Pip`, `npm`, etc.)
- **`UniGetUI.PackageEngine.Operations`** - Install/update/uninstall operation orchestration
- **`UniGetUI.Interface.*`** - Enums, telemetry, background API

## Adding a New Package Manager

Each manager extends `PackageManager` and must override three abstract methods:

```csharp
protected override IReadOnlyList<Package> FindPackages_UnSafe(string query);
protected override IReadOnlyList<Package> GetAvailableUpdates_UnSafe();
protected override IReadOnlyList<Package> GetInstalledPackages_UnSafe();
```

Each manager also provides three helper classes (in a `Helpers/` subfolder):
- `*PkgDetailsHelper` extends `BasePkgDetailsHelper` - overrides `GetDetails_UnSafe`, `GetInstallableVersions_UnSafe`, `GetIcon_UnSafe`, etc.
- `*PkgOperationHelper` extends `BasePkgOperationHelper` - overrides `_getOperationParameters`, `_getOperationResult`
- `*SourceHelper` extends `BaseSourceHelper` - overrides `GetSources_UnSafe`, `GetAddSourceParameters`, etc.

The constructor sets `Capabilities`, `Properties`, and wires the helpers. See `src/UniGetUI.PackageEngine.Managers.Scoop/Scoop.cs` as a clean reference implementation.

## NuGet-backed managers (.NET Tool, PowerShell, PowerShell 7, Chocolatey)

These four managers share `BaseNuGet` / `BaseNuGetDetailsHelper`, which talk to a NuGet feed
over HTTP. Each source picks its protocol independently, in `NuGetV3ServiceIndex.GetServiceIndexUrl`:

- A source URL with the `file` scheme - what `new Uri()` produces for a local folder or a UNC
  share such as `C:\packages` or `\\server\share` - is a **local folder feed**, served by
  `NuGetLocalFeed`. There is no HTTP endpoint to call, so search, details, icons, versions and
  updates read the `.nupkg` files and their embedded `.nuspec` straight from disk. This check
  runs before the V3 one, everywhere.
- A source URL whose path ends in `index.json`, or whose last path segment is `v3`, is a
  **NuGet V3** feed. Its service index is fetched once per session and cached.
- Every other source URL is treated as a **V2/OData** feed and keeps the legacy code path.

Detection is purely by URL shape, so it costs no probe request and no V2 feed changes behaviour.

A local folder feed is scanned at most three directories deep, which covers both the flat layout
and the `<id>/<version>/<id>.<version>.nupkg` layout, and each parsed manifest is cached against
its file's size and write time. Installers on such a feed are copied from disk instead of being
downloaded (`DownloadOperation`), which refuses a destination that is the package file itself.

Every `.nupkg` in the folder is opened during a search, so its contents are treated as untrusted:
a manifest is rejected above 4 MiB (checked against the declared size *and* while decompressing,
since the declared one can lie) and parsed with DTD processing prohibited, and an embedded
`<icon>` is extracted under the same bounds into the package's icon cache directory, named from
the package version, a digest of the archive's path, write time and size, and an allow-listed
extension - never from the entry path, so a crafted entry name cannot escape that directory, and
two feeds carrying the same id and version keep their own icons. Note that `GetIconLocal` re-reads
a replaced archive whichever way its timestamp moved, but `Package.GetIconUrlIfAny` caches the
resolved address for the process against the package's versioned hash, so a package replaced in
place under the same version keeps showing the icon it had until a restart.

### V3 resources used

| Resource `@type` | Used for |
|---|---|
| `SearchQueryService` (3.5.0 → 3.0.0-beta → unversioned) | package search |
| `PackageBaseAddress/3.0.0` | version enumeration, update detection, `.nupkg` and embedded-icon URLs |
| `RegistrationsBaseUrl` (3.6.0 → 3.4.0 → 3.0.0-rc → 3.0.0-beta → unversioned) | package metadata, listed/unlisted checks; versions, `.nupkg` URLs and metadata when there is no `PackageBaseAddress` |

A feed needs `PackageBaseAddress` or `RegistrationsBaseUrl` to be usable. If it advertises no
`SearchQueryService` — or its search returns nothing — search degrades to an exact
package-id lookup against the flat container. Flat-container version lists include unlisted
versions, so an update candidate is confirmed against its registration leaf before being
surfaced. A version index answering 404 means the package is not on that feed, not a failed
check, since .NET Tool asks every configured feed about every installed tool.

A registration-only feed (JFrog Artifactory serves no flat container) is read through its
registration index instead: versions come from its pages, fetching only the pages above the
installed version during an update check; the `.nupkg` URL comes from the registration leaf;
and metadata comes from the version's page entry when the leaf carries no `catalogEntry`.
None of this runs for a feed that has a flat container.

On V2, Artifactory's `GetUpdates()` cannot be trusted: it answers a batch of more than one id
with nothing, even with `includeAllVersions=true`, and a single id only for some packages. A
source whose responses carry `X-Artifactory-Id` or `X-JFrog-Version`, or the
`http://jfrog.com/xmlns/nuget/` namespace in their body (which survives a proxy that strips
headers), therefore skips `GetUpdates()` after its first answer, and on later checks for an hour,
and each installed package is looked up by id instead.
On other servers, when the first `GetUpdates()` batch answers 404, 405, or 501 (such as Azure
Artifacts V2, which does not implement `GetUpdates()`), update checking falls back to per-id
lookup and remembers the source for an hour once `FindPackagesById()` responds over HTTP; if
`FindPackagesById()` also fails or is unreachable, the failure is reported and the source is not
remembered. When every `GetUpdates()` batch comes back empty with HTTP 200, one
`includeAllVersions=true` request tells "nothing is newer" (still empty: stop there) from "this
server ignores the request", which leads to the same lookup by id.

For V2 substring search (`UseSubstringSearch`, used by Windows PowerShell), `Packages()` filters
with `substringof('<lower>',tolower(Id))` (for case-insensitive matching on case-sensitive OData
feeds such as Azure Artifacts V2) and `IsLatestVersion` / `IsAbsoluteLatestVersion` (without
`eq true`, which Azure Artifacts V2 rejects with HTTP 400); if a feed still rejects the first
`Packages()` request with 400, 404, 405, or 501, search falls back to `Search()` and remembers
that source for an hour on success.

That lookup runs for several packages at once (`NuGetV3Client.MaxConcurrentRequests`); a failure
looking up one package is logged against that package alone, and once the feed cannot be reached
the remaining packages are skipped with one error instead of one each. It asks
`FindPackagesById()?$filter=IsLatestVersion` (`IsAbsoluteLatestVersion` with
pre-releases) without `semVerLevel`, because Artifactory ignores `IsLatestVersion` when
`semVerLevel=2.0.0` is present. Every response is read as a version listing: the newest listed,
eligible version above the installed one wins, and `next` links are followed, so a server that
ignores the filter costs pages, not a wrong answer. Paging stops at a link already fetched or a
page that adds no version, since some servers answer a paged link with the first page again.
When the filtered request lists nothing for the id (or is rejected with 400/501), the full
`FindPackagesById()?semVerLevel=2.0.0` listing is read instead. Versions published in 1900 are
unlisted and skipped. Packages no version of which is listed are named in one log line per
source with whether credentials were sent; a response whose entries cannot be read is logged with
its beginning. V2 version lists follow `next` links, up to 50 pages.

V2 entries, in search and update results alike, are read without assuming one server's
serialization: an `<entry>` may carry attributes, the data-service properties may use any
namespace prefix, and an `Id` or `Version` missing from one place is taken from the other. Update
results prefer the `Id`/`Version` elements; search prefers the `Packages(Id='…',Version='…')` link,
as it always has, because galleries put the normalized version there and the original one in the
element.

### Fallback behaviour

There is no V2 fallback for a URL that looks like a V3 service index: such a URL is not a
valid V2 root, so a failed or malformed service index is reported as an error rather than
retried against a fabricated V2 endpoint. V2-only feeds never enter the V3 path at all.

### Which feed is which

- **.NET Tool** — the enabled sources of the user's NuGet configuration, read (not edited) by
  `DotNetSourceHelper` from `dotnet nuget list source --format Detailed` run in the user profile
  with `DOTNET_CLI_UI_LANGUAGE=en`, so `disabledPackageSources` and the whole config hierarchy
  apply as they do for `dotnet tool install`. Output it cannot read, or a failed command, falls
  back to nuget.org. The files from `dotnet nuget config paths` supply `packageSourceMapping`
  (an installed package is never sent to a feed the mapping does not allow for its id) and basic
  `packageSourceCredentials` (clear text, or DPAPI-encrypted with the `NuGet` entropy on
  Windows; a closer file's entry wins even when it cannot be used, such as one restricted to
  `negotiate`). `NuGetFeedCredentials` keys each credential by its feed, since feeds sharing a
  server (Azure Artifacts) carry different ones, and sends it only on requests made for that
  feed and only to that feed's own server; every request site passes the feed it belongs to.
  The snapshot is kept until a config file's write time changes, or for ten minutes. Updates are
  checked on every enabled feed and the newest wins; the feed at nuget.org's URL is always
  `DefaultSource`, whatever its key. `dotnet tool list` names no feed, so installed tools sit
  under nuget.org when it is enabled, else the first feed, and `InstalledPackagesKeepTheirSource`
  is false so loaders match them to updates and search results from any feed by id. Search
  filters on `packageType=DotnetTool` on V3 feeds and local folders; V2 feeds have no such
  filter and may list libraries. Icons and installer downloads do not carry credentials.
- **PowerShell / PowerShell 7** — sources are enumerated from `Get-PSRepository` (or
  `Get-PSResourceRepository` on PowerShell 7), so the URL is CLI-owned identity
  (`PowerShellSourceHelper` compares it literally to choose `Register-PSRepository -Default`)
  and must not be rewritten. Both helpers ask for an untruncated two-column table and read it by
  column position (`ManagerTable`), because a repository name or path containing a space breaks
  whitespace splitting and a long location is otherwise cut by `Format-Table`; a location that
  is not an http URL - a folder or a UNC share - is kept rather than discarded. The PowerShell
  Gallery serves no V3 service index, so it stays on V2; a V3-capable custom repository (Azure
  Artifacts, GitHub Packages, JFrog, MyGet) is picked up automatically.
- **Chocolatey** — sources come from `choco source list` and `community.chocolatey.org` serves no
  `index.json`, so it stays on V2. Note that only its updates and version listing are CLI-driven;
  its search, details and icons run through the shared `BaseNuGet` HTTP path.

V3 has no `IsLatestVersion`, so the client picks "latest" itself using the comparator described
in the next section.

## Uv (uv tool)

`UniGetUI.PackageEngine.Managers.Uv` (id `uv`) runs Astral's `uv tool` subcommand to manage
Python CLI tools installed into uv's isolated tool environments.

- The shared `UniGetUI.PackageEngine.Managers.Generic.PyPI` project backs both uv and Pip:
  `PyPIIndexClient` serves the `/simple` project-name list and search matches, one
  `pypi_simple_index.cache` file backs both managers, and the parsed names are held in memory
  only while searches are being made (`MemoryCacheIdleLifetime`); `PyPIProjectClient` serves
  latest-version lookups, and Pip keeps its own in-memory ETag cache of resolved versions on
  top of it.
  `PyPIProjectClient.ParseVersions` orders releases newest first, drops releases whose every
  file is yanked, and drops pre-releases unless asked, so uv's version dropdown lists stable
  releases only; uv's `ListVersionsForUpdateSelection` override keeps pre-releases available
  to within-major update selection, as Pip does.
- `uv python list --output-format json` is the interpreter catalogue; a row with a non-null
  `path` is installed, one with a non-null `url` is downloadable. `UvPythonService` parses it
  and `UvPkgOperationHelper.ListPythonInterpreters()` exposes it to the install-options dialog
  through the `ManagerCapabilities.SupportsCustomPythonInterpreters` capability.
- The Python a tool runs on is persisted as `InstallOptions.Uv_PythonRequest`,
  `Uv_ManagedPython` (tri-state string, "" lets uv decide) and `Uv_NoPythonDownloads`;
  `ApplyOperationOverrides` (called from the top of `PackageOperations.PerformOperation`, so
  both the local and the agent-broker paths) copies them into `package.OverridenOptions`, and
  `UvToolInstallRecords` remembers the original request so an upgrade reuses it.
- Tests feed verbatim `uv` CLI output into the parsers and option plumbing (no process is
  launched); the `UvToolInstallRecords.TestPathOverride` hook keeps the records file inside
  the test sandbox.

## macOS installer packages (.pkg, .dmg and .zip)

`UniGetUI.PackageEngine.Managers.MacPkg` (id `pkg`, macOS only) installs IT-published `.pkg` and
`.dmg` files through the Software Catalog; the administrator workflow is in `docs/PKG_FEEDS.md`.
Its format-agnostic parts live in the shared feed project described in the next section.

- Its sources are not added from the UI: each catalog of the machine-wide `SoftwareCatalog.json`
  that has a `pkgFeed` declares one, named by the catalog's id and shown by its name
  (`CatalogFeeds`, `InstallerFeedSource`), with `Sources.CanBeEdited` false. The catalog page
  then lists every package of that feed in the catalog (`SoftwareCatalogViewModel.ExpandPkgFeedsAsync`).
- A feed is a `file:` folder whose `.pkg` files are read directly, or an `https:` folder read through
  the `index.json` that `unigetui pkg-index <folder>` writes (`PkgIndexCommand`, an `IFeedIndexer`).
- Identity comes from the file itself: for a `.pkg`, `XarArchive` + `PkgMetadata` (the first
  component of a Distribution, else `PackageInfo`, plus its outermost app); for a `.dmg`,
  `DiskImage` mounts it read-only and reads the app at its root. Installed state comes from
  `pkgutil` receipts (`PkgReceipts`), else from that app being in place under its bundle id (`AppBundle`).
- Icons come from the app too: a `.dmg`'s app, or the app's `Info.plist` and `.icns` found in one
  forward pass through a `.pkg` payload (`PkgPayload`, gzip'd odc cpio). They are converted with
  `sips` once per file version into the icon cache; the manager sets `SupportsCustomPackageIcons`,
  without which the base `GetIcon` never asks it.
- Installs run in-process (`IManagedPackageOperationHelper`): stage a private copy, verify the
  index hash, the package identity and its Gatekeeper verdict (`spctl --assess`, waived only by a
  catalog's `allowUnsignedPackages`), then `installer -pkg`, or `ditto` of a `.dmg`'s app into
  `/Applications`, as root through `osascript ... with administrator privileges`. Every tool is run
  through `Tool`, which drains both pipes. `ManagerCapabilities.CanUninstall` is false, and the UI
  refuses uninstalls for such managers; `InstalledPackagesKeepTheirSource` is false (as for
  Chocolatey), so catalogs sharing a feed all see its installed packages.
- A `.dmg` may hold one app or one `.pkg` (`WrapsPackage`, recognized by receipt); a `.zip` holds one
  app, read with `ZipApp` and extracted with `ditto`. `PkgInstaller.PrepareAsync` stages and checks
  every kind and returns the one root command to run.
- `unigetui pkg-helper` (`PkgHelperCommand`) is an optional root LaunchDaemon on a Unix socket. A
  client sends only catalog id, package id and version (`PkgHelperClient`); the helper resolves the
  feed itself from the catalog, refuses paths standard users could change (`TrustedPath`), then
  runs the same `PrepareAsync`. Installs fall back to the administrator prompt when it is absent.
- Behind the prompt, a UniGetUI that standard users cannot replace runs itself as root
  (`pkg-helper install-item`, `PkgElevatedInstall`), so staging and checks happen where the user's
  own processes cannot swap the package; only an unprotected build (such as a dev build) checks it
  before the prompt instead.
- The Catalog Editor's **Package feed** dialog (`PkgFeedEditor`, `PkgFeedEditorViewModel`) edits
  `pkgFeed`/`allowUnsignedPackages` and previews a feed through `PkgFeedInspector`.

## Installer feeds shared by macOS and Windows

`UniGetUI.PackageEngine.Managers.Generic.InstallerFeeds` holds what does not depend on the file
format: the catalog's feed declarations (`CatalogFeeds`), feed locations and index path checks
(`FeedLocation`), the cached folder/web listing with its last-known fallback (`FeedListing<TItem>`),
the `index.json` schema (`FeedIndex`), sources (`InstallerFeedSource`, `InstallerFeedSourceHelper`),
staging (`FeedStaging`) and the `pkg-index` command (`FeedIndexCommand` over an `IFeedIndexer`).

One `pkgFeed` and one `index.json` serve both platforms. macOS entries stay under `packages`, the
key older Macs read in full, and Windows entries go under `windowsPackages`, which they ignore, so a
Mac never lists an installer it cannot run, whatever its release. Each reader also refuses entries
whose file extension it does not own. `pkg-index` writes its own platform's list and keeps the other
one while its files still hash the same, so a mixed folder is indexed by running it once on each.

## Windows installer packages (.exe and .msi)

`UniGetUI.PackageEngine.Managers.WinInstaller` (id `installer`, Windows only) is the Windows
counterpart of `pkg`; the administrator workflow is in `docs/WINDOWS_INSTALLER_FEEDS.md`.

- Identity comes from the file: an `.msi` through msi.dll (`MsiDatabase`: Property table and the
  summary Template), keyed by its `UpgradeCode`; an `.exe` through a managed, bounded PE reader
  (`PeReader`: version resource, sections, appended data, largest icon) and `InstallerKinds.Detect`
  (Inno Setup, NSIS, WiX Burn, InstallShield). A `<name>.json` beside the file
  (`InstallerManifest`) fills in or overrides anything, and is required for an unknown installer's
  silent switches. `pkg-index` bakes all of it into the entry's `windows` block.
- Installed state comes from Apps and Features (`ArpEntries`, both registry views of HKLM and
  HKCU), matched by `InstalledMatcher`: the manifest's `uninstallKey`, else an MSI's related
  products or a bundle's `BundleUpgradeCode`, else, for an `.exe` only, its cleaned display name
  with an agreeing publisher. `InstallReceipts` remembers the registered version an install left,
  so an installer whose `DisplayVersion` differs from its own version is not offered forever.
- Installs run in-process (`WinInstallerRunner`): stage a private copy held open against writes,
  verify the index hash, the identity (re-read with the original manifest) and Authenticode
  (`Authenticode`, WinVerifyTrust, waived only by `allowUnsignedPackages`), then run it silently,
  an `.msi` through `runas` unless it is per-user, an `.exe` unelevated unless its manifest says
  `"scope": "machine"` (Inno and Burn elevate themselves; ERROR_ELEVATION_REQUIRED retries
  elevated); `ProhibitElevation` refuses. Uninstalls run the registered command made silent and,
  for an `.exe`, wait for the entry to disappear, since NSIS uninstallers return at once. An entry
  elevates only when it is per-machine, which for Windows Installer products comes from their
  `AssignmentType`, not the hive: per-user MSI products are registered under HKLM too.
- Tests swap `ArpEntries.Source`, `InstalledMatcher.RelatedProducts`, `Authenticode.Verify` and
  `WinInstallerRunner.RunProcess`; `WinInstallerTests` builds real `.msi` fixtures through msi.dll
  and `.exe` fixtures from `cmd.exe` plus an appended NSIS or Inno header.
  `WinInstallerEndToEndTests` installs, updates and uninstalls real per-user MSI and Inno Setup
  packages (folder and web feeds, and through the operation classes) when
  `UNIGETUI_INSTALLER_E2E=1`, and per-machine ones behind UAC when it is `elevated`; otherwise
  they report as skipped.

## Version comparison across ecosystems

`CoreTools.VersionStringToStruct` treats `-`, `_`, `/` and `#` as plain numeric separators and
drops the letters around them. That is correct for ecosystems where a trailing suffix is a build
or port revision, and wrong for ecosystems where it is a pre-release - the same string orders
the opposite way depending on the feed it came from:

| String | Debian / Scoop / Homebrew / vcpkg | npm / crates.io / NuGet | PyPI |
|---|---|---|---|
| `1.0.0-1` | **newer** (revision) | **older** (pre-release) | **newer** (implicit post-release) |
| `1.0.0rc1` | n/a | n/a | **older** (pre-release) |

So the comparison is per-manager, not global. `IPackageManager.CompareVersions(a, b)` returns the
usual negative/zero/positive, or `null` when two versions cannot be meaningfully compared:

- **Default** (`PackageManager.CompareVersions`) - the numeric comparison above. Used by WinGet,
  Apt, Dnf, Homebrew, vcpkg, Snap and Flatpak. WinGet adds its approximate installed versions on
  top: `< X` and `> X` (an installed version outside every range its manifests map) order by `X`,
  then `< X` < `X` < `> X`, as WinGet's own `Version` does.
- **`ScoopVersion`** in the Scoop manager project - a port of Scoop's own `Compare-Version`
  (`lib/versions.ps1`), which is what `scoop status` uses to call an app outdated. A dash
  revision stays newer (`7.1.2-35` > `7.1.2`), while a part matching `alpha|beta|rc|pre` ranks
  below the release and labels compare as text, so `7.7.0-preview.5` < `7.7.0-rc.1` < `7.7.0`.
  It returns `null` wherever Scoop reaches no verdict, including two `nightly` versions, and
  never falls back to the default.
- **`SemanticVersion`** in `UniGetUI.Core.Tools` - SemVer 2.0 with NuGet's fourth numeric segment
  allowed. Used by `BaseNuGet` (so Chocolatey, .NET Tool, Windows PowerShell and PowerShell 7),
  npm, Bun and Cargo.
- **`PythonVersion`** in `UniGetUI.Core.Tools` - PEP 440, matching Python's packaging library.
  Used by Pip and Uv.
- **`AlpmVersion`** in the Pacman manager project - a port of libalpm's `alpm_pkg_vercmp`
  (epoch, then version and release through rpmvercmp), so `1.0.1-1` is newer than `1.0-2` and an
  epoch outranks any version. Used by Pacman and AUR. It accepts every string, so it never falls
  back to the default.

Each override falls back to the base implementation when its own parser rejects the input, so an
unparseable version behaves exactly as it did before.

Four call sites consume it: `Package.NewerVersionIsInstalled()`, which decides whether an update
is offered at all; `BaseNuGet.KeepUpdatesNewerThanInstalled`; the
`UninstallPreviousVersionsOnUpdate` match, which removes superseded copies; and
`PackageManager.NewestVersionWithinMajor`, which picks the update offered in place of a skipped
major one (see the next section), so a wrong comparator there installs the wrong version. Display sorting
deliberately does not - those lists mix managers, and a comparison between two packages from
different ecosystems has no single correct answer.

When adding a manager, pick the comparator its registry actually uses. Getting it wrong hides
real updates or offers downgrades, and the tests in `PackageTests.cs` assert both directions:
that SemVer and PEP 440 managers order pre-releases below their releases, and that revision
ecosystems keep reading a trailing suffix as newer.

## Skipping major updates

The per-package `SkipMajorUpdates` install option hides an update whose first version number
changes (`Package.IsUpdateMajor`, relative to the installed version). Managers report only their
newest version, so hiding alone would also hide every later release of the installed major; for
managers that can update to an exact version, `PackageManager.GetAvailableUpdates` instead offers
the newest stable version within the installed major, marked with
`OverridenInstallationOptions.PinUpdateToNewVersion`, and `UpdateVersionPin` installs exactly that
version (as an explicit `Version`, which WinGet passes as `--version`).

- `CanUpdateToExactVersion` declares whether a manager's update can target a version. It defaults
  to custom versions + versions on update + version listing; WinGet narrows it to system winget,
  because bundled Pinget's `upgrade` has no `--version`. Without it the major update is only hidden.
- `IsEligibleUpdateTarget` rejects withdrawn releases (`false`) or stops the choice when their
  status is unknown (`null`): NuGet V3 checks the registration leaf, Cargo skips yanked crates.
  Override it when a manager's version list includes releases its own update selection excludes.
- `UpgradablePackagesLoader.ResolveSkippedMajorUpdateAsync` re-resolves a listed row before an
  update is launched or after its options are saved, and every update is checked again by
  `RefusalBeforeStart` before any pre-operation runs.

## Devolutions Agent broker

With `UseAgentBroker` on, `PackageOperation.PerformBrokerOperation` sends supported operations to
the Devolutions Agent package broker instead of running them, so that its policy can allow
elevated operations without a UAC prompt.

When the broker will not run an operation, UniGetUI runs it itself, as if the broker were off,
when that needs no prompt the user could not approve: the operation needs no elevation (it is not
requested elevated and the manager does not elevate itself; with `ProhibitElevation` set nothing
is requested elevated), or the user could approve the elevation prompt (a member of
Administrators, or UniGetUI already elevated) and `ProhibitElevation` is off. Anyone can run an
unelevated operation, and such a user could run the package manager as administrator anyway, so
the broker is a convenience for them, not a boundary. This applies only when the broker would
refuse the request before evaluating any rule - the Agent is unreachable or does not answer in
time, refuses this copy of UniGetUI, or has no valid policy - or through the policy's default decision (rule id `<default>`:
no rule covers it). A request an explicit rule denies, or that the broker refuses before
evaluating rules (`<validation-failure>`), still fails, so an administrator can still ban
something for everyone. Standard users keep the broker's verdict on elevated operations.
Only a request the Agent could take runs here because the Agent is away, refuses this copy or has
no policy. A request the Agent cannot take whatever its policy says (`BrokerRequestValidator`)
runs here only once the policy has been asked about it, so never while the Agent is away.
Once the policy has to be asked about what would run here (after a default denial, or for such
a request), an answer that does not come keeps the Agent's route. Rules match on nearly everything the Agent
refuses (pre/post commands, custom arguments, a custom location, processes to close,
uninstall-previous, the privileges), so only the arm32 architecture, which the Agent cannot name,
is left out of the request it is asked about (`BuildBareBrokerRequest`, which keeps the apps a retry closes, and is not
built when one of them has no executable to name); any other such request
stays with the Agent, which reports why it refuses it.

When the policy is what lets a run go here, it is asked about what would run here: with the
privileges the command has here (an elevated UniGetUI passes its token on), and as the local
command selects it (`UseLocalCommand`): the version it installs (`LocalTargetVersion`: an
install's saved version if the manager honors it, an update's pinned version, otherwise unknown,
since the manager may install a newer release than the one listed), and whatever the manager's
helper says its command selects (`IPackageOperationHelper.DescribeLocalCommand`): WinGet's
local-identifier retry, which names the installed entry without scope or architecture, and the
scope and architecture it leaves to WinGet when none is saved; PowerShell's scope, where the saved one wins over the detected one the request carries, no scope
for `Update-Module`, `Uninstall-Module` or its retry without `-Scope`, the version
`Uninstall-Module` names (none when the listed version is not a module version, or the
uninstall's custom arguments select one, abbreviations such as `-AllV` included), and its
`-AllowClobber` retry; Scoop's `--global` (else user scope, when its user root and that root's `apps`, `shims` and
`persist` folders are known to be the user's, as for a global package folder below; otherwise no scope), and the `--force` (a pinned update)
and `--purge` (removing data) it adds; the user scope of .NET Tool, npm, Bun and Cargo, whose commands run
for the current user with or without `--global`, except that one installing into a folder not known to be
the user's (a tool path, .NET's global tools folder, Cargo root or its `bin` folder, vcpkg's root or its `installed` folder, or Bun's global package or executable folder, from its
environment or the active global bunfig.toml's `globalDir` and `globalBinDir`, outside the profile, reached through a link (at any level, the folders above the profile included),
the profile's own included, named with a `..` component as configured, before it is normalized, relative, or that cannot be read; a bunfig.toml holding a Unicode
escape is not read, and a mention in a comment or a string value is not a setting) is asked about at every scope, and so is npm's global prefix, whose location npm's configuration
chooses, a local npm or Bun project found in a parent of the profile, below a workspace root outside it (a
`package.json` above it that declares `workspaces`, read as JSON, or cannot be read), or whose `node_modules` is not known to be
the user's (as for a global package folder, whose packages go to its `node_modules`; a local npm command, and the local listings, pass `--no-global`, so that
npm's own global setting cannot turn them global), and a local .NET tool manifest found there, or above the nearest one
up to one marked `"isRoot": true`, since dotnet looks further up for a tool the nearest one does not list
(with none, the two places an install would create one, neither reached through a link); Chocolatey's
machine scope, for every verb; Pip's `--break-system-packages` retry, and
its uninstall and any install or update without `--user`, which pass no scope; the version npm, Bun and Cargo pin, and the local name an npm
alias uninstall selects; and the tool path or root a .NET Tool or Cargo uninstall passes, as its
location (`LocalCommandShape.InstallLocation`), which the Agent's uninstall request does not name. A command that passes no scope leaves it to the package manager, so it is
asked about with no scope and at each scope the request can name (Pip's machine scope is sent as
none); an install or update that passes no architecture is asked about with none and as each
architecture the manager may pick (`LocalCommandShape.ArchitecturesItMayPick`: x86, x64 and arm64,
plus neutral for WinGet, x86 and x64 for Chocolatey without `--forcex86`, .NET Tool and Scoop
installs without `--arch`, and every Scoop update), and a saved architecture the command does not pass is dropped from the request.
Arguments a retry adds are refused, as a request the Agent
cannot check, for a manager whose custom arguments the Agent refuses. A command that may take the
package from any configured source (`AnySourceOf`: Chocolatey and .NET Tool installs and
updates, Scoop installs whose source is not a bucket the command can name (each bucket named by its URL as its own requests name it, the listing read as UTF-8), and Windows PowerShell's `Update-Module`, which updates each copy from the repository it
came from) is asked about with each source its configuration lists (Windows PowerShell's
every registered repository, one whose location is not a URL included; a row whose name cannot
be read fails the listing), under its configured name and
the name UniGetUI shows, read again before every attempt so that a source added since is asked
about too. The list runs the package manager, so it is read only when the policy is asked, off
the calling thread and within `SourceListingTimeout`; .NET Tool reads its NuGet configuration
anew for it, so a configuration file created since counts. A rule denying any of them keeps the
Agent's route; a list that cannot be read, takes too long, or names a Chocolatey source whose name
cannot be told from its location (rather than nuget.org alone, or nothing) means the policy
cannot be asked; a listing that takes too long is cancelled, which stops the process it runs.
A Cargo install or update is likewise asked about with every registry its configuration may take
the crate from instead of crates.io (`CargoConfiguration.ConfiguredReplacements`: `registry.default`,
`CARGO_REGISTRY_DEFAULT` and every `replace-with`, in the files `cargo install` reads: those of
`.cargo` in Cargo's home folder and each folder above it, and the home folder's own), by the name the
configuration gives it, since the Agent takes no URL for Cargo; a configuration that includes other
files, gives crates.io another location, or sets `CARGO_SOURCE_*` variables cannot be asked about.
Programs a retry closes first are asked about as kill actions, and the request the Agent would get
is checked with them, so one it refuses (Cargo's) never runs here merely because the Agent is
away; one whose executable is unknown, which would be closed by its process id, cannot be asked
about, and makes the request one the Agent cannot take, so it does not run here while the Agent is
away either. The local request is built while what building the command changed (elevation, for one)
still holds, so a command the Agent could not check keeps the Agent's route instead of failing
after its pre-operations; it is built while `OperationRoute.Probing` is set, so helpers keep no
state for an attempt that never runs (WinGet's installer trust). Every other build of an attempt's
command is such a probe too, and what it changes is given back, until the attempt has passed its
checks: only then is the command that runs built, under the overrides lock, so a refused attempt
keeps nothing either. The Agent route builds its request from the overrides and never keeps a
local command; once the Agent accepted an attempt, the helper is told
(`IPackageOperationHelper.PrepareAgentAttempt`), so WinGet keeps the installer trust its result
records. A run held to the policy this
way, and only one the policy was asked about, is marked
(`OperationRoute.HeldToAgentPolicy`): PowerShell 7 then passes `-Repository`, so the module comes
from the repository the policy was asked about, and so does Windows PowerShell's `Install-Module`. A managed installer that falls back to its process
command is checked again, since it may have changed it (Cargo's preserved build arguments), and
that command is prepared as an attempt's is, below; so is a command rebuilt because the manager's
executable was missing and found again. An
explicit rule against any of it keeps the Agent's route. What was asked about is remembered (`PolicyRequestKey`); an attempt that runs
differently, such as a retry that changes the privileges (Chocolatey), the scope (Pip) or the
arguments, is asked about again (`LocalAttemptPolicyRefusalAsync`) and fails on an explicit
refusal, or when the Agent cannot check it or does not answer, each with its own message. The
command is prepared after the policy answered, and another operation on the package may have
changed its privileges or the overrides that select what it does (WinGet's local identifier, a
scope) meanwhile: an attempt whose prepared command does not have the privileges asked about, or
was built from other overrides (`PolicyRelevantOverrides`), is asked about again
(`PreparedAsPolicyChecked`), at most three times. The overrides a request was asked about are
read under the same lock as the probe that built it (`LocalPolicyRequest.Overrides`), not when
the policy answers. Only a
step not checked before runs when the Agent is away; one that differs from what the policy
allowed does not. Only an answer of the policy is remembered: an attempt run while the Agent was
away, refused this copy or had no policy allowed nothing, so a retry after it is not taken for a
change.

Whether an operation needs elevation here is asked of the command that would run here
(`LocalAttemptNeedsElevation`), since some managers add it only while building that command
(Scoop's global scope, WinGet's portable links on the local route). That command is built with the
local route in the calling flow (`OperationRoute.Use`), which may be another run's: an uninstall
checks the install replacing it from its own run. With delegation on, WinGet's portable links need
elevation there whether or not the account can approve it, so a standard account keeps the Agent's
verdict rather than losing the command aliases. It is asked again before each
attempt of a run that went here because the Agent would not take it: an attempt retried after
access was denied (Chocolatey) can need elevation the first one did not, and fails for a user who
cannot approve it. The command that runs is checked for it again as it is prepared, under the
overrides lock, whether or not the policy was asked: another operation may have set elevation on
the package since.

A command that may take the package from any configured source lists them again before every
attempt, and asks again when one was added; one added between that listing and the moment the
package manager reads its configuration is not asked about, since the command reads the live
configuration rather than the list (passing the list instead would change which credentials and
mappings apply).

The route is decided once per run, before any pre-operation (`ResolveRouteAsync`, called from
`RefusalBeforeStartAsync`), by asking the Agent without running anything
(`/v1/package-operations/evaluate`). The persisted environment is read again before the decision,
and again before the check that precedes the pre-operations, since it can change what the local
command selects (`CARGO_HOME`, `CARGO_REGISTRY_DEFAULT`). Everything the route changes follows from
that one decision:

- An operation built for the Agent leaves kill/pre/post actions and uninstall-previous to it, and
  never reinstalls on update. It also builds those local actions, which `GetAttemptPreOperations`
  and `GetRunPostOperations` add when its run goes local. An update that would reinstall when run
  here keeps the Agent's route, since that needs the uninstall step planned at construction.
- `OperationRoute.ThroughAgent` carries the route to manager helpers; WinGet reads it instead of
  the setting (portable-link elevation, the local-identifier retry). It is held per asynchronous
  flow, started by `OnRunStarting`, so two operations on one package never see each other's route
  and code outside a run (the install options dialog) follows the setting.
- Automatic retries keep the run's route; the next run, retried or requested, decides again. A run
  built for the Agent that went local gives back the package overrides it learned here
  (elevation, `-AllowClobber`, WinGet's local identifier), field by field and only where they
  changed and still hold what this run left (another operation's retry may have set them since),
  since the Agent's request guards refuse some of them. What a run left is noted per field and per
  helper call (`OwnOverrides`): a field none of its calls changed is never its own, even when
  another operation changed it in between; a run that goes local again relearns them.
  Everything else, such as the scope the success handlers record, is kept.
- An update that runs here queues its uninstall-previous steps with `KeepsLocalRoute`: sent to the
  Agent, they would name no version and could select the copy the update just installed. With
  delegation on, such a step still asks the policy about its uninstall, and is checked for
  elevation the account cannot approve, before its kill actions and pre-command
  (`RefusalBeforeStartAsync`) and again before each attempt; it does not run when a rule denies it.
  It is never retried without its version (WinGet's retry when no manifest matches it), which could
  select the copy the update just installed, and starts naming it even when an earlier uninstall
  of that row left that retry behind. A copy whose version is unknown is not queued.
- An install whose uninstall prerequisite removes the package first, on the Agent's route, is
  refused before that uninstall runs unless the Agent allows the installation, so a denied
  reinstall never leaves the package removed. What the uninstall changed in the overrides, as they
  stood when the install was checked (a Pip scope, elevation), is given back once it succeeds, so
  the install runs as it was checked: only the fields that still hold what the uninstall left
  (`GiveBackOwnChanges`), since another operation on the package may have changed others meanwhile.
  An update's own uninstall-before-reinstall step gives its changes back the same way. An install built for the local route keeps them (Scoop's
  `--global` retry, for one), and each of its attempts is checked as it runs. An install that runs
  here because the Agent would not take it also keeps them, so before each attempt of its
  uninstall prerequisite, run here or through the Agent, the install is checked as it would then
  run, and the uninstall does not run when the install could not (`ReplacementInstallRefusalAsync`).
- Whether an operation is built for the Agent is read once, so its fixed actions always match.
- Programs locking the package's files are offered to be closed only after a run here. A retry
  that runs here closes them itself; one that goes through the Agent sends their executable names
  as kill actions, and is refused, before its pre-operations, when one of them has no executable
  the Agent could name. The same holds for the running app a "close the app" retry closes: where
  it is closed is decided with the retry's route, not when the retry is chosen.
- Manager helper calls that read or write a package's overrides take a per-package lock, so the
  route decision's probe, which gives back what building the local command changed, cannot
  interleave with another operation's synchronous helper calls on that package. A managed
  operation's asynchronous `TryPerformAsync` is not covered.
- Only an operation built for the Agent asks it. One built for the local route that finds the
  setting turned on since keeps the previous behaviour (Agent route, and a reinstall step refuses),
  and leaves its kill actions, pre/post commands and uninstall-previous to the Agent, whose request
  carries them: their local copies do not run (`RunsFixedPreOperation`, `RunsFixedPostOperation`),
  while a prerequisite operation still does.
- Once the route is the Agent, its verdict is final: a broker that goes away, or a policy that
  disappears, between the decision and the request fails the operation, and a request whose
  connection drops after it was sent never runs here, since the broker may already be running it.
- Managers that serialize their operations (`SerializesOperations`) take their turn on both routes.
  An attempt that runs here is checked in its turn, once the environment it runs with was
  refreshed (`CheckThenPerformLocalAttemptAsync`), since an operation before it may have changed
  what its command selects (`CARGO_INSTALL_ROOT`).
  A request sent to the Agent counts as running until a terminal status, or a refusal that starts
  no work, says otherwise. One still unresolved when the attempt ends (tracking timed out, a status
  query failed, a cancellation unconfirmed, or the execute answer lost) keeps its manager busy
  until the Agent reports it ended, for at most `BrokerUnresolvedOperationWait`. An unreachable
  broker does not end the wait, and a request whose answer was lost, having no id to ask about,
  waits the whole of it.
- A refusal of the evaluation request itself is left to the Agent path to report: unlike a refused
  capabilities request, it can be a policy decision.

The history records the scope of the copy an operation's command acted on
(`IPackageOperationHelper.OperatedScope`: the package's own, except where PowerShell's
`Install-Module` or PowerShell 7 pass the saved scope instead; through the Agent, the scope its
request named, `AgentRequestScope`), and a revert that reinstalls names it in the install options
too, since PowerShell installs at the scope they name before the package's. A revert also drops
the scope the saved custom arguments choose (`WithoutScopeArguments`: PowerShell 7's `-Scope`),
which would otherwise win over the recorded one. An update that acted on a copy at another scope
than the listed one, or at the scope its options chose when the listed copy's scope is unknown,
records no previous version, since the listed copy's may not be the one it replaced, and
cannot be reverted. The desktop and terminal interfaces share these rules (`OperationHistoryRevert`).

`PackageOperation.RanThroughAgent` tells which way the last attempt went. Once the route is
decided, before the pre-operations, the badges are raised again for either route, since asking the
Agent applies the manager's elevation requirements: an operation the Agent runs raises them with
`BadgeCollection.ThroughAgent`, so its card shows the Agent instead of the UAC shield, and the
history keeps `OperationHistoryRecord.RanThroughAgent`, shown beside the status as an icon and in its
tooltip and screen-reader name. A queued
card shows only the elevation the manager's helpers requested; one that runs here also shows what
the route decision found building its command (Scoop's global scope) and this process's own; for
a manager the Agent supports, that command is built for the badge even when the Agent's route was
not asked about it (delegation off). The
history says an operation ran with administrator privileges only when it did run here: a process
reported an exit code (a canceled one only once its command printed a line of its own, not
the elevator's, pkexec's notice that the incident was reported included), or the manager's own installer code ran it (`CompletedInProcess`: it
succeeded, or started its installer, even one that then failed), reporting through
`ManagedRunElevation` whether it started anything elevated (an MSI through
`runas`, or an Inno or Burn installer whose per-machine entry it changed, wrote again or registered
in the other registry view, which `ArpEntry.LastWritten` and the entry's hive and view tell; on
macOS, a root command behind the administrator prompt that wrote `PkgInstaller.RootCommandStarted`
before failing, or a root helper's result saying `installerStarted`). A canceled record with exit code 999 is a dismissed prompt, even one written before
`ElevationPromptDismissed` existed. Source operations record the same: whether they ran through the
elevator, and whether its prompt was dismissed or refused. pkexec passes a command's own exit code
through, so its 126 or 127 counts as a refusal only with pkexec's own error, which it prints in
English whatever the language. The badge's probe of the local command
works on a copy of the package's overrides that only its flow sees (`IsolatedOverrides`), so a
build that waits for a WinGet catalog holds no lock, and the badge never waits for that lock: when
another operation holds it, the badge shows what it last read under it, and before any such read
keeps what it shows. Both front-ends take the history record when the run ends
(`RunEnded`), before a retry can change the operation, and write it on a worker;
`OperationHistoryStore.Add` keeps the records in timestamp order and drops the oldest, since a run
may be saved after one taken later.

The administrator settings page groups the Agent under one section (`DevolutionsAgentSection`),
whose main switch is **Update installed apps without administrator prompts**
(`ElevatedUpdatesSetting`). It is on when `UseAgentBroker` is on and the policy allows elevated
updates (`ElevatedUpdatesRule.Inspect`): through another enabled Allow rule that covers every
plain update, elevated or not (one limited to elevated requests misses Chocolatey's first,
unelevated one), through an Allow default decision, or through the rule UniGetUI manages
(`unigetui-elevated-updates`), looked at last and only while its decision, match and constraints
are still what UniGetUI writes. A rule with that id an administrator edited is theirs: it counts as
another rule when it allows the updates, and otherwise keeps the switch from being turned on, so it
is never replaced or removed. An enabled Deny rule covering elevated updates (`BlockedByRule`), audit mode, under which
the Agent also runs what the policy denies, or validity dates today falls outside of, under which
the Agent refuses everything, keeps the switch from being turned on; audit mode is explained
first, since it lets through what a Deny rule denies. While such a Deny rule hides the managed
rule, which would let the updates through again once the Deny rule is gone, the section offers
to remove it (`CanRemoveHiddenRule`), through the same path as turning the switch off, and says
it was removed only when the policy left has no rule with its id (one edited since is kept). While operations are delegated, audit mode
also counts as on, whatever the rules say. Turning it off fails, without touching anything, when
the policy cannot be read, is in audit mode, or another rule or the default allows the updates,
which every read checks again, the one after a conflict included. Turning it on reads and checks
the policy again, even when another rule already allows the updates, and adds the
managed rule when nothing allows such updates yet, creating a deny-by-default policy when the
Agent has none, then turns on `UseAgentBroker`. The write goes through the policy editor's own
path (`ElevatedUpdatesPolicyService`: Agent validation, then the signed elevated helper, one UAC
prompt). When someone changed the policy meanwhile, including a write that another writer
superseded right after it was saved, it reads the policy again once and reports the change as
applied only if that policy already has it; it never writes a second time, since each write starts
its own elevated helper and so its own prompt. A write saved and then superseded still counts as
written when the policy read again keeps its rule unchanged, so it is taken back like any other.
A write whose result is unknown is read again the same way, without a second write, and counts as
written when the policy read again has its rule, since it may have committed. When that policy
does not have it yet, the change fails saying the write could not be confirmed and may still take
effect, not that someone else changed the policy. While the
Agent does not answer, the switch keeps what it last confirmed, a change just applied from the section or the tip included
(`ElevatedUpdatesChangedEventArgs.AppliedValue`), except that delegation turned off or
elevation prohibited here turn it off. Turning it off removes the managed rule only,
and turns `UseAgentBroker` off when no enabled Allow rule is left, unless the policy's default
decision is Allow, which still lets the Agent run other operations, or an enabled Deny rule is
left, which delegation keeps enforcing; a rule the administrator wrote
is never touched. On a standard account, delegation also means that installs and uninstalls that
need administrator rights and that no rule allows are refused instead of prompting (those that need
none still run here), which the description says, and the tip confirms in a dialog before
turning it on.

- The managed rule goes last, so every rule an administrator wrote is evaluated before it. It
  matches plain updates only, elevated or not: its match excludes custom arguments, commands,
  locations, hash skipping, interactive and pre-release runs, processes to close and
  uninstall-previous, so such an update gets the default decision and the administrator prompt
  instead of an explicit denial, and its constraints are all false as a second guard. Matching
  unelevated updates too keeps the Agent's route for a manager that asks for elevation only after
  access is denied (Chocolatey). A policy rule must name at least one criterion, so "allow
  everything" is written as every operation.
- Delegation is changed through `AgentDelegation.Set`, which reloads a loaded or loading updates
  listing, since WinGet lists the updates it can only apply by reinstalling only while nothing is
  delegated. It waits for the scan in progress, since a reload asked for during one is dropped, and
  reloads the listing only, so it starts no automatic updates. While Scoop is in use, the settings
  card and the tip also say that delegation makes updates of Scoop apps installed for all users
  fail: they run elevated, which the Agent refuses before evaluating any rule, so the policy cannot
  be asked about running them here.
- The tip's toast stays short, since it is narrow and cut after a few lines: what turning it on
  changes besides updates (`ElevatedUpdatesTip.DescribeConsequences`) is read and confirmed in a
  dialog when its button is pressed, since delegation may have changed while the toast stayed open. What the update's run left (whether its manager learned elevation, its route, programs it
  closed, WinGet's local retries, its options) is read when it succeeds, since a retry or the run's end
  changes it (a run built for the Agent that went local gives elevation back once it ends); the check
  itself runs in the background, so it neither delays the other success handlers nor fails the update.
- The **Delegate package operations** switch is disabled while the main switch or the tip applies
  a change (`ElevatedUpdatesSetting.IsChanging`, `ChangeStarted`; changes run one at a time), and
  the result of a change, or why it was undone, is announced to screen readers. An Agent error
  without a translated message of its own is shown bounded and without control characters.
- Policy writes need an installation standard users cannot replace
  (`PackagedPolicyWriteElevationEligibility`), so a development build shows the switch disabled.
- After an update succeeds that UniGetUI ran elevated itself, `ElevatedUpdatesTip` offers once
  (`ElevatedUpdatesTipShown`) to turn the switch on, only when the Agent answers and the switch can
  be turned on from here. The update must be one the managed rule allows, judged on the request it
  would send (the location included, such as a WinGet portable package's detected folder), must
  not uninstall first or have closed programs first (`ClosedProgramsFirst`), and the package's saved
  options, which its next update runs with, must ask for such an update too, whether or not the
  Agent has a policy. No rule of the policy may deny that package's elevated update
  (`AgentPolicyDeniesElevatedUpdateAsync`), asked about as the next update would send it: without
  what a retry of the last run left in the overrides, and with what the manager changes in its
  options (`ApplyOperationOverrides`, such as WinGet's architecture), and with no version, since
  the one it will install is unknown: the Agent matches such a request with every Deny rule limited
  to versions, whichever they are, so a policy with one that applies to the package gets no tip.
  Whatever the policy, the Agent's capabilities must cover that next update as it would be sent
  (`BrokerRequestBuilder.CapabilitiesAccept`: manager, operation, scope, architecture, custom
  parameters and location). The next update must also get
  the elevation this one succeeded with through the Agent (`NextUpdateGetsElevationThroughAgentAsync`):
  its saved options or the manager ask for it (Chocolatey does when it cannot write to its folder,
  on either route), not elevation learned during this run, since the Agent may not stream the output
  that would tell the next update to retry elevated, nor a one-off "Update as administrator"; and the Agent must accept that elevated
  request (`BrokerRequestValidator`, which refuses elevation for Pip, npm and others). Updates that
  succeed while one is checked wait their turn (`TipCandidates`) and are checked after a check that
  rejects only its own package. The settings card and the
  toast after turning it on say that updates from installer feeds still ask for approval, and that
  options the Agent cannot run (`BrokerRequestValidator`: Chocolatey's custom arguments, pre/post
  commands on an elevated run) make an update fail until they are removed, since such a request
  stays with the Agent rather than running here. It counts as shown only once the window was visible to
  show it, so automatic updates in the background do not use it up.

## Third-party notices

Every release ships `THIRD-PARTY-NOTICES.txt` and `.json` next to the binaries, generated from the
build by `scripts/generate-third-party-notices.ps1` (a copy of RDM's license tool lives in
`scripts/third-party-licenses/`, see its README). The About page and the TUI About dialog read the
JSON through `ThirdPartyNotices` in `UniGetUI.Core.Data`; there is no hand-maintained license list.

- A new NuGet package is picked up on its own; content no build output describes (a font, an icon
  set, a file copied without metadata) goes in `config/manual-components*.json`.
- Bumping `Devolutions.Pinget.Cli.Rust` requires running `Update-PingetCrates.ps1`, or the release
  fails: pinget's Rust crates are listed from a file generated for its exact version.
- Never commit a notices file generated locally to `src/UniGetUI.Avalonia/ThirdPartyNotices/`; a
  release opens the pull request that updates it.

## Build & Test

```shell
# Restore & test (from src/)
dotnet restore UniGetUI.Windows.slnx
dotnet test UniGetUI.Windows.slnx --verbosity q --nologo /p:Platform=x64

# Publish release build
dotnet publish src/UniGetUI.Avalonia/UniGetUI.Avalonia.csproj /p:Configuration=Release /p:Platform=x64 -p:RuntimeIdentifier=win-x64
```

- Target framework: `net10.0-windows10.0.26100.0` (min `10.0.19041`)
- Build generates secrets via `src/UniGetUI.Avalonia/Infrastructure/generate-secrets.ps1` and integrity tree via `scripts/generate-integrity-tree.ps1`
- Self-contained, publish-trimmed (partial), Windows App SDK self-contained
- Tests use **xUnit** (`[Fact]`, `Assert.*`)

Windows release installers must be signed **during** Inno Setup compilation: `SignTool=azsign`
and `SignedUninstaller=yes` sign both the temporary setup engine and the final `.exe`.
Only local builds, test fixtures and dry runs pass `/DUnsignedInstaller`. Before upload,
`scripts/verify-inno-signatures.ps1` verifies both images against the signed app host for
that architecture; signing only the outer file breaks installs under Smart App Control.

The `.NET Tests` workflow runs the two format gates (`format`), the Windows build/tests, the
full-trim NativeAOT publish and, on Ubuntu, the Linux and macOS self-update tests
(`test-linux-self-update`, which the Windows job reports as skipped) in parallel jobs.
`test-codebase` is the aggregate gate and requires all four to succeed. That Ubuntu job also runs `LinuxDesktopEntryTests` from `UniGetUI.Tests`,
which builds for the portable framework off Windows; a test there that needs a Windows-only
manager goes under `#if WINDOWS`.
The Windows tests are split into three shards on separate runners, listed in
`scripts/run-test-shard.ps1`: `engine-windows` and `engine-portable` each take one framework of
`UniGetUI.PackageEngine.Tests` plus a few named projects, and `app` builds the whole solution and
runs every other test project, so a new test project runs there without being listed. Rebalance
the table when a shard grows much slower than the others. Inside a shard test hosts stay serial
(`/m:1`) because suites share on-disk state; run a shard locally with
`pwsh scripts/run-test-shard.ps1 -Shard app -Build`. NativeAOT
already checks full trimming, so do not add a second warning-only full-trim publish.

Do not copy and rename system executables to create process-test fixtures: endpoint
protection flags launching these copies as executable masquerading. Process tests
must not terminate unrelated processes on the developer's machine.

### Formatting (required before every commit)

The PR check (`.github/workflows/dotnet-test.yml`) fails on any whitespace or code-style diff, even when the build and tests pass. After changing any C# file, apply both formatters from the repo root and commit the result:

```shell
dotnet format whitespace src --folder
dotnet format style src/UniGetUI.Windows.slnx --no-restore
```

To reproduce the CI gate exactly, add `--verify-no-changes --verbosity minimal` to both commands; they must exit with code 0. Run both — `whitespace` and `style` catch different issues, and passing one does not imply passing the other.

## NativeAOT and Trim Safety

Release packages are self-contained, fully trimmed NativeAOT binaries on every supported RID. Treat NativeAOT safety as a non-negotiable production requirement: changes must work without runtime-generated code or metadata that the trimmer cannot prove is required.

- Consider every `IL2xxx` trim warning and `IL3xxx` AOT warning a defect. Do not blanket-suppress warnings or use a broad `RequiresUnreferencedCode`, `RequiresDynamicCode`, `DynamicDependency`, `DynamicallyAccessedMembers`, linker descriptor, or root assembly as a workaround. An exception must be narrowly scoped, explain the concrete runtime requirement, and have a publish-path test that proves it is safe.
- Use `JsonSerializerContext`/`JsonTypeInfo<T>` source-generated metadata for every production JSON serialization or deserialization path, including generic helpers, HTTP payloads, settings, IPC, telemetry, and persisted state. Do not call reflection-based serializer overloads or retain a reflection fallback for unknown application types. Add the closed type to a context and test the persisted or transported path.
- Do not introduce production reflection-driven activation or discovery (`Assembly.Load`, `Type.GetType`, `Activator`, member lookup/invocation), runtime generic construction, expression compilation, runtime code generation, or dynamically loaded plugins. Prefer explicit registrations, direct constructors, generated metadata, and compiled XAML bindings. If a framework-owned dynamic boundary cannot be removed, isolate it and add published-NativeAOT runtime coverage.
- New shipping COM interop must use source-generated interfaces and wrappers (`GeneratedComInterface`, `StrategyBasedComWrappers`) or raw ABI calls; do not add `ComImport`, `CoClass`, RCW activation, or legacy marshal-to-object APIs to a NativeAOT path. Define the ABI precisely, balance COM reference ownership, and test both x64 and arm64 where applicable.
- Prefer `LibraryImport` for new P/Invokes. Existing `DllImport` declarations are acceptable only when their marshalling is supported by NativeAOT; keep platform guards, calling conventions, ownership, callback lifetimes, and x64/arm64 struct layouts explicit and covered.
- Audit all new or changed startup, XAML/view-loading, dependency-injection, serialization, COM/WinRT, P/Invoke, and package-manager code against the publish output, not only a Debug build. Run the relevant NativeAOT publish profile, for example:

  ```shell
  dotnet publish src/UniGetUI.Avalonia/UniGetUI.Avalonia.csproj --configuration Release --runtime win-x64 --self-contained true /p:Platform=x64 /p:PublishProfile=Win-x64-NativeAot
  ```

- When modifying a shared or portable path, retain the same safety guarantees for all checked-in NativeAOT publish profiles: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `osx-x64`, and `osx-arm64`. Record unsupported runtime-matrix coverage as a gap, never as a pass.

## Avalonia DevTools (Developer-Only)

Use these rules when changing Avalonia diagnostics/devtools behavior:

- Build-time switch is `EnableAvaloniaDiagnostics` in `src/Directory.Build.props`.
- Default policy: enabled in `Debug`, disabled in `Release`.
- `src/UniGetUI.Avalonia/UniGetUI.Avalonia.csproj` must condition `AvaloniaUI.DiagnosticsSupport` on `$(EnableAvaloniaDiagnostics)`.
- Compile-time diagnostics code in `src/UniGetUI.Avalonia/Program.cs` must be gated by `#if AVALONIA_DIAGNOSTICS_ENABLED` (not `#if DEBUG`).
- Runtime controls are developer-only and intentionally not listed in `docs/CLI.md`.
- Runtime precedence in `Program.cs`: CLI flags > `UNIGETUI_AVALONIA_DEVTOOLS` environment variable > `Auto` default.
- Accepted runtime env/CLI values for mode parsing: `auto`, `enabled`, `disabled`, `on`, `off`, `true`, `false`, `1`, `0`.
- `Auto` mode must remain WSL-safe (DevTools disabled by default on WSL).
- If diagnostics were excluded at build time, runtime toggle requests should log a no-op warning.

## Key Patterns & Conventions

### Settings
File-based settings via `Settings.Get(Settings.K.*)` / `Settings.Set(Settings.K.*, value)` and `Settings.GetValue(Settings.K.*)` / `Settings.SetValue(Settings.K.*, value)`. Setting keys are defined in the `Settings.K` enum in `SettingsEngine_Names.cs`. Boolean settings are stored as file existence; string settings as file content.

### Logging
Use `Logger.Info()`, `Logger.Warn()`, `Logger.Error()`, `Logger.Debug()`, `Logger.ImportantInfo()` from `UniGetUI.Core.Logging`. Accepts both `string` and `Exception` parameters.

### Localization
Use `CoreTools.Translate("text")` for all user-facing strings. Parameterized: `CoreTools.Translate("{0} packages found", count)`. In XAML, use the `TranslatedTextBlock` control. Translation assets live under `src/Languages/`; do not assume Tolgee-based automation exists in this repository.

### Naming
- Types, methods, properties: **PascalCase**
- Private fields: `__doubleUnderscore` or `_singleUnderscore` prefix
- Internal unsafe methods: suffix `_UnSafe` (e.g., `FindPackages_UnSafe`)
- Nullable enabled globally; `LangVersion` is `latest`
- Code style enforced in build (`EnforceCodeStyleInBuild=true`)

### Manager conventions
- `FALSE_PACKAGE_NAMES`, `FALSE_PACKAGE_IDS`, `FALSE_PACKAGE_VERSIONS` static arrays filter CLI parsing noise
- Manager initialization flows through `Initialize()` -> `_loadManagerExecutableFile()` -> `_loadManagerVersion()` -> `_performExtraLoadingSteps()`
- Operations that may fail return `OperationVeredict` (note: intentional misspelling used throughout codebase)

## Terminal UI

- `src/UniGetUI.Tui` is the Consolonia terminal front-end library, hosted by the main executable's `tui` command (`unigetui tui` or `uniget tui`). Pages must reach the engine through `TuiEngine` (never `PEInterface` directly), so that `--fake-data` can swap in the fake managers from `FakeData/`.
- Run it with fake data: `dotnet run --project src/UniGetUI.Avalonia/UniGetUI.Avalonia.csproj -- tui --fake-data`. Nothing real is installed; all state lives in a sandbox.
- Dialogs are in-window overlays (`Views/Dialogs/TuiModal`), not Avalonia popups. Popups capture input unreliably in Windows console hosts.
- Colours come from the active theme: use `TuiPalette` brushes (`Theme/TuiPalette.cs`), never `Color.Parse` in a control, so themes and live theme switching reach it.
- End-to-end tests in `src/UniGetUI.Tui.Tests/E2E` drive the real UI by keystrokes against the fake data set. Add a test for any new page action.

## Key Files

| Purpose | Path |
|---|---|
| Windows solution | `src/UniGetUI.Windows.slnx` |
| Cross-platform solution | `src/UniGetUI.Avalonia.slnx` |
| Shared build props | `src/Directory.Build.props` |
| Version info | `src/SharedAssemblyInfo.cs` |
| Manager interface | `src/UniGetUI.PackageEngine.Interfaces/IPackageManager.cs` |
| Base manager class | `src/UniGetUI.PackageEngine.PackageManagerClasses/Manager/PackageManager.cs` |
| Package class | `src/UniGetUI.PackageEngine.PackageManagerClasses/Packages/Package.cs` |
| Settings engine | `src/UniGetUI.Core.Settings/SettingsEngine.cs` |
| Setting keys | `src/UniGetUI.Core.Settings/SettingsEngine_Names.cs` |
| Logger | `src/UniGetUI.Core.Logger/Logger.cs` |
| CI test workflow | `.github/workflows/dotnet-test.yml` |
| Terminal UI (Consolonia) | `src/UniGetUI.Tui/` — see `docs/TUI.md` |
| Terminal UI tests (E2E, fake data) | `src/UniGetUI.Tui.Tests/` |
