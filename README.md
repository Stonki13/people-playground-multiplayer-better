# People Playground Multiplayer Better

**PlayLink 3.2.4** is an unofficial up-to-12-player co-op mod for People Playground on Windows x64. One player hosts the physics simulation. Up to 11 friends can join, drag objects, fire weapons, drive vehicles, build connections, use shared Workshop mods, chat, and spawn items in the same scene.

**[Download PlayLink Manager](https://github.com/Stonki13/people-playground-multiplayer-better/releases/latest/download/PlayLink-Manager.exe)** · [ZIP version](https://github.com/Stonki13/people-playground-multiplayer-better/releases/latest/download/PlayLink-3.2.zip) · [Report a problem](https://github.com/Stonki13/people-playground-multiplayer-better/issues)

## Install once

1. Download **PlayLink-Manager.exe** once and keep it anywhere you like (Desktop, Downloads, or its installed copy in `Mods\PlayLink\PlayLink-Manager.exe`). Click **Install**. The ZIP contains the same manager and this guide.
2. Start **People Playground** normally in Steam. Your existing settings, saves and Workshop content stay in the normal game folder.

## Update or roll back

**PlayLink-Manager.exe** is a permanent launcher/updater you never need to redownload manually. Keep your copy anywhere or open **F4 → Manage Updates** from the Main Menu or inside a map. Opening the manager checks this repository's latest stable release on GitHub. Click **Update** (or **Install**) to download the latest PlayLink release. If the game is open, click **Update on exit** and leave the manager open while you save and close the game. You can cancel before the game closes.

Every update replaces the PlayLink plugin and self-updates both `Mods\PlayLink\PlayLink-Manager.exe` and the permanent `PlayLink-Manager.exe` you ran (even if you moved or renamed it), cleaning up its old binary automatically on next launch. If a future People Playground update changes the game build, clicking **Update** automatically self-updates and relaunches the manager for the new build first. The manager checks the GitHub asset size, SHA-256 digest and assembly version. It keeps one previous plugin version. Choose **Restore previous** with the game closed to switch back. Both players should run the same version.

The manager is unsigned. It runs only when opened and needs GitHub access for new releases. You can still use the bundled plugin offline with a compatible loader already installed or cached. **Remove mod** removes PlayLink and the loader files, leaving the manager, backup, settings and logs. Older separate game copies and shortcuts are unused.

## Invite a friend

1. Both players need People Playground **1.28.81**, Steam build **27681857**, their own Steam accounts, and the same PlayLink version.
2. Start People Playground from Steam on both PCs — stay right in the **Main Menu** (no need to pick a map beforehand!).
3. On the host PC, click **PlayLink Co-op • F4** in the top-right corner of the Main Menu (or press **F4**) and click **Host Co-op Lobby**. Use **Invite Steam Friend** or **Steam Overlay**. Up to 11 friends can join the same lobby.
4. Guests accept in Steam (or click **Accept Steam Invite** in the PlayLink panel). While waiting in the Main Menu, guests can freely open Settings, Controls, Mods, etc., and see everyone's cursors moving around. The host picks the map — all guests automatically load into the exact same map!
5. You can also switch maps anytime during a session (or host/join directly from inside a map) — the lobby stays connected across map loads and guests automatically follow the host. Late joiners sync the full live world automatically without interrupting players already in the map. Steam sessions use **SteamNetworkingSockets** with Steam Datagram Relay (SDR) so friends connect without a VPN or port forwarding. A private lobby ID alone may be insufficient without an invite.

If joining fails, verify the game version, PlayLink version and Steam login. For local networks, **Switch to LAN** on all machines from the Main Menu and share the host's clipboard invite privately. LAN uses unencrypted TCP on port 28172.

## Cursor players

You play as the cursor. Your local cursor stays unchanged. Every connected player gets a distinct cursor color with their Steam name (LAN uses role labels) in **both the Main Menu and in-game**. Click rings, tool labels and edge arrows show what each player is doing, even when your cameras differ. F4 reopens the lobby panel. All players should use matching versions.

Cursor updates run independently of the world stream (up to 120 Hz on LAN, 65 Hz on Steam, falling back to 30 Hz when congested), up to 133 Hz while actively dragging. On Steam (`SteamNetworkingSockets`), button transitions use reliable no-nagle messages and motion uses unreliable no-delay samples. Every sample includes the current grab target. A release, loss of focus or 850 ms without fresh input releases the object. Stale samples cannot override newer intent. The grab point travels with every sample, so an outage cannot shift what you are holding. The guest rebuilds lost replicas from the local catalog.

Physics snapshots use unreliable sequenced ACK-delta frames (`StateU` / `StateAck`) over `SteamNetworkingSockets` (no `NoDelay` drops), automatically upgrading keyframes, wire changes, stalled ACKs, and `> 12 KB` bursts to reliable `State` with backpressure. In Pause mode, dragging previews instantly at 0 ms locally. In heavy scenes (`> 120` physics bodies), PlayLink scales wire resend intervals and filters resting-body micro-jitter (while keeping actively dragged items at full precision and running exact reconciliation every `0.5 s`).

The guest shows the world as late as the network makes it and no later. Between snapshots, and when one is late or lost, it predicts up to 100 ms of movement from each body's speed, stops predicted objects at the map's floors and walls, and blends wrong predictions away within a fraction of a second. Fast objects can therefore overlap briefly before a collision shows, most of all when the host's frame rate is low.

**Instant dragging.** What a guest drags follows the guest's own mouse at once. The guest repeats the pull of every mouse sample the host has not used yet, in a small private physics scene with the held object, everything joined to it, the map and frozen objects nearby. The host stays in charge, and small differences are blended away. Pushing other loose objects, cut wires and other players' actions still show after the network delay. The gentle drag tool, groups of more than 64 joined bodies and groups that would cost too much time per frame follow the host as before. Clicks that arrive together are queued and run in order.

## Play

Both players use their usual input bindings. The host simulates physics and holds the authoritative save. Guest actions can change or clear the host's whole scene.

- Drag with the standard tool using People Playground's native drag joint and gun recoil. Pause to move a multi-selection together. Dragging empty space selects a group. Use the normal rotate, fast and grid snap bindings while holding a body.
- Spawn items and saved builds with Q/E. Activate, hold to fire, delete, flip, copy, paste and undo with the game's bindings. Undo acts on shared history.
- Right-click to freeze, ignite, toggle weightlessness, change collision, delete wires, or use dynamic context options (such as making humans walk or sit). Both players can resize, arrange layers, edit weather, pause, use slow motion and clear the chamber, living things or debris.
- Select a supported wire tool in the toolbar or cycle with B. Drag to connect. Delete cuts the closest wire in wire or drag mode. Backspace switches to drag.
- **Host permissions & chat.** In the F4 panel, the host can toggle global or per-player guest permissions live (`Spawn`, `Contraptions`, `Pause`, `Slow Mo`, `Clear Map`, `Delete / Undo`, `Explosives`, `Environment`, `Wires`, `Vehicles`, `Context Menu`, `Powers`), mute players in chat, or kick players. Denied actions send a targeted notice only to the requesting guest. Press `Enter` to open in-game chat.
- **Workshop mods.** The active mod list syncs between host and guests so everyone can compare matching/missing mods in the F4 **Mods** tab. Modded items (including items with custom `InstantiateOverride`) work when players share the mod.

**Contraptions.** The host can paste a vanilla build and the guest receives its supported objects and wire geometry. Guests can select their own saved build and press Q or E. The host can leave their selection alone. PlayLink uses the host's local copy when the file matches. Otherwise it rebuilds supported vanilla parts, poses, frozen bodies, pins, wires, and component settings through People Playground's native converter from a strict, Deflate-compressed description. Mod components and unsupported types are skipped. No raw save files cross the network. Workshop downloads must finish before selecting them.

**Weapons.** The host runs gunfire, hit detection, recoil and damage. Guests receive shot events, muzzle flash, shell casings, sound and distant-sound cues, real bullet tracers, projectile sprite positions, limb bleeding/circulation state, decals, gore, and wound updates. Wire logic and joints run on the host. The guest attaches wire ends to the bodies it is drawing. Broken bones, wounds, healing and fire are decided only by the host.

**Menus and effects.** Esc opens your own menu while the session keeps running. Pause and slow motion affect both players. PlayLink shares weather and floodlight settings and relays sound effects, destructible debris, explosion, blood, gore, impact, decal and lightning cues. Shots and impacts follow the guest's delayed playback. Local graphics and gore settings still apply.

## Scope and testing

- This release targets ordinary unlocked vanilla items. Modded content, custom tools, arbitrary machine state, specialty weapons and exact particles, blood, lighting and audio are outside the verified set. Replicas may differ visually. Save on the host.
- Limits are 1024 tracked objects, 2048 visible wires, 128 live launcher projectiles and 500 KiB per frame. Complex builds can reach the frame limit first. If a session loses sync, reconnect from an empty map.
- Tested with two local game processes: spawning, dragging, deletion, gunfire and impacts, ten wire types, cutting and flipped contraption pastes. Live two-account Steam SDR sessions have also been tested and feel responsive on normal scenes.
- `NetworkLab` repeats those sessions with simulated round trips of about 80, 180 and 300 ms, jitter, 2 to 12% packet loss and 670 ms outages. It then pauses the host and compares every body, limb, wound, flame, wire and shot count on both sides.
- Because physics remain host-authoritative inside Unity's Box2D engine, very large scenes with many active physics bodies can still feel delayed for clients (not the host). **Tip:** on huge contraptions, lowering **Physics Iterations** in the host's settings (e.g., `32 -> 16`) noticeably improves host tick rate and client smoothness.
- Play with trusted friends. Unless restricted by host permissions, guests can remove objects and change your scene. Back up important contraptions. A Steam lobby is private and supports up to 12 members.

## Installation details

Setup checks the game assembly and downloads the pinned [BepInEx 5.4.23.2 x64 release](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2) or uses an existing verified archive. PlayLink and loader libraries live in `Mods\PlayLink`. Unity Doorstop uses `winhttp.dll` and `doorstop_config.ini` next to the executable. Setup refuses to overwrite a conflicting loader. It creates no shortcuts or additional game installation. Generated configuration and logs may remain after removal.

## Build and test

Install a .NET SDK. The plugin builds against the local game and BepInEx assemblies. Provide the unpacked loader root containing BepInEx/core, or omit -Loader after installing PlayLink.

```powershell
.\Build.ps1 -Game 'D:\SteamLibrary\steamapps\common\People Playground' -Loader 'D:\BepInEx-x64'
dotnet run --project Tests/Transport.csproj
.\Package.ps1   # manager, setup alias, update DLL and ZIP in Release
.\NetworkLab\Run.ps1
```

The network lab starts ten hidden copies of the game for up to two minutes, needs about 8 GB of free memory, and keeps their logs in a temporary folder of about 5 GB, which you can delete afterwards. Install PlayLink first.

For a release, match the plugin, assembly and manager versions, then publish the generated `PlayLink-27681857.dll` with the manager, setup alias and ZIP under a stable `vMAJOR.MINOR.PATCH` tag. Older managers use the build-specific DLL for in-place updates.

The test project targets .NET 10 and uses a simulated Steam API. It checks version negotiation, lobby membership, map-sync/keepalive opcodes, frame backpressure and disconnects. Game and loader binaries are excluded from this repository. This project is independent of Studio Minus and Valve.
