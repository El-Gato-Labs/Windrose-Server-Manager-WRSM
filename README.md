# WRSM

WRSM is a web control panel for Windrose dedicated servers. It runs on the Windows machine that hosts your server and opens in a normal browser.

It is built for the regular work of running a server: checking health, choosing the active server, watching the map, managing players, handling mods, running backups, and updating without digging through folders or hand-editing JSON.

## What WRSM does

- Manages multiple Windrose servers from one app.
- Keeps Dashboard, Map, Players, Console, World, Mods, Backups, Logs, and Settings tied to the server you select.
- Shows health, player count, CPU, memory, disk space, update state, auto restart, backups, and recent operations.
- Provides a live map with the selected server's islands, resources, fast travel points, known locations, ships, creatures, and players when live data is available.
- Uses local map icons and imported save data, so the map can still show permanent points when no player is online.
- Shows only supported WindrosePlus commands and player actions.
- Manages `.pak` mods and keeps related `.ucas` and `.utoc` files together.
- Backs up server files, worlds, and mods.
- Keeps admin actions, server operations, and RCON output in one log trail.

If WindrosePlus or the selected server does not support an action, WRSM says so. It does not pretend the action worked.

## Live map

The live map shows the selected server's world, not a generic layout. WRSM imports permanent locations from the server save and layers in live data from the running server when that data is available.

Filters let you focus on the things you care about, such as resources, fast travel, locations, ships, creatures, and players.

## Main features

### Servers

Add an existing Windrose server or install a new one with SteamCMD. Selecting a server changes what the rest of WRSM controls without stopping other running servers.

### Dashboard

Check server state, WindrosePlus health, host resource use, player count, update state, auto restart, backups, and recent operations.

### Players and console

See online and known players. Use supported live inspection data and send supported `wp.*` WindrosePlus commands from the console.

### World, files, and mods

Edit common world settings through guided controls, open config files when you need direct access, and manage installed mods.

### Backups and logs

Run backups, review backup history, and keep an audit trail of server operations and admin actions.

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

WRSM does not ask for a WRSM account, login, or password by default. It is a localhost-only admin tool and binds to `127.0.0.1`, so keep it on the host machine that runs the Windrose server.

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

