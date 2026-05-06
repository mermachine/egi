# egi — Dalamud plugin

This is the in-game half of egi: a Dalamud plugin that runs alongside the
FFXIV client, perceives the world, and (eventually) accepts non-combat
commands from an external agent over a localhost websocket.

> **Status: phase 0 — scaffold only.** Plugin loads, registers `/egi`,
> prints a heartbeat. No websocket, no event hooks. Use this to verify
> your build/load loop before we put real machinery in.

For the long version of what this plugin will become, see the repo-root
[ARCHITECTURE.md](../ARCHITECTURE.md).

## Prerequisites

- **Windows** for development. (Runtime works on Mac via XIV-on-Mac, but
  the build/iterate loop is rough on Mac.)
- **XIVLauncher** with Dalamud enabled. Plugin development DLLs land at
  `%AppData%\XIVLauncher\addon\Hooks\dev\` automatically.
- **.NET 10 SDK** (`dotnet --version` should report `10.x`). Current
  Dalamud targets `net10.0-windows`.

## Build

From the repo root:

```pwsh
dotnet build plugin/Egi.csproj -c Debug
```

Output lands in `plugin/bin/Debug/`. You'll see `Egi.dll` and `Egi.json` —
the manifest must be next to the DLL or Dalamud won't recognize it as a
plugin. (The DLL is x64 via `<PlatformTarget>` even though the output
dir doesn't say so.)

If your Dalamud dev DLLs live somewhere other than the default, override
the path:

```pwsh
dotnet build plugin/Egi.csproj -c Debug -p:DalamudLibPath="D:\path\to\addon\Hooks\dev\"
```

## Load as a dev plugin

1. Launch FFXIV through XIVLauncher.
2. In-game, run `/xlsettings` → **Experimental** tab.
3. Under **Dev Plugin Locations**, add the build output folder:
   `<repo>\plugin\bin\Debug\`
4. Click **Save and Close**.
5. Run `/xlplugins` → **Dev Tools** → **Installed Dev Plugins**. `Egi`
   should appear; toggle it on.

You should see in chat:

```
[egi] online — bridge not yet wired up. Phase 0 scaffold.
```

Type `/egi` in chat — the plugin replies with its alive heartbeat.

## Iterate

After code changes:

```pwsh
dotnet build plugin/Egi.csproj -c Debug
```

Then in-game: `/xlplugins` → find Egi → toggle off → toggle on. Dalamud
hot-reloads from the new DLL on each enable. (You can also run
`/xldev` → "Reload Plugin" if you've enabled the dev menu.)

## Why classic SDK, not `Dalamud.NET.Sdk`?

The newer `Dalamud.NET.Sdk` is the official current pattern and handles
manifest/packaging for us, but it pulls from the `nuget.dalamud.dev` feed
and pins to a specific SDK version. While the plugin is a few hundred
lines and we're still verifying the toolchain on this machine, the
classic SDK + explicit `<Reference HintPath>` pattern keeps build errors
local to our code rather than to NuGet feed configuration. Worth
revisiting once the plugin grows past trivial.
