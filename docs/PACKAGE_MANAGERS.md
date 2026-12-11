# Setting up package managers

UniGetUI is a front end: it drives package managers that are already installed on the computer,
and apart from Scoop it does not install them for you. This page explains, for each one, what to
install, how UniGetUI finds it, and how to check that it works.

Each manager has its own page, opened from **Package Managers** in the sidebar or from
**Settings > Package manager preferences**. When a manager is not ready, the status card at the top
of that page links to its section of this guide. When the manager is also not installed, the card
shows the install command from its section, where there is a one-line one (Scoop has its own
**Install Scoop** button instead), with **Open in a terminal**: that copies the command to the
clipboard and opens a terminal with it already typed (Windows PowerShell on Windows, Terminal on
macOS, the first terminal emulator UniGetUI finds on Linux).

## Before you start

- **A manager that is missing the first time UniGetUI checks for it is turned off.** After
  installing it, open its page and turn on **Enable {manager}**: UniGetUI looks for it again
  straight away. A manager that was found before and has since been removed stays on, and its page
  reports that it was not found.
- **PATH on Windows.** UniGetUI finds most managers by searching `PATH`. On Windows it reads the
  user and system `PATH` from the registry each time it searches (user entries first), so a manager
  installed while UniGetUI is open is found when you turn on **Enable {manager}**, without a restart.
- **PATH on macOS.** At startup, UniGetUI replaces its `PATH` with the one a zsh login shell reports
  (`zsh -l -c "printenv PATH"`). That shell reads `~/.zshenv`, `~/.zprofile` and `~/.zlogin`, but not
  `~/.zshrc`, so a folder added to `PATH` only in `~/.zshrc`, or only in another shell's profile, is
  not seen. If the shell does not answer within 5 seconds, UniGetUI keeps the `PATH` it was started
  with. Restart UniGetUI after installing a manager.
- **PATH on Linux.** UniGetUI uses the `PATH` it was started with. Restart UniGetUI after installing
  a manager.
- **Extra folders.** For some managers UniGetUI also searches fixed folders that are often missing
  from `PATH`; each section below lists them.
- **Install commands.** The Windows commands below use WinGet, and most macOS ones use Homebrew.
  UniGetUI can run without the system WinGet (it falls back to its bundled Pinget), so `winget`
  may be missing even though UniGetUI works; see [WinGet](#winget) to get it back, or use the
  direct download linked beside each command. Without Homebrew, see [Homebrew](#homebrew) or the same
  links. The status card only offers a command when it can find the program that runs it.
- **Picking the executable yourself.** Each manager's page lists the executables it found. Choosing
  another one, or browsing to a file, is disabled by default for security reasons. To allow it,
  turn on **Allow changing the paths for package manager executables** under **Settings >
  Administrator rights and other dangerous settings**.
- **When a manager still is not detected.** Each section ends with a command to run in a terminal.
  If that command works but UniGetUI still reports the manager as missing, open **More > UniGetUI
  Log** in the sidebar: it records whether each manager was found and the errors raised while
  starting it. **View {manager} logs**, on the manager's page, shows the commands UniGetUI ran with
  that manager and their output.

| Manager | Windows | macOS | Linux |
|---|---|---|---|
| [WinGet](#winget) | Yes | | |
| [Microsoft Store](#microsoft-store) | Yes | | |
| [Scoop](#scoop) | Yes | | |
| [Chocolatey](#chocolatey) | Yes | | |
| [PowerShell 5.x](#powershell-5x) | Yes | | |
| [PowerShell 7.x](#powershell-7x) | Yes | Yes | Yes |
| [Pip](#pip) | Yes | Yes | Yes |
| [Uv](#uv) | Yes | Yes | Yes |
| [Npm](#npm) | Yes | Yes | Yes |
| [Bun](#bun) | Yes | Yes | Yes |
| [.NET Tool](#net-tool) | Yes | Yes | Yes |
| [Cargo](#cargo) | Yes | Yes | Yes |
| [vcpkg](#vcpkg) | Yes | Yes | Yes |
| [Homebrew](#homebrew) | | Yes | Yes |
| [MacPorts](#macports) | | Yes | |
| [Apt](#apt), [Dnf](#dnf), [Pacman](#pacman), [AUR](#aur), [Snap](#snap), [Flatpak](#flatpak) | | | [Depends on the distribution](#linux-distributions) |

Installer packages published by your organization (`.msi`, `.exe`, `.pkg`, `.dmg`) need no package
manager: see [WINDOWS_INSTALLER_FEEDS.md](WINDOWS_INSTALLER_FEEDS.md) and [PKG_FEEDS.md](PKG_FEEDS.md).

## WinGet

**Nothing to install.** WinGet is part of App Installer, which Windows 11 and current versions of
Windows 10 include and which the Microsoft Store keeps up to date. UniGetUI uses the system WinGet
when it is found and works; otherwise it uses Pinget, a WinGet client that ships with UniGetUI. On
the WinGet page, **WinGet command-line tool** chooses between them.

If WinGet lists no packages, try **Reset WinGet** on its page. To repair the system copy, update
**App Installer** from the Microsoft Store.

Check: `winget --version`

## Microsoft Store

**Nothing to install if your Microsoft Store is recent.** The Microsoft Store CLI (`store.exe`) is a
Preview tool (its banner reads `v22610.1401.18.0 - Preview`) that ships with recent versions of the
**Microsoft Store** app. To get it or update it, update **Microsoft Store** from the Store app's
Library page. It has been tested on Windows 11 only; whether it is available on Windows 10 is untested.

**Off until you turn it on.** Most of what the Microsoft Store manager lists, WinGet lists too, so it
is not enabled on its own when `store.exe` is found. Turn on **Enable Microsoft Store** on its
Settings page.

UniGetUI finds `store.exe` on `PATH`, and also checks `%LOCALAPPDATA%\Microsoft\WindowsApps\store.exe`.
It is offered on Windows only.

While the Microsoft Store manager is enabled, **Discover Packages** has a **Price** column with each
Store app's list price (`27,99 €`, `27,99 € · Game Pass` for a game included in Game Pass, **Free**).
It is the list price whether or not you already own the app: the Store CLI cannot tell. Hide it
like any other column, by right-clicking a column header. The Store reports no version before an
app is installed, so its search results show **Available once installed** as their version.

Installing an app you have not bought fails with the Store's own message, "You don't own this
product. You can purchase it from the Microsoft Store app."

`store updates` does not always report an update's new version; such an update shows **Latest** as
its new version. **Skip this version** has no version to skip there, so it pauses that app's updates
for 30 days instead.

The Store CLI supports searching the catalog, inspecting product details, listing installed Store apps,
installing apps, and checking for and applying updates (`store update ... --apply`). It has no
uninstall command, so UniGetUI uninstalls an MSIX Store app itself by removing its package for the
current user (`Remove-AppxPackage`). A Win32 Store app (Discord, OBS Studio, ...) has no MSIX
package; uninstall it from Windows Settings > Apps, or from its WinGet entry when WinGet shows it.

### Apps both WinGet and the Microsoft Store list

`winget install --source msstore` hands the install to the Microsoft Store's own installer, so Windows
cannot tell which of the two installed a Store app, and both list it: WinGet as an `MSIX\...` entry
or under one of its own manifests (`Microsoft.WindowsTerminal`) for MSIX apps, or under the app's
Store Product ID for Win32 apps, and the Microsoft Store manager under its own name for it.

WinGet comes first, and the Microsoft Store manager fills the gaps:

- **Installed Packages:** an app WinGet lists is shown under **WinGet** only, which can uninstall
  it. The Microsoft Store manager shows the Store apps WinGet does not list.
- **Software Updates:** a Store update is shown under **Microsoft Store** unless WinGet offers an
  update for the same app, so Store apps WinGet cannot update still get theirs. The Store's update
  is compared with WinGet's directly as well, so this holds when the Store's installed list failed.
- WinGet never hides anything. When WinGet is disabled or not ready, or its list failed, the
  Microsoft Store manager hides nothing either.

Apps are matched by package family name or Product ID, else by version and display name: the same
name for an app WinGet lists under its own manifest, or one name extending the other for a Win32
app (WinGet may append the version or a suffix, as in `CrystalDiskInfo 9.9.5`). An app whose names
differ more than that (Epic Games Launcher in WinGet, Epic Games Store in the Store) may appear under
both managers.

The Microsoft Store manager makes this choice when it loads its own list. If WinGet's list is still
loading, or has not been loaded yet (at startup WinGet may still be starting), it waits for it for up
to 30 seconds; after that it hides nothing until the lists are next reloaded.

Check: `store --version`

## Scoop

On the Scoop page, turn on **Enable Scoop**, then use **Install Scoop**. It sets the PowerShell
execution policy to `RemoteSigned` for your user, installs Scoop, `scoop-search`, and Git if Git is
missing, then restarts UniGetUI.

To install Scoop yourself instead, run this in a PowerShell window that is **not** elevated (Scoop's
installer refuses to run as administrator unless told to):

```powershell
Invoke-RestMethod -Uri https://get.scoop.sh | Invoke-Expression
```

UniGetUI also needs `scoop-search` and Git. When Scoop is found but either one is missing, UniGetUI
offers to install it when it starts, with `scoop install main/scoop-search` or
`scoop install main/git`, unless you chose not to be asked again.

UniGetUI finds `scoop.ps1` on `PATH` and runs it with PowerShell 7 when `pwsh.exe` is on `PATH`,
or with Windows PowerShell otherwise.

Check: `scoop --version`

## Chocolatey

UniGetUI no longer ships a copy of Chocolatey; install it once:

```powershell
winget install --exact --id Chocolatey.Chocolatey
```

Without WinGet, follow <https://chocolatey.org/install>.

UniGetUI looks for `C:\ProgramData\chocolatey\bin\choco.exe` first, then `choco.exe` on `PATH`.

Check: `choco --version`

## PowerShell 5.x

**Nothing to install.** UniGetUI uses Windows PowerShell (`powershell.exe` on `PATH`, else
`%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`) and manages modules from the
PowerShell Gallery through PowerShellGet (`Install-Module`, `Get-InstalledModule`).
UniGetUI reads sources through `Get-PSRepository` so discovery uses the same repository store as
`Register-PSRepository` and the PowerShellGet package commands. It accepts both the legacy
`SourceLocation` property and the `Uri` property returned by PowerShellGet 3.

Windows PowerShell ships with version 1.0.0.1 of PowerShellGet, which Microsoft no longer supports;
to update it, follow
<https://learn.microsoft.com/powershell/gallery/powershellget/install-powershellget>.

Some Windows builds ship Windows PowerShell without PowerShellGet: its `PowerShellGet\1.0.0.1` folder
is empty, PackageManagement is missing, and the manager reports that `Get-InstalledModule` is not
recognized. UniGetUI then offers to install PowerShellGet. It downloads PackageManagement 1.4.8.1
and PowerShellGet 2.2.5 from the PowerShell Gallery, checks each against the hash the gallery
publishes for it, and extracts both into `Documents\WindowsPowerShell\Modules`, following
<https://learn.microsoft.com/powershell/gallery/how-to/working-with-packages/manual-download>.
No administrator rights are needed.

Check: run `$PSVersionTable.PSVersion` in a Windows PowerShell window.

If the manager reports `Deserialize`, `Keys`, or `Values` errors, run `Get-PSRepository` in
Windows PowerShell. PowerShellGet stores the repository configuration in
`%LOCALAPPDATA%\Microsoft\Windows\PowerShell\PowerShellGet\PSRepositories.xml`; an empty or damaged
file can break both repository and installed-module listings. Preserve a backup before repairing
it. If it is empty, move it aside and run `Get-PSRepository` again so PowerShellGet can recreate
its default configuration; if PSGallery is still missing, run `Register-PSRepository -Default`.
Re-add any private repositories separately, then reload the manager's sources and packages.
UniGetUI does not reset this file automatically or check updates against an unresolved repository.

UniGetUI uses the per-user temp directory for Windows PowerShell when it inherits
`%SystemRoot%\Temp`, where PowerShellGet's `Add-Type` compilation can fail with
`No source files specified`. Explicit custom `TEMP` and `TMP` locations are preserved.

## PowerShell 7.x

Install PowerShell 7:

- **Windows:** `winget install --exact --id Microsoft.PowerShell`, or follow
  <https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows>
- **macOS:** `brew install powershell`, or follow
  <https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-macos>
- **Linux:** follow Microsoft's instructions for your distribution:
  <https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-linux>

UniGetUI finds `pwsh` on `PATH` and manages modules through PSResourceGet (`Install-PSResource`,
`Get-InstalledPSResource`), which PowerShell 7.4 and later include.

Check: `pwsh -NoProfile -Version`

## Pip

Install Python, which includes pip:

- **Windows:** `winget install --exact --id Python.Python.3.14` (this installer adds Python to
  `PATH`), or download it from <https://www.python.org/downloads/windows/>
- **macOS:** `brew install python`, or download it from <https://www.python.org/downloads/macos/>
- **Linux:** use your distribution's packages, for example `python3-pip` on Ubuntu.

UniGetUI always runs `python -m pip` with the Python it selects. On Windows it looks for `python`
on `PATH`, then for Pythons installed in Program Files, `%LOCALAPPDATA%\Programs\Python` and the
Python install manager's `%LOCALAPPDATA%\Python`. On macOS and Linux it looks for `python3`, then
`python`, on `PATH`. If typing `python` in a Windows terminal opens the Microsoft Store or reports
that the command is not found, UniGetUI ranks that alias below any installed Python. Python's
documentation covers this case: open Start, search for **Manage app execution aliases**, and check
the Python entries there (<https://docs.python.org/3/using/windows.html>).

Virtual environments, conda environments and embedded Pythons usually belong to another app, so
UniGetUI does not manage them unless you check them under **Python environments** in the Pip
settings. Checking one that is not managed by default requires the administrator setting that
allows changing package manager executables.

Check: `python -m pip --version` (or `python3 -m pip --version`)

## Uv

Install uv, Astral's Python tool environment manager:

- **Windows:** `winget install --exact --id astral-sh.uv`
- **macOS:** `brew install uv`
- **Linux:** `curl -LsSf https://astral.sh/uv/install.sh | sh` or the package of your
  distribution.

UniGetUI finds `uv` on `PATH` and runs every command as `uv tool <verb>`. uv installs Python
command-line tools into isolated tool environments, one per tool, and expects its own executable
directory on `PATH`; if `uv tool install` reports a missing executable directory, run
`uv tool update-shell` or log out and back in.

Check: `uv --version`

## Npm

Install Node.js, which includes npm:

- **Windows:** `winget install --exact --id OpenJS.NodeJS.LTS`
- **macOS:** `brew install node`
- **Windows or macOS without WinGet or Homebrew:** download it from <https://nodejs.org/en/download>
- **Linux:** use your distribution's packages, or [nvm](https://github.com/nvm-sh/nvm).

On Windows, UniGetUI finds `npm.cmd` on `PATH` and runs npm through Windows PowerShell.

On macOS and Linux, UniGetUI uses `npm` on `PATH` first. It also finds npm versions installed by nvm
(under `$NVM_DIR/versions/node/`, or `~/.nvm/versions/node/` when `NVM_DIR` is not set), so they
work even when nvm only sets up `PATH` in `~/.zshrc`. Among those, it prefers nvm's `default`
version, then the newest one.

Check: `npm --version`

## Bun

- **Windows:** `winget install --exact --id Oven-sh.Bun`
- **macOS:** `brew install oven-sh/bun/bun`
- **Linux, or without WinGet or Homebrew:** follow <https://bun.sh/docs/installation>

UniGetUI finds `bun` on `PATH` (on Windows, `bun.exe`, or the `bun.cmd` wrapper). It searches no
other folder, so the folder Bun is installed in must be on `PATH`.

Check: `bun --version`

## .NET Tool

.NET tools are a feature of the .NET **SDK**, so install the SDK:

- **Windows:** `winget install --exact --id Microsoft.DotNet.SDK.10`
- **macOS:** `brew install --cask dotnet-sdk`
- **Windows or macOS without WinGet or Homebrew:** download the SDK from
  <https://dotnet.microsoft.com/download>
- **Linux:** follow <https://learn.microsoft.com/dotnet/core/install/linux>

UniGetUI finds `dotnet` on `PATH`, and treats .NET Tool as missing when `dotnet tool -h` exits with
an error.

Check: `dotnet tool list --global`

## Cargo

Install Rust through rustup:

- **Windows:** `winget install --exact --id Rustlang.Rustup`
- **macOS, Linux, or Windows without WinGet:** follow <https://rustup.rs>

No Cargo extensions are needed. Older versions of UniGetUI also required `cargo-update` and
`cargo-binstall`; current versions search, install and update crates without them.

When UniGetUI installs or updates a crate, it downloads a verified prebuilt binary when the crate
publishes one for your platform. Otherwise it builds the crate with `cargo install --locked`, and it
always builds when the operation runs as administrator, uses custom Cargo arguments or build
settings, or comes from a source other than crates.io. Building needs a working linker and any
native libraries the crate uses; on Windows, Rust's default toolchain gets its linker from Visual
Studio or the Visual Studio Build Tools
(<https://rust-lang.github.io/rustup/installation/windows-msvc.html>).

UniGetUI finds `cargo` on `PATH`, and also in `$CARGO_HOME/bin` (or `~/.cargo/bin` when
`CARGO_HOME` is not set), so it works before a new terminal or session has picked up rustup's
`PATH` change.

Search always looks up crates on crates.io. When your Cargo configuration replaces `crates-io`
with a mirror or another source (`[source.crates-io] replace-with = ...`), Cargo refuses a plain
`cargo search`, so UniGetUI repeats the search with `--registry crates-io`. Installs and updates
then build the crate with `cargo install`, which downloads it through your replacement, so a crate
found on crates.io but missing from that source cannot be installed.

Check: `cargo --version`

## vcpkg

vcpkg is set up by cloning its repository and running its bootstrap script once:

```shell
git clone https://github.com/microsoft/vcpkg
```

Then run `bootstrap-vcpkg.bat` (Windows) or `bootstrap-vcpkg.sh` (macOS, Linux) inside the clone.
After that, UniGetUI re-runs the bootstrap script itself each time it loads vcpkg.

UniGetUI needs to know where that folder is. It uses the first of these that is set, and does not
move on to the next one when a value is wrong:

1. The folder chosen with **Change vcpkg root location** on the vcpkg page.
2. The `VCPKG_ROOT` environment variable.
3. A `vcpkg` on `PATH` whose folder contains a `triplets` folder.

UniGetUI also needs Git to refresh vcpkg's package list. When vcpkg is set up but Git is not on
`PATH`, UniGetUI offers to install Git when it starts, unless you chose not to be asked again: with
WinGet on Windows, with Homebrew (or the Xcode command-line tools when Homebrew is absent) on macOS,
and on Linux with the first of `apt-get`, `dnf`, `pacman` or `zypper` it finds.

Check: `vcpkg version`

## Homebrew

Install it from <https://brew.sh>:

```shell
/bin/bash -c "$(curl -fsSL https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh)"
```

UniGetUI finds `brew` on `PATH`, and also in `/opt/homebrew/bin`, `/usr/local/bin` and
`/home/linuxbrew/.linuxbrew/bin`. UniGetUI offers casks on macOS only.

Searches, package details and operations explicitly distinguish formulae from casks, including
when both have the same name. Updates reported with a tap-qualified name (`owner/tap/name`) are
matched to the short name Homebrew uses in its installed-package list.
If macOS denies a cask operation with a permission error, allow UniGetUI under **System Settings >
Privacy & Security > App Management**, then retry. UniGetUI points this out in the operation error.

Some casks run `sudo` to change or remove apps and files Homebrew cannot write. On macOS, UniGetUI
gives foreground operations a package-named password dialog for this (through `SUDO_ASKPASS`,
unless one is already set), so enter the password you sign in with when it appears; it gives up
after five minutes. The dialog passes the password straight to `sudo`, and UniGetUI does not keep
it. Background updates do not open a password dialog. When **Prohibit any kind of elevation** is
on, no dialog is offered and those operations fail. The operation error says why `sudo` failed:
no password entered, a wrong password, an account that is not an administrator, or elevation
prohibited.

When you update several Homebrew packages together, UniGetUI passes compatible packages to one
`brew upgrade` invocation, so `sudo` can normally reuse its short-lived authorization between
packages. Only updates without package-specific pre/post commands, process-kill hooks, or
reinstall requirements are batched; formulae, casks and packages with different custom update
arguments use separate invocations. Packages join only after their pre-operation checks pass.
If a batch command partially fails, UniGetUI checks which packages remain outdated before
reporting per-package results. A cancellation before the shared command starts excludes that
package, and canceling one active package does not stop the others. If Homebrew has already begun
the shared command, it may still update a package whose individual operation was canceled; the
shared command is stopped only if every participating operation is canceled. System `sudo` policy
can still require another password prompt.

Check: `brew --version`

## MacPorts

Install it with the installer for your version of macOS from
<https://www.macports.org/install.php>; there is no one-line command, since the installer depends on
the macOS release.

UniGetUI finds `port` on `PATH`, and also in `/opt/local/bin`. It is offered on macOS only.

MacPorts installs into `/opt/local`, which only an administrator can change, so installs, updates
and uninstalls always run through `sudo`: enter the password you sign in with when the UniGetUI
password dialog appears. An account that is not an administrator cannot change ports, and when
**Prohibit any kind of elevation** is on, these operations fail.

Updates are compared against the list of ports MacPorts keeps locally, which only changes when it
is synced. UniGetUI does not sync it on its own, since that needs the password every time: use
**Sync ports** on the MacPorts page, or run `sudo port selfupdate` in a terminal. Variants
(`+universal` and the like) are not offered as options; a port is installed with its default
variants, unless your `variants.conf` says otherwise, and an update keeps the variants it was
installed with. An update removes the version it replaces (`port -u upgrade`), and an uninstall
removes every installed version of the port, including inactive ones left by earlier updates.

Check: `port version`

## Linux distributions

UniGetUI decides which Linux package managers to offer from the `ID` and `ID_LIKE` lines of
`/etc/os-release`, so a derivative counts as the distribution it names there. If the file cannot be
read, all of them are offered.

| Manager | Offered when `ID` or `ID_LIKE` contains |
|---|---|
| Apt | `debian` or `ubuntu` |
| Dnf | `fedora`, `rhel` or `centos` |
| Pacman, AUR | `arch` |
| Snap, Flatpak | `ubuntu`, `debian`, `fedora` or `arch` |

## Apt

Apt is the package manager of Debian, Ubuntu and their derivatives; there is nothing to install.
UniGetUI finds `apt` on `PATH`, in `/usr/bin` or in `/usr/local/bin`.

Check: `apt --version`

## Dnf

Dnf is the package manager of Fedora, RHEL and CentOS; there is nothing to install. UniGetUI looks
for `dnf5` on `PATH` first, then `dnf` on `PATH`, then in `/usr/bin` and `/usr/local/bin`.

Check: `dnf --version`

## Pacman

Pacman is the package manager of Arch Linux and its derivatives; there is nothing to install.
UniGetUI finds `pacman` on `PATH`, in `/usr/bin` or in `/usr/local/bin`.

Check: `pacman -Q pacman`

## AUR

UniGetUI reaches the [Arch User Repository](https://aur.archlinux.org/) through an AUR helper:
`paru` or `yay`, whichever it finds first on `PATH`, in `/usr/bin` or in `/usr/local/bin` (paru is
preferred when both are present; pick the other one under the manager's executable settings).
Neither is in the official repositories; install one from the AUR itself following
<https://github.com/Morganamilo/paru#installation> or <https://github.com/Jguer/yay#installation>.

The manager lists the foreign packages `pacman -Qm` reports, which are usually AUR packages, and
checks them for updates with the helper's `-Qua`. While it is enabled and its helper is found,
Pacman lists only the packages of the official repositories (`pacman -Qn`), so no package appears
twice; turn the AUR manager off and Pacman lists everything again. Because the installed list comes
from pacman itself, AUR packages stay visible even when the helper is broken (for example after a
libalpm update, until the helper is rebuilt). Development packages that paru reports as
`latest-commit` are not offered as updates.

Packages are built as your user, never as root, because `makepkg` refuses to run as root; the
helper calls UniGetUI's own `sudo` (with its graphical askpass) or `pkexec` only to install the
built package. For the same reason the AUR manager is unavailable while UniGetUI itself runs as
root, and "Run as administrator" is ignored for AUR packages. Because the helper asks for those
rights itself, AUR operations are refused while elevation is prohibited in UniGetUI's settings.
yay's sudo loop is always turned off, since it runs `sudo -v` without the askpass flag and would
wait forever for a terminal; paru's is turned off only for an elevator other than sudo, since it
passes the flags along. UniGetUI passes its own `--sudoflags`, which replaces any `sudoflags` saved
in yay's configuration; paru can only add to the `SudoFlags` of its `paru.conf`, so a value set
there still reaches the elevator, which breaks operations when UniGetUI elevates with `pkexec`.
Commands copied from UniGetUI to run in a terminal leave out these elevation options, so the
helper prompts through its own `sudo` there. PKGBUILD review is skipped, since
there is no terminal to show it in. A helper that is neither paru nor yay (judged from its
`--version` output, then its file name) only gets the options both understand.

AUR packages are user-produced and are not reviewed by Arch Linux. Check who maintains a package and
read its PKGBUILD (linked from the package's AUR page) before installing it.

Check: `paru --version` or `yay --version`

## Snap

If `snap` is not available, install `snapd` following <https://snapcraft.io/docs/installing-snapd>.
UniGetUI finds `snap` on `PATH`, in `/usr/bin` or in `/usr/local/bin`.

Check: `snap --version`

## Flatpak

Install `flatpak` and add Flathub following <https://flathub.org/setup>. UniGetUI finds `flatpak` on
`PATH`, in `/usr/bin` or in `/usr/local/bin`.

Check: `flatpak --version`
