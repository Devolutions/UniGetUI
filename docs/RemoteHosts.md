# Remote hosts

UniGetUI can inventory and maintain packages on other machines over SSH, and on local WSL distros without SSH. The GUI stays local: you pick **This PC**, a saved SSH host, or an enabled WSL distro on Discover, Updates, and Installed.

## SSH requirements

- OpenSSH client (`ssh` / `ssh.exe`) on the machine running UniGetUI. It is looked up in the absolute directories on `PATH`, then in `%SystemRoot%\System32\OpenSSH`; the current directory is never searched.
- A destination that already works non-interactively: `ssh <host> true` must succeed. UniGetUI does not store passwords, keys, or sudo secrets, and it does not wrap `sshpass`.
- The host key must already be in `known_hosts`. First-connection prompts stay in a terminal, out of band.
- Windows and macOS remotes must have UniGetUI installed. On macOS the agent is found on `PATH` or in `/Applications/UniGetUI.app` (or `~/Applications`). Linux remotes can run agentless (see [Linux support](#linux-support)). If UniGetUI is installed on Linux, the agent is preferred so every manager works, except for system package actions (see [Elevation](#elevation)).

## How SSH connections run

UniGetUI launches:

```
ssh -T -o BatchMode=yes -o StrictHostKeyChecking=yes
    -o ConnectTimeout=10 -o ServerAliveInterval=5 -o ServerAliveCountMax=3
    -o ForwardAgent=no -o ForwardX11=no -o ClearAllForwardings=yes -o Tunnel=no
    -o PermitLocalCommand=no -o RemoteCommand=none
    -- <destination> <remote-command>
```

`BatchMode` refuses password and host-key prompts. Aliases, `IdentityFile`, and `ProxyJump` from `~/.ssh/config` still apply; agent, X11 and port forwarding, tunnels, `LocalCommand` and `RemoteCommand` from it do not.

The remote command is `uname -s` to identify the host (once per session), the agent command on Windows, and `/bin/sh -s` for everything else, with the script sent on standard input. The login shell only parses `/bin/sh -s`, so fish, csh, and nushell login shells work.

A command is stopped after 30 minutes, an inventory refresh after 10, and either one when it prints more than 32 MiB. The host then shows an error instead of loading forever.

Do **not** tunnel the [localhost IPC API](IPC.md). The remote agent is a one-shot `unigetui remote --protocol 1 …` process that writes JSON to stdout. See [CLI.md](CLI.md).

## Linux support

Without the agent, UniGetUI reads the system package manager chosen from `/etc/os-release` (`ID`, `ID_LIKE`), then from whichever is installed:

| System manager | Distributions | Notes |
|---|---|---|
| apt | Debian, Ubuntu, Linux Mint, Pop!_OS, Kali | Multi-Arch packages (`libc6:amd64`) keep their updates. |
| dnf | Fedora, RHEL 8+, AlmaLinux, Rocky, CentOS Stream, Amazon Linux 2023 | |
| zypper | openSUSE Leap, Tumbleweed, Slowroll, SLES | **Update all** runs `dist-upgrade` on Tumbleweed and Slowroll, `update` elsewhere. |
| pacman | Arch, Manjaro, EndeavourOS | Updates are checked against a throwaway copy of the sync databases (or `checkupdates`). Updating any package runs `pacman -Syu`, the only upgrade Arch supports. |
| apk | Alpine | Lists the packages in `/etc/apk/world`, plus any package with an update. |

Image-based systems (Fedora Atomic, Bazzite and other `rpm-ostree` systems), and systems that use yum only, xbps, emerge, Nix, eopkg, swupd or slackpkg, show a "not supported yet" message. Their user-level packages are still listed.

On every distribution, snap, flatpak, npm, pip and cargo are listed when present:

- PATH includes the usual per-user tool directories, since no login shell runs the scripts: `~/.local/bin`, `~/.cargo/bin`, Volta, Bun, pnpm, fnm, mise, asdf, pyenv, nvm, and Homebrew on Linux.
- pip is skipped where the distribution marks its Python `EXTERNALLY-MANAGED` (PEP 668, as Debian 12+, Ubuntu 23.04+ and Arch do). With the distribution's own Python, only per-user installs (`pip --user`) are listed, so packages apt or dnf installed do not appear as pip packages.
- When snap is installed but snapd is not running (WSL without systemd), a message says so.
- npm packages in a root-owned global directory are changed through sudo, or as root on WSL.

Uninstalling refuses to remove anything else: apt's simulation and rpm's test run must show that no other installed package would go with it. Remove such a package from a terminal if that is intended. pacman refuses on its own.

Package ids must be plain names (letters, digits and `. _ + - @ ~ :`, or `@scope/name` for npm), so a path, URL or version spec never reaches a package manager running as root.

## WSL distributions

On Windows, UniGetUI lists installed WSL distros (`wsl.exe --list --verbose`) and shows them in Settings → Remote hosts. Enable or disable which distros appear in the host picker. Helper VMs such as `docker-desktop` are omitted.

Package commands run through `wsl.exe` (`CreateNoWindow = true`, streaming `/bin/sh -s` over redirected pipes), with no SSH, stored keys, or flashing console windows. Listing distros uses `wsl.exe --list --verbose`, default-user commands run via `wsl.exe -d <distro> --cd ~ -- /bin/sh -s`, and privileged system-package actions (`apt`, `dnf`, `zypper`, `pacman`, `apk`, `snap`) elevate via `wsl.exe -d <distro> -u root --cd ~ --exec /bin/sh -s` without requiring passwordless `sudo`.

- Selecting a **Stopped** distro starts it. The first WSL 2 boot can take a little while.
- User-space commands (`pip`, `cargo`, `npm`, `flatpak`) run as the distro's default user, with Windows `/mnt/<drive>` host paths stripped from `PATH` before anything is looked up.
- WSL destinations are always treated as Linux. A Windows UniGetUI agent inside the distro is not required.

## Elevation

Interactive UAC and `sudo` password prompts cannot run over BatchMode SSH.

- On WSL, system package operations and `apt` metadata refreshes elevate automatically via `wsl.exe -d <distro> -u root --exec /bin/sh -s`, so stock distros work without configuring passwordless `sudo`.
- On Linux SSH remotes, system package actions always run the agentless script, even when UniGetUI is installed, because it can elevate with `sudo -n` and the agent cannot. Without passwordless `sudo -n`, system packages stay **visible and read-only**. `sudo` and the commands it runs are looked up in the system directories only.
- On Windows SSH remotes, system-wide changes need an already-elevated session.
- User-space tools (npm, pip, cargo, flatpak, and similar) can still update or uninstall when the remote user owns them.

## v1 limits

- Install from Discover is disabled on remotes until remote install is implemented. Search on Discover requires the UniGetUI agent.
- Bundles, ignored-updates, and IPC package DTOs stay local-only.
- Windows remotes without UniGetUI installed are not supported.
- WSL is Windows-only and does not use SSH.
