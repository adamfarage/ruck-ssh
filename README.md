<p align="center"><img src="docs/ruck-256.png" width="128" alt="Ruck SSH icon"></p>

# Ruck SSH™

**Your SSH kit, packed and ready.** A lightweight, portable SSH manager for Windows 11. It runs on the Windows Terminal engine and the OpenSSH built into Windows, and it finds your Tailscale and NetBird machines on its own.

![Ruck SSH](docs/screenshot.png)

## Why Ruck

When you run a home lab or a fleet of servers, you end up with dozens of machines, a pile of hostnames and settings spread across PCs. Ruck puts them all in one tree:

- **One portable exe.** There is no installer and nothing is written to the registry. Your setup lives in one `config.json`, and you can point that at OneDrive, Nextcloud or a Git folder to sync it.
- **The real Windows Terminal engine.** Every tab runs on the Windows Terminal renderer and ConPTY, so colors, Unicode, Nerd Font glyphs and oh-my-posh prompts render exactly as they do in Windows Terminal. Ruck also uses the font and color scheme you've already set there.
- **The OpenSSH already on your machine.** Ruck runs Windows' own `ssh.exe`, `scp.exe` and `sftp.exe`. Your `.ssh\config`, keys, agent and `known_hosts` keep working as they already do.
- **Your keys stay in your password manager.** Ruck never stores a private key. It uses whatever SSH agent you run: Bitwarden (cloud or self-hosted Vaultwarden), or the agent built into Windows.

## Features

### Connections
- **Folders whose settings pass down.** Set the user, port, key, jump host, ssh options, startup command, password, tunnels, snippets, color, tags or session logging once on a folder, and everything inside it inherits them. A host overrides only the fields it sets.
- **A settings dialog that shows its sources.** Each inherited value names the folder it comes from, and the dialog shows the exact `ssh` command that will run.
- **An Import menu with four sources:**
  - **Tailnet:** your Tailscale SSH machines.
  - **NetBird:** your NetBird peers.
  - **.ssh:** your `.ssh\config` and `known_hosts`, with each host's address, user, port, key and jump host as fields you can edit.
  - **Bitwarden:** the keys in your Bitwarden agent. Pick one on a host or folder, and ssh offers only that key.
- **Export** of your saved hosts to `.ssh\sshapp.conf`.
- **Colors and tags.** Color a folder (prod = red) and it shows on every host and tab inside it. Tags are searchable.

<p align="center"><img src="docs/folder-color.gif" width="720" alt="Changing a folder color updates every host inside it"></p>

<p align="center"><img src="docs/settings-folder.png" width="360" alt="Folder settings, with the connections they apply to"> <img src="docs/settings-host.png" width="360" alt="Host settings, with inherited values and the folder they come from"></p>

### Tailscale and NetBird
- **Live folders** list your Tailscale SSH machines and NetBird peers, refreshed every 30 seconds, with online status, OS and tags. They work with hosted Tailscale and with Headscale.
- **Tailscale SSH just works.** Save a username, leave the password and key empty, and connect.

### Tabs and terminals
- **Windows Terminal-style tabs:** duplicate, rename, reconnect with Enter, and pop a tab out into Windows Terminal.
- **Split panes:** Alt+Shift+Plus splits a tab side by side, Alt+Shift+Minus stacks it.
- **Ctrl+K quick connect:** fuzzy search across saved and live hosts, with recent ones first. Type `ssh <anything>` for a one-off, or `>` to run a saved snippet in the current tab.
- **Broadcast input:** type once and it goes to every tab in a folder, or to all tabs.
- **Session logs:** turn logging on for a host or folder and the output goes to `logs\<host>\<date>.log`.
- **Copy and paste like Windows Terminal:** Ctrl+C copies a selection (or sends Ctrl+C), Ctrl+V pastes, right-click copies or pastes, and multi-line pastes wait for Enter.
- **Restored tabs:** saved hosts' tabs that were open when you closed Ruck reopen on the next start.

<p align="center"><img src="docs/quick-connect.gif" width="720" alt="Ctrl+K quick connect with fuzzy search"></p>

### Files and tunnels
- **Local and remote file panes.** Browse the active host over SFTP, and drag files between your PC and the server.
- **Drag to upload:** drop files or folders onto a host or its tab to send them with `scp`.
- **Saved tunnels:** local, remote and dynamic port forwards on a host or folder, which you start and stop from the host's menu.

### Passwords
- **Optional saved passwords,** encrypted with Windows DPAPI for your user account.
- **Typed only at the right prompt:** a saved password goes in at ssh's own login prompt for that host, never into a running shell.

## Get started

1. Download the zip from [Releases](../../releases) and unzip `ruck.exe` into a folder under your user profile, such as `%USERPROFILE%\Apps\Ruck`.
2. Run it. Windows 11 already includes the OpenSSH client. Tailscale, NetBird and Bitwarden are optional.
3. Open the **Import** menu, or press **Ctrl+K** and start typing.

The SmartScreen filter may warn you on first launch, because the exe isn't code-signed yet.

## Use Bitwarden or Vaultwarden for SSH keys

Keep your keys as SSH key items in Bitwarden. The Bitwarden desktop app then acts as an SSH agent for `ssh.exe`, so your keys follow your vault to every PC.

To set it up, choose **More > Use Bitwarden for SSH keys...**, or run the script:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\tools\Enable-BitwardenSshAgent.ps1
```

The script installs Bitwarden desktop if it's missing, then turns off the Windows OpenSSH agent, which needs one admin prompt. After that, in Bitwarden, log in and go to **Settings > Enable SSH agent**.

**Self-hosted Vaultwarden:** SSH key items are still behind a server flag. Set `EXPERIMENTAL_CLIENT_FEATURE_FLAGS=ssh-key-vault-item,ssh-agent` and restart Vaultwarden.

## Sync your setup

To keep your setup in a synced folder, choose **More > Config location...**, or start Ruck with:

```powershell
ruck.exe --config "$env:OneDrive\Ruck"
```

With your keys in Bitwarden and `config.json` in a synced folder, every PC has the same setup, with no account and no subscription. Saved passwords are the exception: DPAPI decrypts them only on the PC that saved them, so you re-enter each one once on a new PC.

## Security notes

- Ruck never stores private keys. With the Bitwarden key import, it saves public keys only.
- `config.json` holds host names, users, ports and options, and is readable by anyone who can read its folder. Keep Ruck under your user profile.
- Options in `config.json` are passed to ssh as `-o`, so treat the file like your `.ssh\config`.
- Saved passwords go to ssh only through its own password prompt for that host, never through the terminal, and never when the connection uses a jump host.
- Ruck refuses to upload folders that contain links or junctions. Don't upload a folder that someone else is changing while the upload runs.

## Known issues

- **Open in Windows Terminal:** options or startup commands containing `\"` may not survive Windows Terminal's command-line handling.
- **NVIDIA G-Sync / variable refresh:** a terminal opening can briefly switch G-Sync on, which may flicker. Fix it once per PC: NVIDIA Control Panel > Manage 3D settings > Program Settings > Add > `ruck.exe` > set **Monitor Technology** to **Fixed Refresh** > Apply.

## Build from source

You'll need the .NET 10 SDK:

```powershell
winget install Microsoft.DotNet.SDK.10
```

Run it from source:

```powershell
dotnet run --project src/RuckSsh
```

Or build the portable exe:

```powershell
dotnet publish src/RuckSsh -c Release -o publish
```

## Roadmap

- macOS and Ubuntu versions
- Code signing and a winget package

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Committers and reviewers: [Adam Farage](https://github.com/adamfarage)
- Approvers: [Adam Farage](https://github.com/adamfarage)

Every signed release is built by GitHub Actions from this repository's source and approved by hand before signing.

## Privacy

Ruck sends nothing anywhere unless you ask it to, with one exception: once a day it asks GitHub (api.github.com) whether a newer release exists, and shows a link in the status bar if one does. It never downloads anything. A setting to turn this check off is coming in v1.0.1.

## Contributing

Issues and pull requests are welcome. Ruck stays light by building on the platform's own tools, with custom code only where there's no other way.

## License

MIT. See [LICENSE](LICENSE).
