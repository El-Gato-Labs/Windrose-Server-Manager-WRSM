# WRSM

WRSM is a web control panel for Windrose dedicated servers. It runs on the Windows machine that hosts your server and opens in a normal browser.

It is built for the regular work of running a server: checking health, choosing the active server, watching the map, managing players, handling mods, running backups, and updating without digging through folders or hand-editing JSON.

## What WRSM does

- Keeps several Windrose server installs in one app and runs one at a time, because Windrose has allowed only one dedicated server per PC since patch 0.10.0.6.
- Keeps Dashboard, Map, Players, Console, World, Mods, Backups, Logs, and Settings tied to the server you select.
- Shows health, player count, CPU, memory, disk space, update state, auto restart, backups, and recent operations.
- Provides a live map with the selected server's islands, resources, fast travel points, known locations, ships, creatures, and players when live data is available.
- Uses local map icons and imported save data, so the map can still show permanent points when no player is online.
- Shows only supported WindrosePlus commands and player actions.
- Manages `.pak` mods and keeps related `.ucas` and `.utoc` files together.
- Backs up server files, worlds, and mods per server, keeps a set number of each backup type, and restores a backup after saving the current state first.
- Streams the game log and WindrosePlus events live in the console.
- Holds scheduled restarts while players are online. An in-game warning countdown is offered only when the installed WindrosePlus has an in-game message command; current versions (through 1.3.31) do not, so scheduled restarts wait for an empty server.
- Refuses config and mod changes while the server runs, because the game rewrites its config on shutdown, and keeps a copy of each config file before changing it.
- Stops the server with a shutdown request so the world can save, and only forces it closed if it does not exit in time.
- Keeps admin actions, server operations, and RCON output in one log trail.
- Checks Steam for a newer server build and GitHub for a newer WindrosePlus, and tells you; it never installs one by itself.
- Posts alerts to a Discord, Slack, or other webhook when the server crashes, an automatic operation or backup fails, or disk space runs low.
- Shows who played when, and for how long, over the last 30 days.

If WindrosePlus or the selected server does not support an action, WRSM says so. It does not pretend the action worked.

## Live map

The live map shows the selected server's world, not a generic layout. WRSM imports permanent locations from the server save and layers in live data from the running server when that data is available.

Live positions come from the WRSM plugin, which writes `wrsm_live_map.json` and `wrsm_world_layout.json` into the WindrosePlus data folder itself. While that feed is fresh WRSM only reads the files and sends nothing over RCON. With an older plugin, or once the feed has been stale for ten seconds, the relay service falls back to polling `wrsm.map` over RCON (every 10 seconds when nobody is online) and `wrsm.layout` at most every 15 minutes; the map page itself only reads the files these write. The Players page reads the same feed, and the console takes its command list from the file WindrosePlus writes when it loads, so neither waits for the game, which answers commands only every 6 seconds while the server is empty.

Filters let you focus on the things you care about, such as resources, fast travel, locations, ships, creatures, and players.

## Main features

### Servers

Add an existing Windrose server or install a new one with SteamCMD. WRSM keeps every install you add, but only one server runs at a time because Windrose allows one dedicated server per PC (since patch 0.10.0.6). To switch servers, stop the running one first. Auto restart, scheduled restarts, and backups follow the selected server.

### Dashboard

The server's name, state, uptime, and player count come first, with Start, Stop, and Restart next to them. Below is the day from midnight to midnight, with the current time and the times of the next restart and backups, then PC and game resource use (processor and memory over the last five minutes), update state, auto restart, and recent operations. A problem with WindrosePlus is shown at the top while the game runs. Restart right away. When WindrosePlus has an in-game message command, you can also warn players and restart after a countdown you can cancel; the control is off, with the reason shown, when it does not.

Auto restart only restarts a server that crashed. It never starts a server you stopped, and it pauses itself if the server keeps crashing. Updates take a backup of the world first. If an update fails, WRSM starts the server again, unless SteamCMD is still running and could be changing its files. WRSM also reports a server that is running but no longer responds; it does not restart that one by itself.

WRSM is shown in light or dark, following the setting of your system or browser.

### Players and console

See online and known players and use supported live inspection data. The console follows the game log (`R5/Saved/Logs/R5.log`) and the WindrosePlus event log live, keeps your command history, and completes `wp.*` commands with Tab.

### World, files, and mods

Edit common world settings through guided controls, open config files when you need direct access, and manage installed mods. Install a mod from a `.pak` or `.zip` file (up to 2 GB), turn it off, or remove it; UE4SS and WindrosePlus script mods are still installed by hand. Stop the server before changing them: the game rewrites its config when it shuts down. WRSM keeps the last 20 versions of each config file it changes under `wrsm_data/config-backups`.

### Backups and logs

Back up on demand or on a schedule, see each backup's size and whether it is complete, and download, restore, or delete it. WRSM keeps a set number of hourly, daily, and safety backups (taken before updates and restores). A restore checks that the backup's world exists, saves the current state first, and can recover if WRSM stops partway through. A scheduled backup that was due while another operation ran is taken when that operation ends. The list is grouped by day and can be filtered by type.

Scheduled restarts are off until you turn them on and use the host's time zone by default. When players are online, WRSM waits until the server is empty, warns players and counts down, or restarts immediately, depending on the setting you choose.

Every admin action and server operation goes into the audit log. WRSM keeps the current audit file and the five before it (5 MB each) as `wrsm_data/audit.jsonl` and `audit.1.jsonl` to `audit.5.jsonl`, and 14 days of its own log under `wrsm_data/logs`.

### Alerts, updates, and troubleshooting

Alerts are off until you enter a webhook address under Settings. WRSM stores the address in `wrsm.json`, never shows it again, and sends the server name and the event to it, plus player names if you turn on join and leave alerts.

Update checks run a few minutes after WRSM starts and every 6 hours after that. They contact Steam (through SteamCMD, once it is installed) and GitHub, and send nothing about you or your server. You can turn them off in Settings.

Settings can also start WRSM when you sign in to Windows, and download a diagnostics file for bug reports. Passwords, the webhook address, invite code, IP addresses, Steam IDs, and folder paths are removed from it, but player names and chat in the game log are not, so look through it before you share it.

## Requirements

WRSM is for Windows-hosted Windrose dedicated servers.

You need:

- Windows.
- A Windrose dedicated server, or a folder where WRSM can install one.
- A modern browser.
- SteamCMD for installs and updates. WRSM can install SteamCMD if it is not already set up.
- WindrosePlus and UE4SS for live map, player tools, console commands, and other WindrosePlus-backed features.

Some features depend on the WindrosePlus version and command support available on the selected server.

## Installation

Most users should download the WRSM Windows release package from GitHub Releases. Do not use GitHub's auto-generated Source code ZIP unless you want to build WRSM yourself.

1. Download the WRSM Windows release ZIP.
2. Extract it on the Windows machine that hosts your Windrose server.
3. Run `WRSM.Server.exe`.
4. Open the WRSM address printed in the console window.
5. Open Servers.
6. Choose Adopt Existing to add a server that is already installed, or Install with SteamCMD to install a server into a new folder.
7. Select the server you want WRSM to manage.

WRSM does not ask for a WRSM account, login, or password by default. It is a localhost-only admin tool and binds to `127.0.0.1`, so keep it on the host machine that runs the Windrose server. WRSM only answers requests addressed to `localhost`, `127.0.0.1`, or `[::1]` on its own port, and it rejects state-changing requests from other web pages, so a website you visit cannot drive WRSM through your browser. Use one of those addresses to reach WRSM; a custom host name or reverse proxy in front of it is not supported. WRSM also only answers browsers and tools running under the same Windows account as WRSM itself, so other accounts on the same PC cannot use it. If you turn on password protection in `wrsm.json`, WRSM shows a sign-in page and a Sign out button. Run WRSM and your browser as the same signed-in user. Running WRSM as a Windows service under another account, or opening it from an elevated browser while WRSM is not elevated, is refused.

On first run, WRSM chooses its own local port in the `18000-18999` range, saves it in `wrsm.json`, and prints the exact address to open. That port is separate from WindrosePlus.

Do not install Windrose servers under Program Files or a drive root. Use a normal folder such as `C:\WindroseServers\MyServer` or another local drive.

## Launching from project files

If you downloaded the source code, cloned the repository, or otherwise received the project files, build the web UI before starting WRSM:

```powershell
npm install --prefix web
npm --prefix web run build
dotnet run --project src/WRSM.Server/WRSM.Server.csproj
```

This source-code path requires the .NET 8 SDK and Node.js with npm. It is for contributors and advanced users. The GitHub release ZIP is the simpler path for running WRSM.

## First run

After installation, check Servers, Dashboard, Map, Backups, and Settings. That confirms WRSM can see your selected server, WindrosePlus, SteamCMD, backup setup, and display timezone.

If SteamCMD is missing, WRSM installs it automatically the first time it needs to install or update a server.

If WindrosePlus is missing or not configured on the selected server, WRSM still opens, but WindrosePlus-backed features show as unavailable until that dependency is ready.

Back up your server before major updates, mod changes, or world setting changes.

## License and credit

WRSM is open source under the [Apache License 2.0](LICENSE). You may use, change, and share it, also commercially.

If you share WRSM or something built from it, you must credit this project: keep the [NOTICE](NOTICE) file and the copyright notices, include the license, and say which files you changed. For example:

> Based on [WRSM, the Windrose Server Manager](https://github.com/El-Gato-Labs/Windrose-Server-Manager-WRSM) by El-Gato-Labs.

The map artwork belongs to its owners and is not covered by this license; see [NOTICE](NOTICE).
