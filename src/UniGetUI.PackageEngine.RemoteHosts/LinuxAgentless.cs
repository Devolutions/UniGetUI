namespace UniGetUI.PackageEngine.RemoteHosts;

public static class LinuxAgentless
{
    private static readonly HashSet<string> CommandDirectories =
    [
        "/bin", "/sbin", "/usr/bin", "/usr/sbin", "/usr/local/bin", "/usr/local/sbin",
    ];

    public static readonly HashSet<string> SystemManagerIds =
        new(StringComparer.OrdinalIgnoreCase) { "apt", "dnf", "pacman", "snap" };

    /// <summary>Sets PATH for scripts run on a remote host; shared by the agent lookup.</summary>
    public const string PathSetup = """
_ugui_clean_path() {
  if [ -n "${WSL_DISTRO_NAME:-}${WSL_INTEROP:-}" ]; then
    _out=''
    _old_ifs=$IFS
    IFS=:
    for _dir in $PATH; do
      case "$_dir" in
        /mnt/[a-zA-Z]|/mnt/[a-zA-Z]/*) ;;
        '') ;;
        *) _out="${_out:+$_out:}$_dir" ;;
      esac
    done
    IFS=$_old_ifs
    PATH="$_out"
  fi
  export PATH="$HOME/.local/bin:$HOME/bin:/usr/local/bin:/usr/bin:/usr/local/sbin:/usr/sbin${PATH:+:$PATH}"
}
_ugui_clean_path
""";

    private const string PosixPreamble = PathSetup + """

run_root() {
  if [ "$(id -u)" -eq 0 ]; then "$@"; else sudo -n "$@"; fi
}
""";

    public const string InventoryScript = PosixPreamble + """

printf '__UGUI_LINUX_V1__\n__UGUI_PROFILE__\n'
pretty=Linux
if [ -r /etc/os-release ]; then . /etc/os-release; pretty=${PRETTY_NAME:-${NAME:-Linux}}; fi
pretty=$(printf '%s' "$pretty" | tr '\t\r\n' '   ')
can_sudo=0
if [ "$(id -u)" -eq 0 ] || sudo -n true >/dev/null 2>&1; then can_sudo=1; fi
system_manager=''
case " ${ID:-} ${ID_LIKE:-} " in
  *" debian "*|*" ubuntu "*) command -v apt-get >/dev/null 2>&1 && command -v dpkg-query >/dev/null 2>&1 && system_manager=apt ;;
  *" fedora "*|*" rhel "*|*" centos "*|*" amzn "*) command -v dnf >/dev/null 2>&1 && command -v rpm >/dev/null 2>&1 && system_manager=dnf ;;
  *" arch "*) command -v pacman >/dev/null 2>&1 && system_manager=pacman ;;
esac
if [ -z "$system_manager" ]; then
  if command -v dnf >/dev/null 2>&1 && command -v rpm >/dev/null 2>&1; then system_manager=dnf
  elif command -v apt-get >/dev/null 2>&1 && command -v dpkg-query >/dev/null 2>&1; then system_manager=apt
  elif command -v pacman >/dev/null 2>&1; then system_manager=pacman
  fi
fi
printf '%s\t%s\t%s\t%s\n' "$pretty" "$(uname -m)" "$can_sudo" "$system_manager"
if [ "$system_manager" = dnf ]; then
  printf '__UGUI_RPM_PACKAGES__\n'
  rpm -qa --qf '%{NAME}\t%{EPOCHNUM}:%{VERSION}-%{RELEASE}.%{ARCH}\n' 2>/dev/null || true
  printf '__UGUI_RPM_FILES__\n'
  rpm -qa --qf '[%{=NAME}\t%{=EPOCHNUM}:%{=VERSION}-%{=RELEASE}.%{=ARCH}\t%{FILEMODES:perms}\t%{FILENAMES}\n]' 2>/dev/null |
    awk -F '\t' '$3 ~ /x/ && $4 ~ /^\/(bin|sbin|usr\/bin|usr\/sbin|usr\/local\/bin|usr\/local\/sbin)\/[^\/]+$/'
  printf '__UGUI_SYSTEM_UPDATES__\n'
  if dnf -q makecache >/dev/null 2>&1; then
    dnf -q repoquery --upgrades --qf '%{name}\t%{epoch}:%{version}-%{release}.%{arch}\n' 2>/dev/null || true
  else
    printf '__UGUI_ERRORS__\nDNF could not refresh repository metadata.\n'
  fi
fi
if [ "$system_manager" = apt ]; then
  printf '__UGUI_APT_ARCH__\n'
  dpkg --print-architecture 2>/dev/null || true
  printf '__UGUI_APT_VERSIONS__\n'
  dpkg-query -W -f='${binary:Package}\t${Version}\t${db:Status-Abbrev}\n' 2>/dev/null |
    awk -F '\t' '$3 ~ /^ii/ { print $1 "\t" $2 }'
  printf '__UGUI_APT_FILES__\n'
  dpkg-query -S '/bin/*' '/sbin/*' '/usr/bin/*' '/usr/sbin/*' '/usr/local/bin/*' '/usr/local/sbin/*' 2>/dev/null |
    while IFS= read -r line; do path=${line#*: }; [ -f "$path" ] && [ -x "$path" ] && printf '%s\n' "$line"; done || true
  printf '__UGUI_APT_UPDATES__\n'
  refreshed=1
  if [ "$can_sudo" = 1 ]; then
    DEBIAN_FRONTEND=noninteractive run_root apt-get -o APT::Update::Error-Mode=any -o DPkg::Lock::Timeout=120 update >/dev/null 2>&1 || refreshed=0
  fi
  LC_ALL=C apt-get -s -o Debug::NoLocking=1 upgrade 2>/dev/null | awk '/^Inst /' || true
  [ "$refreshed" = 1 ] || printf '__UGUI_ERRORS__\nAPT could not refresh repository metadata.\n'
fi
if [ "$system_manager" = pacman ]; then
  printf '__UGUI_PACMAN_PACKAGES__\n'
  pacman -Q 2>/dev/null | awk '{ print $1 "\t" $2 }' || true
  printf '__UGUI_PACMAN_FILES__\n'
  pacman -Ql 2>/dev/null | awk '$2 ~ /^\/(bin|sbin|usr\/bin|usr\/sbin|usr\/local\/bin|usr\/local\/sbin)\/[^\/]+$/ { print $1 "\t" $2 }' || true
  printf '__UGUI_PACMAN_UPDATES__\n'
  # pacman -Qu reads the local sync databases, which are stale until someone runs -Sy.
  # Refresh a throwaway copy instead (what checkupdates does) so the real databases are
  # never synced without an upgrade, which is how Arch partial upgrades happen.
  pacman_note=''
  if command -v checkupdates >/dev/null 2>&1; then
    checkupdates 2>/dev/null | awk '{ print $1 "\t" $4 }' || true
  elif [ "$can_sudo" = 1 ] && pacman_db=$(mktemp -d 2>/dev/null); then
    ln -s /var/lib/pacman/local "$pacman_db/local"
    if run_root pacman -Sy --dbpath "$pacman_db" --logfile /dev/null >/dev/null 2>&1; then
      pacman -Qu --dbpath "$pacman_db" 2>/dev/null | awk '{ print $1 "\t" $4 }' || true
    else
      pacman_note='Pacman could not refresh repository metadata.'
    fi
    run_root rm -rf "$pacman_db" >/dev/null 2>&1 || true
  else
    pacman -Qu 2>/dev/null | awk '{ print $1 "\t" $4 }' || true
    pacman_note='Pacman updates may be out of date: install pacman-contrib (checkupdates) or allow passwordless sudo.'
  fi
  [ -z "$pacman_note" ] || printf '__UGUI_ERRORS__\n%s\n' "$pacman_note"
fi
if command -v snap >/dev/null 2>&1; then
  printf '__UGUI_SNAP_LIST__\n'
  snap list --unicode=never 2>/dev/null || true
  printf '__UGUI_SNAP_UPDATES__\n'
  snap refresh --list --unicode=never 2>/dev/null || true
fi
if command -v flatpak >/dev/null 2>&1; then
  printf '__UGUI_FLATPAK_LIST__\n'
  flatpak list --app --columns=application,version,name 2>/dev/null || true
  printf '__UGUI_FLATPAK_UPDATES__\n'
  flatpak remote-ls --updates --app --columns=application,version 2>/dev/null || true
fi
if command -v npm >/dev/null 2>&1; then
  printf '__UGUI_NPM_ROOT__\n'; npm root -g 2>/dev/null || true
  printf '__UGUI_NPM_INSTALLED__\n'; npm ls -g --depth=0 --parseable --long 2>/dev/null || true
  printf '__UGUI_NPM_OUTDATED__\n'; npm outdated -g --parseable 2>/dev/null || true
fi
if command -v pip >/dev/null 2>&1 || command -v pip3 >/dev/null 2>&1; then
  printf '__UGUI_PIP_LIST__\n'
  (pip3 list --format=freeze 2>/dev/null || pip list --format=freeze 2>/dev/null) || true
fi
if command -v cargo >/dev/null 2>&1; then
  printf '__UGUI_CARGO__\n'; cargo install --list --color never 2>/dev/null || true
fi
printf '__UGUI_END__\n'
""";

    public static bool RequiresRootForAction(string action, string managerId)
        => SystemManagerIds.Contains(managerId);

    public static string NormalizeScript(string script)
        => script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');

    public static string ActionScript(string action, string managerId, string packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId)
            || packageId.StartsWith('-')
            || packageId.IndexOfAny(['\0', '\r', '\n']) >= 0)
        {
            return "echo 'Invalid package identifier.' >&2; exit 64";
        }

        string token = RemoteSshClient.ShellQuote(packageId);
        string command = (action, managerId.ToLowerInvariant()) switch
        {
            ("update", "apt") =>
                $"DEBIAN_FRONTEND=noninteractive run_root apt-get -o APT::Update::Error-Mode=any -o DPkg::Lock::Timeout=120 update 1>&2\nDEBIAN_FRONTEND=noninteractive run_root apt-get -y -o DPkg::Lock::Timeout=120 -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold --only-upgrade install -- {token}",
            ("uninstall", "apt") =>
                $"DEBIAN_FRONTEND=noninteractive run_root apt-get -y -o DPkg::Lock::Timeout=120 remove -- {token}",
            ("update", "dnf") => $"run_root dnf -y upgrade -- {token}",
            ("uninstall", "dnf") => $"run_root dnf -y remove -- {token}",
            // Arch supports only whole-system upgrades: upgrading one package against newer
            // libraries it does not pull in can break the system, so update the whole system.
            ("update", "pacman") => $"run_root pacman -Syu --noconfirm --needed -- {token}",
            ("uninstall", "pacman") => $"run_root pacman -R --noconfirm -- {token}",
            ("update", "snap") => $"run_root snap refresh -- {token}",
            ("uninstall", "snap") => $"run_root snap remove -- {token}",
            ("update", "flatpak") => $"flatpak update -y -- {token}",
            ("uninstall", "flatpak") => $"flatpak uninstall -y -- {token}",
            ("update", "npm") =>
                $"if [ -w \"$(npm root -g)\" ]; then npm install -g -- {RemoteSshClient.ShellQuote(packageId + "@latest")}; else run_root \"$(command -v npm)\" install -g -- {RemoteSshClient.ShellQuote(packageId + "@latest")}; fi",
            ("uninstall", "npm") =>
                $"if [ -w \"$(npm root -g)\" ]; then npm uninstall -g -- {token}; else run_root \"$(command -v npm)\" uninstall -g -- {token}; fi",
            ("update", "cargo") => $"cargo install -- {token}",
            ("uninstall", "cargo") => $"cargo uninstall -- {token}",
            ("update", "pip") => $"(pip3 install --upgrade -- {token} || pip install --upgrade -- {token})",
            ("uninstall", "pip") => $"(pip3 uninstall -y -- {token} || pip uninstall -y -- {token})",
            _ => "echo 'This package action is not supported on Linux without UniGetUI.' >&2; exit 64",
        };

        return NormalizeScript(
            "set -e\n"
            + PosixPreamble + "\n"
            + command + " 1>&2\n"
            + "printf '\\n__UGUI_LINUX_ACTION_OK__\\n'\n"
        );
    }

    public const string UpdateAllScript = PosixPreamble + """

set -e
[ ! -r /etc/os-release ] || . /etc/os-release
manager=''
case " ${ID:-} ${ID_LIKE:-} " in
  *" debian "*|*" ubuntu "*) manager=apt ;;
  *" fedora "*|*" rhel "*|*" centos "*|*" amzn "*) manager=dnf ;;
  *" arch "*) manager=pacman ;;
esac
if [ -z "$manager" ]; then
  if command -v dnf >/dev/null 2>&1; then manager=dnf
  elif command -v apt-get >/dev/null 2>&1; then manager=apt
  elif command -v pacman >/dev/null 2>&1; then manager=pacman
  fi
fi
case "$manager" in
  apt)
    DEBIAN_FRONTEND=noninteractive run_root apt-get -o DPkg::Lock::Timeout=120 update 1>&2
    DEBIAN_FRONTEND=noninteractive run_root apt-get -y -o DPkg::Lock::Timeout=120 -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold upgrade 1>&2
    ;;
  dnf) run_root dnf -y upgrade 1>&2 ;;
  pacman) run_root pacman -Syu --noconfirm 1>&2 ;;
  *) echo 'No supported Linux system package manager was found.' >&2; exit 64 ;;
esac
printf '\n__UGUI_LINUX_ACTION_OK__\n'
""";

    public const string AptRootOkMarker = "__UGUI_ROOT_OK__";
    public const string AptRefreshFailMarker = "__UGUI_APT_REFRESH_FAIL__";

    public const string AptRootRefreshScript = """
if [ "$(id -u)" -eq 0 ]; then
  printf '__UGUI_ROOT_OK__\n'
fi
if ! DEBIAN_FRONTEND=noninteractive apt-get -o APT::Update::Error-Mode=any -o DPkg::Lock::Timeout=120 update >/dev/null 2>&1; then
  printf '__UGUI_APT_REFRESH_FAIL__\n'
fi
LC_ALL=C apt-get -s -o Debug::NoLocking=1 upgrade 2>/dev/null | awk '/^Inst /' || true
printf '__UGUI_APT_ARCH__\n'
dpkg --print-architecture 2>/dev/null || true
""";

    public static bool TryParseInventory(string output, out RemoteControlResponse? response)
    {
        response = null;
        if (!output.Contains(RemoteControlProtocol.LinuxInventoryMarker, StringComparison.Ordinal)
            || !output.Contains(RemoteControlProtocol.LinuxInventoryEndMarker, StringComparison.Ordinal))
        {
            return false;
        }

        Dictionary<string, string> sections = ParseSections(output);
        string[] profile = (sections.GetValueOrDefault("PROFILE") ?? "")
            .Split('\t', StringSplitOptions.None);
        string? description = profile.Length > 0 && profile[0].Length > 0
            ? (profile.Length > 1 ? $"{profile[0]} ({profile[1]})" : profile[0])
            : null;
        bool canElevate = profile.Length > 2 && profile[2] == "1";
        string? systemManager = profile.Length > 3 && profile[3].Length > 0 ? profile[3] : null;

        if (systemManager is "apk" or "zypper")
        {
            response = new RemoteControlResponse
            {
                Protocol = RemoteControlProtocol.Version,
                Ok = false,
                Backend = "linux-agentless",
                Os = "linux",
                HostDescription = description,
                CanElevate = canElevate,
                SystemPackageManager = systemManager,
                Errors = ["This Linux distribution's system package manager is not supported yet."],
            };
            return true;
        }

        List<RemoteInventoryPackageDto> packages = [];
        if (systemManager is not null)
            packages.AddRange(ParseSystemPackages(systemManager, sections));
        packages.AddRange(ParseSnap(sections.GetValueOrDefault("SNAP_LIST"), sections.GetValueOrDefault("SNAP_UPDATES")));
        packages.AddRange(ParseFlatpak(sections.GetValueOrDefault("FLATPAK_LIST"), sections.GetValueOrDefault("FLATPAK_UPDATES")));
        packages.AddRange(ParseNpm(sections));
        packages.AddRange(ParsePip(sections.GetValueOrDefault("PIP_LIST")));
        packages.AddRange(ParseCargo(sections.GetValueOrDefault("CARGO")));

        List<string> errors = Lines(sections.GetValueOrDefault("ERRORS")).ToList();
        response = new RemoteControlResponse
        {
            Protocol = RemoteControlProtocol.Version,
            Ok = true,
            Backend = "linux-agentless",
            Os = "linux",
            HostDescription = description,
            CanElevate = canElevate,
            SystemPackageManager = systemManager,
            Packages = packages,
            Errors = errors,
        };
        return true;
    }

    internal static void ApplyAptUpdates(RemoteControlResponse response, string aptUpdatesOutput, bool refreshSucceeded = true)
    {
        Dictionary<string, (string Current, string Next)> pairs = ParseAptUpdatePairs(aptUpdatesOutput);
        if (!refreshSucceeded && pairs.Count == 0)
            return;

        HashSet<string> existing = response.Packages
            .Where(pkg => pkg.ManagerId.Equals("apt", StringComparison.OrdinalIgnoreCase))
            .Select(pkg => pkg.Id)
            .ToHashSet(StringComparer.Ordinal);
        string? nativeArch = AptNativeArchitecture(ParseSections(aptUpdatesOutput).GetValueOrDefault("APT_ARCH"));

        Dictionary<string, string> latest = new(StringComparer.Ordinal);
        List<(string Id, string Current, string Next)> unmatched = [];
        foreach ((string name, (string current, string next)) in pairs)
        {
            string? id = MatchAptName(name, existing, nativeArch);
            if (id is not null)
                latest[id] = next;
            else
                unmatched.Add((name, current, next));
        }

        List<RemoteInventoryPackageDto> updated = [];
        foreach (RemoteInventoryPackageDto pkg in response.Packages)
        {
            if (pkg.ManagerId.Equals("apt", StringComparison.OrdinalIgnoreCase))
            {
                if (latest.TryGetValue(pkg.Id, out string? newVersion))
                    updated.Add(ToDto("apt", pkg.Id, pkg.Version, newVersion, true, pkg.Name));
                else if (refreshSucceeded)
                    updated.Add(ToDto("apt", pkg.Id, pkg.Version, null, true, pkg.Name));
                else
                    updated.Add(pkg);
            }
            else
            {
                updated.Add(pkg);
            }
        }

        // Also surface upgradable library packages that were not in the executable-owning list.
        foreach ((string id, string current, string next) in unmatched)
            updated.Add(ToDto("apt", id, current, next, true));

        response.Packages = updated;
    }

    internal static Dictionary<string, string> ParseSections(string output)
    {
        Dictionary<string, List<string>> buckets = [];
        string current = "";
        foreach (string raw in output.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.StartsWith("__UGUI_", StringComparison.Ordinal) && line.EndsWith("__", StringComparison.Ordinal))
            {
                current = line["__UGUI_".Length..^2];
                if (current is "LINUX_V1" or "END")
                    current = "";
                else if (!buckets.ContainsKey(current))
                    buckets[current] = [];
                continue;
            }
            if (current.Length > 0)
                buckets[current].Add(line);
        }

        return buckets.ToDictionary(
            pair => pair.Key,
            pair => string.Join('\n', pair.Value).Trim(),
            StringComparer.Ordinal
        );
    }

    private static List<RemoteInventoryPackageDto> ParseSystemPackages(
        string manager,
        Dictionary<string, string> sections
    )
    {
        return manager switch
        {
            "dnf" => ParseRpm(manager, sections),
            "apt" => ParseApt(sections),
            "pacman" => ParsePacman(sections),
            _ => [],
        };
    }

    private static List<RemoteInventoryPackageDto> ParseRpm(string manager, Dictionary<string, string> sections)
    {
        Dictionary<string, string> allVersions = TabMap(sections.GetValueOrDefault("RPM_PACKAGES"));
        Dictionary<string, string> latest = TabMap(sections.GetValueOrDefault("SYSTEM_UPDATES"));
        Dictionary<string, string> native = [];
        foreach (string line in Lines(sections.GetValueOrDefault("RPM_FILES")))
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 4 || !fields[2].Contains('x', StringComparison.Ordinal))
                continue;
            string directory = Path.GetDirectoryName(fields[3])?.Replace('\\', '/') ?? "";
            if (!CommandDirectories.Contains(directory))
                continue;
            native[fields[0]] = fields[1];
        }

        // Include upgradable library packages even if they own no executable in PATH.
        foreach ((string id, _) in latest)
        {
            if (!native.ContainsKey(id) && allVersions.TryGetValue(id, out string? installedVersion))
                native[id] = installedVersion;
        }

        return native.Select(pair => ToDto(manager, pair.Key, pair.Value, latest.GetValueOrDefault(pair.Key), true)).ToList();
    }

    private static List<RemoteInventoryPackageDto> ParseApt(Dictionary<string, string> sections)
    {
        Dictionary<string, string> versions = TabMap(sections.GetValueOrDefault("APT_VERSIONS"));
        Dictionary<string, string> latest = MatchAptNames(
            ParseAptLatest(sections.GetValueOrDefault("APT_UPDATES")),
            versions.Keys,
            AptNativeArchitecture(sections.GetValueOrDefault("APT_ARCH"))
        );
        HashSet<string> names = [];
        foreach (string line in Lines(sections.GetValueOrDefault("APT_FILES")))
        {
            int delimiter = line.LastIndexOf(": /", StringComparison.Ordinal);
            if (delimiter < 0)
                continue;
            string path = line[(delimiter + 2)..].Trim();
            string directory = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? "";
            if (!CommandDirectories.Contains(directory))
                continue;
            foreach (string name in line[..delimiter].Split(',', StringSplitOptions.TrimEntries))
            {
                if (versions.ContainsKey(name))
                    names.Add(name);
            }
        }

        // Always include upgradable packages (such as security library updates) even without a /bin binary.
        foreach (string upgradable in latest.Keys)
        {
            if (versions.ContainsKey(upgradable))
                names.Add(upgradable);
        }

        return names
            .Select(name => ToDto("apt", name, versions[name], latest.GetValueOrDefault(name), true))
            .ToList();
    }

    private static string? AptNativeArchitecture(string? section)
        => Lines(section).Select(static line => line.Trim()).FirstOrDefault(static line => line.Length > 0);

    /// <summary>
    /// dpkg-query names Multi-Arch: same packages with their architecture (libc6:amd64), while
    /// apt-get prints native-architecture packages bare (Inst libc6). Re-key apt's names to the
    /// installed ids so those updates, which include core libraries, are not dropped.
    /// </summary>
    internal static Dictionary<string, string> MatchAptNames(
        Dictionary<string, string> aptNames,
        IEnumerable<string> installedIds,
        string? nativeArch
    )
    {
        HashSet<string> installed = new(installedIds, StringComparer.Ordinal);
        Dictionary<string, string> matched = new(StringComparer.Ordinal);
        foreach ((string name, string value) in aptNames)
        {
            string? id = MatchAptName(name, installed, nativeArch);
            if (id is not null)
                matched[id] = value;
        }
        return matched;
    }

    private static string? MatchAptName(string name, HashSet<string> installed, string? nativeArch)
    {
        if (installed.Contains(name))
            return name;

        int colon = name.IndexOf(':');
        if (colon > 0)
        {
            // apt qualified it but dpkg did not (a Multi-Arch: foreign or allowed package).
            string bare = name[..colon];
            return installed.Contains(bare) ? bare : null;
        }

        if (!string.IsNullOrEmpty(nativeArch) && installed.Contains(name + ":" + nativeArch))
            return name + ":" + nativeArch;

        string prefix = name + ":";
        List<string> candidates = installed.Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).Take(2).ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static Dictionary<string, string> ParseAptLatest(string? output)
    {
        Dictionary<string, string> latest = [];
        foreach ((string id, (_, string next)) in ParseAptUpdatePairs(output))
            latest[id] = next;
        return latest;
    }

    private static Dictionary<string, (string Current, string Next)> ParseAptUpdatePairs(string? output)
    {
        Dictionary<string, (string Current, string Next)> updates = [];
        foreach (string line in Lines(output))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4 || fields[0] != "Inst")
                continue;

            int openParen = line.IndexOf('(');
            if (openParen < 0)
                continue;

            string current = "";
            int openBracket = line.IndexOf('[');
            int closeBracket = openBracket >= 0 ? line.IndexOf(']', openBracket + 1) : -1;
            if (openBracket >= 0 && openBracket < openParen && closeBracket > openBracket + 1 && closeBracket < openParen)
                current = line[(openBracket + 1)..closeBracket].Trim();

            string next = line[(openParen + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (next.Length > 0)
                updates[fields[1]] = (current, next);
        }
        return updates;
    }

    private static List<RemoteInventoryPackageDto> ParsePacman(Dictionary<string, string> sections)
    {
        Dictionary<string, string> versions = TabMap(sections.GetValueOrDefault("PACMAN_PACKAGES"));
        Dictionary<string, string> latest = TabMap(sections.GetValueOrDefault("PACMAN_UPDATES"));
        HashSet<string> names = [];
        foreach (string line in Lines(sections.GetValueOrDefault("PACMAN_FILES")))
        {
            string[] fields = line.Split('\t');
            if (fields.Length < 2)
                continue;
            string directory = Path.GetDirectoryName(fields[1])?.Replace('\\', '/') ?? "";
            if (CommandDirectories.Contains(directory) && versions.ContainsKey(fields[0]))
                names.Add(fields[0]);
        }

        foreach (string upgradable in latest.Keys)
        {
            if (versions.ContainsKey(upgradable))
                names.Add(upgradable);
        }

        return names
            .Select(name => ToDto("pacman", name, versions[name], latest.GetValueOrDefault(name), true))
            .ToList();
    }

    private static List<RemoteInventoryPackageDto> ParseSnap(string? output, string? updatesOutput)
    {
        Dictionary<string, string> latest = [];
        foreach (string line in Lines(updatesOutput).Skip(1))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2 && fields[0] is not ("Name" or "All"))
                latest[fields[0]] = fields[1];
        }

        List<RemoteInventoryPackageDto> packages = [];
        foreach (string line in Lines(output).Skip(1))
        {
            string[] fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 2 || fields[0] is "Name" or "Notes")
                continue;
            packages.Add(ToDto("snap", fields[0], fields[1], latest.GetValueOrDefault(fields[0]), true));
        }
        return packages;
    }

    private static List<RemoteInventoryPackageDto> ParseFlatpak(string? output, string? updatesOutput)
    {
        Dictionary<string, string> latest = TabMap(updatesOutput);
        List<RemoteInventoryPackageDto> packages = [];
        foreach (string line in Lines(output))
        {
            string[] fields = line.Split('\t', StringSplitOptions.None);
            if (fields.Length < 2 || fields[0] == "Application ID")
                continue;
            string name = fields.Length > 2 && fields[2].Length > 0 ? fields[2] : fields[0];
            packages.Add(ToDto("flatpak", fields[0], fields[1], latest.GetValueOrDefault(fields[0]), false, name));
        }
        return packages;
    }

    private static List<RemoteInventoryPackageDto> ParseNpm(Dictionary<string, string> sections)
    {
        Dictionary<string, string> latest = [];
        foreach (string line in Lines(sections.GetValueOrDefault("NPM_OUTDATED")))
        {
            // parseable format: /path/to/pkg:wantedName@wantedVer:currentName@currentVer:latestName@latestVer
            string[] fields = line.Split(':', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 4)
                continue;
            string latestField = fields[3].Trim();
            int at = latestField.LastIndexOf('@');
            if (at > 0 && at < latestField.Length - 1)
            {
                string pkgName = latestField[..at];
                string latestVersion = latestField[(at + 1)..];
                latest[pkgName] = latestVersion;
            }
            else if (fields[0].Trim().Length > 0)
            {
                latest[Path.GetFileName(fields[0].Trim())] = latestField;
            }
        }

        List<RemoteInventoryPackageDto> packages = [];
        foreach (string line in Lines(sections.GetValueOrDefault("NPM_INSTALLED")))
        {
            // parseable --long: /path:name@version:extra
            string[] fields = line.Split(':');
            if (fields.Length < 2)
                continue;
            string nameVersion = fields[1];
            int at = nameVersion.LastIndexOf('@');
            if (at <= 0)
                continue;
            string name = nameVersion[..at];
            string version = nameVersion[(at + 1)..];
            if (name is "npm" or "")
                continue;
            packages.Add(ToDto("npm", name, version, latest.GetValueOrDefault(name), false));
        }
        return packages;
    }

    private static List<RemoteInventoryPackageDto> ParsePip(string? output)
    {
        List<RemoteInventoryPackageDto> packages = [];
        foreach (string line in Lines(output))
        {
            int eq = line.IndexOf("==", StringComparison.Ordinal);
            if (eq <= 0)
                continue;
            packages.Add(ToDto("pip", line[..eq], line[(eq + 2)..], null, false));
        }
        return packages;
    }

    private static List<RemoteInventoryPackageDto> ParseCargo(string? output)
    {
        List<RemoteInventoryPackageDto> packages = [];
        foreach (string line in Lines(output))
        {
            if (line.Length == 0 || char.IsWhiteSpace(line[0]))
                continue;
            string trimmed = line.TrimEnd(':');
            string[] parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !parts[^1].StartsWith('v'))
                continue;
            packages.Add(ToDto("cargo", string.Join(' ', parts[..^1]), parts[^1][1..], null, false));
        }
        return packages;
    }

    private static RemoteInventoryPackageDto ToDto(
        string managerId,
        string id,
        string version,
        string? newVersion,
        bool canRunAsAdmin,
        string? name = null
    )
    {
        bool upgradable = !string.IsNullOrEmpty(newVersion) && newVersion != version;
        return new RemoteInventoryPackageDto
        {
            ManagerId = managerId,
            Id = id,
            Name = name ?? id,
            Version = version,
            NewVersion = upgradable ? newVersion : null,
            Source = managerId,
            IsUpgradable = upgradable,
            CanRunAsAdmin = canRunAsAdmin,
        };
    }

    private static Dictionary<string, string> TabMap(string? output)
    {
        Dictionary<string, string> map = [];
        foreach (string line in Lines(output))
        {
            string[] fields = line.Split('\t');
            if (fields.Length >= 2)
                map[fields[0]] = fields[1];
        }
        return map;
    }

    private static IEnumerable<string> Lines(string? output)
        => string.IsNullOrEmpty(output)
            ? []
            : output.Split('\n').Select(static line => line.TrimEnd('\r')).Where(static line => line.Length > 0);
}
