namespace UniGetUI.PackageEngine.RemoteHosts;

public static class LinuxAgentless
{
    private static readonly HashSet<string> CommandDirectories =
    [
        "/bin", "/sbin", "/usr/bin", "/usr/sbin", "/usr/local/bin", "/usr/local/sbin",
    ];

    public static readonly HashSet<string> SystemManagerIds =
        new(StringComparer.OrdinalIgnoreCase) { "apt", "dnf", "zypper", "pacman", "apk", "snap" };

    /// <summary>Printed by a script that needs root it cannot get; WSL then retries as root.</summary>
    public const string NeedsRootMarker = "__UGUI_NEEDS_ROOT__";

    /// <summary>Sets PATH for scripts run on a remote host; shared by the agent lookup.</summary>
    public const string PathSetup = """
_ugui_sys_path=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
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
  # No login shell runs these scripts, so no profile has put per-user tool directories on PATH:
  # rustup, Volta, Bun, pnpm, fnm, mise, asdf, pyenv, nvm and Homebrew are added here.
  _ugui_nvm=''
  _ugui_nvm_default=$(cat "$HOME/.nvm/alias/default" 2>/dev/null) || true
  if [ -n "$_ugui_nvm_default" ] && [ -d "$HOME/.nvm/versions/node/$_ugui_nvm_default/bin" ]; then
    _ugui_nvm="$HOME/.nvm/versions/node/$_ugui_nvm_default/bin"
  else
    for _dir in "$HOME"/.nvm/versions/node/v*/bin; do if [ -d "$_dir" ]; then _ugui_nvm=$_dir; fi; done
  fi
  export PATH="$HOME/.local/bin:$HOME/bin:$HOME/.cargo/bin:$HOME/.volta/bin:$HOME/.bun/bin:$HOME/.local/share/pnpm:$HOME/.local/share/fnm/aliases/default/bin:${MISE_DATA_DIR:-$HOME/.local/share/mise}/shims:$HOME/.asdf/shims:$HOME/.pyenv/shims${_ugui_nvm:+:$_ugui_nvm}:$_ugui_sys_path${PATH:+:$PATH}:/home/linuxbrew/.linuxbrew/bin"
}
_ugui_clean_path
""";

    private const string PosixPreamble = PathSetup + """

# Runs a command as root. PATH starts with per-user directories, so sudo and the command are
# looked up in system directories only.
run_root() {
  _ugui_name=$1
  shift
  case "$_ugui_name" in
    /*) _ugui_cmd=$_ugui_name ;;
    *) _ugui_cmd=$(PATH=$_ugui_sys_path; command -v "$_ugui_name") || { printf '%s: command not found\n' "$_ugui_name" >&2; return 127; } ;;
  esac
  if [ "$(id -u)" -eq 0 ]; then
    "$_ugui_cmd" "$@"
  else
    _ugui_sudo=$(PATH=$_ugui_sys_path; command -v sudo) || { echo 'sudo is not installed.' >&2; return 127; }
    "$_ugui_sudo" -n "$_ugui_cmd" "$@"
  fi
}
# Finds the system package manager: apt, dnf, zypper, pacman or apk, or none. Sets
# system_manager, and unsupported to the name of a package system that is not handled.
_ugui_detect_manager() {
  system_manager=''
  unsupported=''
  [ ! -r /etc/os-release ] || . /etc/os-release
  if [ -e /run/ostree-booted ]; then
    # Image-based systems (Fedora Atomic, Bazzite, ...) layer packages with rpm-ostree.
    unsupported=rpm-ostree
    return 0
  fi
  _family=
  case " ${ID:-} ${ID_LIKE:-} " in
    *" debian "*|*" ubuntu "*) _family=apt ;;
    *" fedora "*|*" rhel "*|*" centos "*|*" amzn "*) _family=dnf ;;
    *" suse "*|*" opensuse "*|*" sles "*) _family=zypper ;;
    *" arch "*) _family=pacman ;;
    *" alpine "*) _family=apk ;;
  esac
  # The distribution family decides first; then whichever manager is installed.
  for _m in $_family dnf apt zypper pacman apk; do
    case "$_m" in
      apt) _tools="apt-get dpkg-query" ;;
      dnf) _tools="dnf rpm" ;;
      zypper) _tools="zypper rpm" ;;
      *) _tools=$_m ;;
    esac
    _found=1
    for _tool in $_tools; do
      if ! command -v "$_tool" >/dev/null 2>&1; then _found=0; fi
    done
    if [ "$_found" = 1 ]; then system_manager=$_m; break; fi
  done
  if [ -z "$system_manager" ]; then
    for _m in yum xbps-install emerge nix-env eopkg swupd slackpkg; do
      if command -v "$_m" >/dev/null 2>&1; then unsupported=$_m; break; fi
    done
  fi
  return 0
}
""";

    public const string InventoryScript = PosixPreamble + """

printf '__UGUI_LINUX_V1__\n__UGUI_PROFILE__\n'
_ugui_detect_manager
pretty=${PRETTY_NAME:-${NAME:-Linux}}
pretty=$(printf '%s' "$pretty" | tr '\t\r\n' '   ')
can_sudo=0
if run_root true >/dev/null 2>&1; then can_sudo=1; fi
printf '%s\t%s\t%s\t%s\n' "$pretty" "$(uname -m)" "$can_sudo" "$system_manager"
[ -z "$unsupported" ] || printf '__UGUI_ERRORS__\nSystem packages are not listed: %s is not supported yet.\n' "$unsupported"
if [ "$system_manager" = dnf ] || [ "$system_manager" = zypper ]; then
  printf '__UGUI_RPM_PACKAGES__\n'
  if [ "$system_manager" = dnf ]; then
    rpm -qa --qf '%{NAME}\t%{EPOCHNUM}:%{VERSION}-%{RELEASE}.%{ARCH}\n' 2>/dev/null || true
  else
    # zypper prints versions as [epoch:]version-release, so list installed ones the same way.
    rpm -qa --qf '%{NAME}\t%|EPOCH?{%{EPOCH}:}:{}|%{VERSION}-%{RELEASE}\n' 2>/dev/null || true
  fi
  printf '__UGUI_RPM_FILES__\n'
  rpm -qa --qf '[%{=NAME}\t%{=EPOCHNUM}:%{=VERSION}-%{=RELEASE}.%{=ARCH}\t%{FILEMODES:perms}\t%{FILENAMES}\n]' 2>/dev/null |
    awk -F '\t' '$3 ~ /x/ && $4 ~ /^\/(bin|sbin|usr\/bin|usr\/sbin|usr\/local\/bin|usr\/local\/sbin)\/[^\/]+$/'
  printf '__UGUI_SYSTEM_UPDATES__\n'
fi
if [ "$system_manager" = dnf ]; then
  # A literal tab: dnf5 releases before 5.4.9 print "\t" in --qf as is.
  tab=$(printf '\t')
  if dnf -q makecache >/dev/null 2>&1; then
    dnf -q repoquery --upgrades --qf "%{name}${tab}%{epoch}:%{version}-%{release}.%{arch}\n" 2>/dev/null || true
  else
    printf '__UGUI_ERRORS__\nDNF could not refresh repository metadata.\n'
  fi
fi
if [ "$system_manager" = zypper ]; then
  zypper_note=''
  if [ "$can_sudo" = 1 ]; then
    run_root zypper --non-interactive --quiet refresh >/dev/null 2>&1 || zypper_note='Zypper could not refresh repository metadata.'
  fi
  LC_ALL=C zypper --non-interactive --quiet --no-refresh list-updates 2>/dev/null |
    awk -F '|' 'NF >= 6 { for (i = 1; i <= NF; i++) gsub(/^[ \t]+|[ \t]+$/, "", $i); if ($1 == "v") print $3 "\t" $5 }' || true
  [ -z "$zypper_note" ] || printf '__UGUI_ERRORS__\n%s\n' "$zypper_note"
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
    run_root env DEBIAN_FRONTEND=noninteractive apt-get -o APT::Update::Error-Mode=any -o DPkg::Lock::Timeout=120 update >/dev/null 2>&1 || refreshed=0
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
if [ "$system_manager" = apk ]; then
  printf '__UGUI_APK_INSTALLED__\n'
  apk info -v 2>/dev/null || true
  printf '__UGUI_APK_WORLD__\n'
  cat /etc/apk/world 2>/dev/null || true
  printf '__UGUI_APK_UPDATES__\n'
  apk_note=''
  if [ "$can_sudo" = 1 ]; then
    run_root apk update -q >/dev/null 2>&1 || apk_note='APK could not refresh repository metadata.'
  fi
  apk version -l '<' 2>/dev/null | awk '$2 == "<" { print $1 "\t" $3 }' || true
  [ -z "$apk_note" ] || printf '__UGUI_ERRORS__\n%s\n' "$apk_note"
fi
if command -v snap >/dev/null 2>&1; then
  if snap_list=$(LC_ALL=C snap list --unicode=never 2>/dev/null); then
    printf '__UGUI_SNAP_LIST__\n%s\n' "$snap_list"
    printf '__UGUI_SNAP_UPDATES__\n'
    LC_ALL=C snap refresh --list --unicode=never 2>/dev/null || true
  else
    printf '__UGUI_ERRORS__\nSnap packages are not listed because snapd is not running.\n'
  fi
fi
if command -v flatpak >/dev/null 2>&1; then
  printf '__UGUI_FLATPAK_LIST__\n'
  LC_ALL=C flatpak list --app --columns=application,version,name 2>/dev/null || true
  printf '__UGUI_FLATPAK_UPDATES__\n'
  LC_ALL=C flatpak remote-ls --updates --app --columns=application,version 2>/dev/null || true
fi
if command -v npm >/dev/null 2>&1; then
  printf '__UGUI_NPM_ROOT__\n'; npm root -g 2>/dev/null || true
  printf '__UGUI_NPM_INSTALLED__\n'; npm ls -g --depth=0 --parseable --long 2>/dev/null || true
  printf '__UGUI_NPM_OUTDATED__\n'; npm outdated -g --parseable 2>/dev/null || true
fi
# A distribution that marks its Python EXTERNALLY-MANAGED (PEP 668) owns those packages and
# pip refuses to change them, so pip is skipped there. The distribution's own Python lists only
# per-user installs, so packages apt or dnf installed do not appear as pip packages.
if command -v python3 >/dev/null 2>&1 && python3 -m pip --version >/dev/null 2>&1; then
  if ! python3 -c 'import os, sys, sysconfig; sys.exit(0 if os.path.isfile(os.path.join(sysconfig.get_path("stdlib"), "EXTERNALLY-MANAGED")) else 1)' 2>/dev/null; then
    printf '__UGUI_PIP_LIST__\n'
    case "$(command -v python3)" in
      /usr/bin/*|/bin/*) python3 -m pip list --user --format=freeze 2>/dev/null || true ;;
      *) python3 -m pip list --format=freeze 2>/dev/null || true ;;
    esac
  fi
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

    /// <summary>
    /// Package ids come from the host's own listing, so a valid one is a plain name. Refusing
    /// anything else keeps a path, URL or version spec from reaching a package manager that
    /// runs as root: apt, dnf and zypper install local files, and npm installs paths and URLs.
    /// </summary>
    internal static bool IsSafePackageId(string managerId, string packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId) || packageId.Length > 256 || packageId[0] is '-' or '.')
            return false;

        bool npm = managerId.Equals("npm", StringComparison.OrdinalIgnoreCase);
        int slashes = 0;
        foreach (char c in packageId)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-' or '@' or '~')
                continue;
            if (c == ':' && !npm)
                continue;
            if (c == '/' && npm)
            {
                slashes++;
                continue;
            }
            return false;
        }

        // npm names have at most a scope: @scope/name.
        return slashes == 0 || (slashes == 1 && packageId[0] == '@');
    }

    public static string ActionScript(string action, string managerId, string packageId)
    {
        if (!IsSafePackageId(managerId, packageId))
            return "echo 'Invalid package identifier.' >&2; exit 64";

        string token = RemoteSshClient.ShellQuote(packageId);
        string latest = RemoteSshClient.ShellQuote(packageId + "@latest");
        string command = (action, managerId.ToLowerInvariant()) switch
        {
            ("update", "apt") =>
                $"run_root env DEBIAN_FRONTEND=noninteractive apt-get -o APT::Update::Error-Mode=any -o DPkg::Lock::Timeout=120 update 1>&2\n"
                + $"run_root env DEBIAN_FRONTEND=noninteractive apt-get -y -o DPkg::Lock::Timeout=120 -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold --only-upgrade install -- {token}",
            ("uninstall", "apt") =>
                AptRemovalGuard(token)
                + $"run_root env DEBIAN_FRONTEND=noninteractive apt-get -y -o DPkg::Lock::Timeout=120 remove -- {token}",
            ("update", "dnf") => $"run_root dnf -y upgrade -- {token}",
            ("uninstall", "dnf") => RpmRemovalGuard(token) + $"run_root dnf -y remove -- {token}",
            ("update", "zypper") =>
                $"run_root zypper --non-interactive refresh 1>&2 || true\nrun_root zypper --non-interactive update {token}",
            ("uninstall", "zypper") => RpmRemovalGuard(token) + $"run_root zypper --non-interactive remove {token}",
            // Arch supports only whole-system upgrades: upgrading one package against newer
            // libraries it does not pull in can break the system, so update the whole system.
            ("update", "pacman") => $"run_root pacman -Syu --noconfirm --needed -- {token}",
            // -R refuses to remove a package that others depend on.
            ("uninstall", "pacman") => $"run_root pacman -R --noconfirm -- {token}",
            ("update", "apk") => $"run_root apk update -q 1>&2 || true\nrun_root apk upgrade {token}",
            ("uninstall", "apk") => $"run_root apk del {token}",
            ("update", "snap") => $"run_root snap refresh -- {token}",
            ("uninstall", "snap") => $"run_root snap remove -- {token}",
            ("update", "flatpak") => $"flatpak update -y -- {token}",
            ("uninstall", "flatpak") => $"flatpak uninstall -y -- {token}",
            ("update", "npm") => NpmGlobalCommand($"install -g -- {latest}"),
            ("uninstall", "npm") => NpmGlobalCommand($"uninstall -g -- {token}"),
            ("update", "cargo") => $"cargo install -- {token}",
            ("uninstall", "cargo") => $"cargo uninstall -- {token}",
            ("update", "pip") =>
                "_ugui_user=''\ncase \"$(command -v python3)\" in /usr/bin/*|/bin/*) _ugui_user=--user ;; esac\n"
                + $"python3 -m pip install --upgrade $_ugui_user -- {token}",
            ("uninstall", "pip") => $"python3 -m pip uninstall -y -- {token}",
            _ => "echo 'This package action is not supported on Linux without UniGetUI.' >&2; exit 64",
        };

        return NormalizeScript(
            "set -e\n"
            + PosixPreamble + "\n"
            + command + " 1>&2\n"
            + "printf '\\n__UGUI_LINUX_ACTION_OK__\\n'\n"
        );
    }

    // apt-get remove also removes every package that depends on the one named, which is how
    // removing openssh-client takes openssh-server with it. Refuse when it would remove more.
    private static string AptRemovalGuard(string token) => $$"""
_ugui_removed=$(LC_ALL=C apt-get -s remove -- {{token}} 2>/dev/null | awk '/^Remv / { print $2 }')
if [ "$(printf '%s\n' "$_ugui_removed" | grep -c .)" -gt 1 ]; then
  printf 'Removing %s would also remove: %s\n' {{token}} "$(printf '%s ' $_ugui_removed)" >&2
  echo 'Nothing was removed. Remove it from a terminal if that is intended.' >&2
  exit 65
fi

""";

    // dnf and zypper remove packages that depend on the one named too; rpm's test run fails
    // when any installed package needs it.
    private static string RpmRemovalGuard(string token) => $$"""
if ! _ugui_rpm_test=$(run_root rpm -e --test -- {{token}} 2>&1); then
  printf '%s\n' "$_ugui_rpm_test" >&2
  echo 'Nothing was removed: other installed packages need it, or it could not be checked.' >&2
  exit 65
fi

""";

    // npm global packages belong to whoever owns the global root. When that is root, the npm
    // binary run as root must not be one the user can change. WSL retries as root on the marker.
    private static string NpmGlobalCommand(string arguments) => $$"""
_ugui_npm=$(command -v npm) || { echo 'npm was not found.' >&2; exit 127; }
if [ -w "$("$_ugui_npm" root -g)" ]; then
  "$_ugui_npm" {{arguments}}
elif ! run_root true >/dev/null 2>&1; then
  echo '{{NeedsRootMarker}}' >&2
  echo 'Global npm packages here belong to root, and sudo needs a password.' >&2
  exit 77
else
  case "$_ugui_npm" in "$HOME"/*) echo 'Refusing to run an npm from the home directory as root.' >&2; exit 77 ;; esac
  [ ! -w "$_ugui_npm" ] || { echo 'Refusing to run a writable npm as root.' >&2; exit 77; }
  run_root "$_ugui_npm" {{arguments}}
fi
""";

    public const string UpdateAllScript = PosixPreamble + """

set -e
_ugui_detect_manager
case "$system_manager" in
  apt)
    run_root env DEBIAN_FRONTEND=noninteractive apt-get -o DPkg::Lock::Timeout=120 update 1>&2
    run_root env DEBIAN_FRONTEND=noninteractive apt-get -y -o DPkg::Lock::Timeout=120 -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold upgrade 1>&2
    ;;
  dnf) run_root dnf -y upgrade 1>&2 ;;
  zypper)
    run_root zypper --non-interactive refresh 1>&2
    # Rolling releases are upgraded with dist-upgrade; the others with update.
    case "${ID:-}" in
      opensuse-tumbleweed|opensuse-slowroll) run_root zypper --non-interactive dist-upgrade 1>&2 ;;
      *) run_root zypper --non-interactive update 1>&2 ;;
    esac
    ;;
  pacman) run_root pacman -Syu --noconfirm 1>&2 ;;
  apk)
    run_root apk update 1>&2
    run_root apk upgrade 1>&2
    ;;
  *)
    if [ -n "$unsupported" ]; then
      echo "This system's package manager ($unsupported) is not supported yet." >&2
    else
      echo 'No supported Linux system package manager was found.' >&2
    fi
    exit 64
    ;;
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
            "dnf" or "zypper" => ParseRpm(manager, sections),
            "apt" => ParseApt(sections),
            "pacman" => ParsePacman(sections),
            "apk" => ParseApk(sections),
            _ => [],
        };
    }

    /// <summary>
    /// Alpine lists packages as name-version-rN. The packages shown are those the user asked
    /// for (/etc/apk/world), plus any installed package with an update.
    /// </summary>
    private static List<RemoteInventoryPackageDto> ParseApk(Dictionary<string, string> sections)
    {
        Dictionary<string, string> installed = new(StringComparer.Ordinal);
        foreach (string line in Lines(sections.GetValueOrDefault("APK_INSTALLED")))
        {
            if (SplitApkNameVersion(line.Trim()) is (string name, string version))
                installed[name] = version;
        }

        Dictionary<string, string> latest = new(StringComparer.Ordinal);
        foreach (string line in Lines(sections.GetValueOrDefault("APK_UPDATES")))
        {
            string[] fields = line.Split('\t');
            if (fields.Length >= 2 && SplitApkNameVersion(fields[0].Trim()) is (string name, _) && fields[1].Trim().Length > 0)
                latest[name] = fields[1].Trim();
        }

        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (string line in Lines(sections.GetValueOrDefault("APK_WORLD")))
        {
            // World entries can carry a version constraint (name>=1.2) or a repository tag (name@edge).
            string entry = line.Trim();
            int end = entry.IndexOfAny(['=', '<', '>', '~', '@']);
            string name = end > 0 ? entry[..end] : entry;
            if (installed.ContainsKey(name))
                names.Add(name);
        }

        foreach (string name in latest.Keys)
        {
            if (installed.ContainsKey(name))
                names.Add(name);
        }

        return names
            .Select(name => ToDto("apk", name, installed[name], latest.GetValueOrDefault(name), true))
            .ToList();
    }

    internal static (string Name, string Version)? SplitApkNameVersion(string value)
    {
        // apk versions never contain '-', so the last two '-' separate name, version and release.
        int release = value.LastIndexOf('-');
        if (release <= 0)
            return null;
        int version = value.LastIndexOf('-', release - 1);
        if (version <= 0 || version == release - 1)
            return null;
        return (value[..version], value[(version + 1)..]);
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
            // The full listing has the version in the format the update check prints.
            native[fields[0]] = allVersions.GetValueOrDefault(fields[0]) ?? fields[1];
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
