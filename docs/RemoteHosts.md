# Remote hosts

UniGetUI can inventory and maintain packages on other machines over SSH, and on local WSL distros without SSH. The GUI stays local: you pick **This PC**, a saved SSH host, or an enabled WSL distro on Discover, Updates, and Installed.

## SSH requirements

- OpenSSH client (`ssh` / `ssh.exe`) on the machine running UniGetUI.
- A destination that already works non-interactively: `ssh <host> true` must succeed. UniGetUI does not store passwords, keys, or sudo secrets, and it does not wrap `sshpass`.
- The host key must already be in `known_hosts`. First-connection prompts stay in a terminal, out of band.
- Windows and macOS remotes must have UniGetUI installed. Linux remotes can run agentless against apt, dnf, or pacman (plus snap/flatpak/npm/pip/cargo when present). If UniGetUI is installed on Linux, the agent is preferred so every manager works.

## How SSH connections run

UniGetUI launches:

```
ssh -T -o BatchMode=yes -o StrictHostKeyChecking=yes
    -o ConnectTimeout=10 -o ServerAliveInterval=5 -o ServerAliveCountMax=3
    -- <destination> <remote-command>
```

`BatchMode` refuses password and host-key prompts. Aliases, `IdentityFile`, and `ProxyJump` from `~/.ssh/config` still apply.

Do **not** tunnel the [localhost IPC API](IPC.md). The remote agent is a one-shot `unigetui remote --protocol 1 …` process that writes JSON to stdout. See [CLI.md](CLI.md).

## WSL distributions

On Windows, UniGetUI lists installed WSL distros (`wsl.exe --list --verbose`) and shows them in Settings → Remote hosts. Enable or disable which distros appear in the host picker. Helper VMs such as `docker-desktop` are omitted.

Package commands run through `wsl.exe` (`CreateNoWindow = true`, streaming `/bin/sh -s` over redirected pipes), with no SSH, stored keys, or flashing console windows. Listing distros uses `wsl.exe --list --verbose`, default-user commands run via `wsl.exe -d <distro> --cd ~ -- /bin/sh -s`, and privileged system-package actions (`apt`, `dnf`, `pacman`, `snap`) elevate via `wsl.exe -d <distro> -u root --cd ~ --exec /bin/sh -s` without requiring passwordless `sudo`.

- Selecting a **Stopped** distro starts it. The first WSL 2 boot can take a little while.
- User-space commands (`pip`, `cargo`, `npm`, `flatpak`) run as the distro's default user, with Windows `/mnt/<drive>` host paths stripped from `PATH`.
- WSL destinations are always treated as Linux. A Windows UniGetUI agent inside the distro is not required.

## Elevation

Interactive UAC and `sudo` password prompts cannot run over BatchMode SSH.

- On WSL, system package operations (`apt`, `dnf`, `pacman`, `snap`) and `apt` metadata refreshes elevate automatically via `wsl.exe -d <distro> -u root --exec /bin/sh -s`, so stock Ubuntu/Debian/Fedora/Arch distros work without configuring passwordless `sudo`.
- On SSH remotes, system packages without passwordless `sudo -n` (Linux) or an already-elevated session (Windows SSH) stay **visible and read-only**.
- User-space tools (npm, pip, cargo, flatpak, and similar) can still update or uninstall when the remote user owns them.

## v1 limits

- Install from Discover is disabled on remotes until remote install is implemented. Search on Discover requires the UniGetUI agent.
- apk and Zypper are not supported yet.
- Bundles, ignored-updates, and IPC package DTOs stay local-only.
- Windows remotes without UniGetUI installed are not supported.
- WSL is Windows-only and does not use SSH.
