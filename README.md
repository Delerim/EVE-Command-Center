# EVE Command Center

A Windows command center for EVE Online: live client previews, mining fleet monitoring, pilot intelligence, and corporation moon operations.

## Download

**[Download for Windows x64](https://github.com/Delerim/EVE-Command-Center/releases/latest/download/EVE-Command-Center-Windows-x64.zip)**

Extract the ZIP to a writable folder and run **EVE Command Center.exe**. Requires Windows 10 version 2004 or later. The .NET runtime is included.

Upgrading: close the app and replace its executable. Keep your settings JSON files beside it. Linked credentials and moon history remain in local application data.

[Release notes](https://github.com/Delerim/EVE-Command-Center/releases) | [Report a bug](https://github.com/Delerim/EVE-Command-Center/issues)

## Features

- Combined live client overview, hotkeys, cropped previews, and saved client layouts.
- Mining fleet overview with idle alerts, cycle timers, ore valuation, and history.
- [Ore-toon stash monitor](docs/ore-stash-watch.md) with balanced SELL / ASSESS / DON'T SELL advice and grouped selling-point alerts.
- [Janice corp payout simulation](docs/janice-simulation.md) with 90% buy/split/sell scenarios, 100% Jita comparisons, route costs and per-ore discount limits.
- Pilot skills, training, assets, fittings, wallet information, and ship defense calculations.
- Industry projects, owned blueprint library, shared material reservations, and suggested multi-BPC craft bundles from personal hangars and cans.
- Corporation moon calendar, mining ledger, ore profiles, and period reporting.
- Corporation contracts with Janice buyback checks, approved destinations, in-game links, contents inspection, and new-contract alerts.
- Desktop moon alerts for low fuel and drills without an extraction scheduled. Moon and contract monitoring runs in the background while Command Center is running, even when their windows are closed.
- Dark teal interface, configurable overlays, translated settings, and per-character controls.

Client switching: open **Settings → Hotkeys → Switch clients (cycle all)** to bind Next client and Previous client. For mining hold evidence, `LOG` is anchored, `LOG?` is incomplete, `ESI` is a cached inventory, `OLD` is stale, and `?` is unavailable. The FPS Limiter diagnostics show requested limits, the profile on disk, and sampled FPS independently.

Cloud companion: [desktop/cloud integration boundary](https://github.com/Delerim/EVE-Command-Center-Cloud/blob/main/docs/06_WINDOWS_AGENT_SYNC.md). Local mining and client controls remain desktop-only; sending desktop data is not enabled.

Contracts: open CONTRACTS in the fleet overview, reconnect a corporation-data toon to grant the required scopes, then choose USE TOON / REFRESH. The first successful refresh establishes a notification baseline; later new contracts generate alerts. [Contract checks and permissions](docs/contracts.md).

## Build

Install the .NET 8 SDK on Windows, then:

```powershell
git clone https://github.com/Delerim/EVE-Command-Center.git
cd EVE-Command-Center
dotnet publish EveCommandCenter.csproj -c Release -o artifacts/publish
```

Output: `artifacts/publish/EVE Command Center.exe`.

## Releases

For every patch, update `Version` in `EveCommandCenter.csproj` and rewrite `RELEASE_NOTES.md` with the matching first line (`# EVE Command Center vX.Y.Z`) and that patch's changes. The release workflow uses this file verbatim for GitHub and the in-app update dialog. Run `./scripts/Validate-ReleaseNotes.ps1` before tagging; CI rejects mismatched or empty notes.

Push a version tag matching the project version, such as `v3.5.4`, to publish a GitHub Release with a portable ZIP, updater executable, and SHA-256 checksums. Pushes to `main` also produce a GitHub Actions build artifact. On startup, the app checks this repository and shows release notes for newer versions. Choose Update & Restart or Skip & Launch. Disable startup updates in Settings > About if needed.

## Credits

See [NOTICE.md](NOTICE.md) for project origins and acknowledgments. EVE Online belongs to CCP Games; this is a community project.
