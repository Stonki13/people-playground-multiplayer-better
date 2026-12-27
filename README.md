# People Playground Multiplayer Better

**PlayLink 2.3** is an unofficial two-player co-op mod for People Playground on Windows x64. One player runs the physics simulation. The other can drag objects, fire weapons, build connections and spawn items in the same scene.

**[Download the installer](https://github.com/Stonki13/people-playground-multiplayer-better/releases/latest/download/PlayLink-Setup.exe)** · [ZIP version](https://github.com/Stonki13/people-playground-multiplayer-better/releases/latest/download/PlayLink-2.3.zip) · [Report a problem](https://github.com/Stonki13/people-playground-multiplayer-better/issues)

## Install

1. Install People Playground from Steam and start it once.
2. Run **PlayLink-Setup.exe** and click **Install**, then **Play**. Your friend does the same.

Later, start it from the **PlayLink** shortcut on your desktop or in the Start menu, with Steam running. To update, run the new installer. To remove it, use Windows Settings > Apps.

The installer is not code-signed, so Windows may show "Windows protected your PC". If you downloaded it from this page, choose **More info**, then **Run anyway**. The full source is in this repository if you would rather build it yourself.

## Invite a friend

1. Both players need People Playground **1.28.81**, Steam build **27681857**, their own Steam accounts, and the same PlayLink version.
2. Keep Steam running and start **PlayLink** on each PC. With the ZIP version, extract it and double-click **Play Multiplayer.cmd** instead. The automatic GitHub source archives require compilation.
3. Both players open the same map. Start with **Default** and leave the guest map empty.
4. Press **F4** and choose **Host private Steam lobby**. Use **Invite from friends list** or **Steam overlay**. The guest should already have PlayLink open before accepting the invite.
5. The guest accepts in Steam or clicks **Join Steam invite** in PlayLink. Wait for **Steam connected** before spawning. Steam P2P allows relay fallback without a VPN. A private lobby ID alone may be insufficient without an invite.

If joining fails, verify the map, game version and Steam login. Disconnect before switching maps. For two players on a trusted local network, **Switch to LAN** on both machines and share the host's clipboard invite privately. LAN uses unencrypted TCP on port 28172.

## Cursor players

You play as the cursor. The host is mint and the guest is amber. Steam sessions show the other player's Steam name. LAN uses role labels. Click rings, tool labels and edge arrows show what your partner is doing, even when your cameras differ. F4 reopens the lobby panel. Both players need 2.3 because the network protocol changed.

Cursor updates run independently of the 30 Hz world stream, up to 60 Hz. On Steam, button transitions use reliable messages and motion uses sequenced, disposable samples. Every sample includes the current grab target. A release, loss of focus or 450 ms without fresh input releases the object. Stale samples cannot override newer intent. The grab point travels with every sample, so an outage cannot shift what you are holding. The guest rebuilds lost replicas from the local catalog.

The guest shows the world slightly late, by 45 to 250 ms beyond the network delay, depending on how unevenly packets arrive. That buffer keeps motion continuous on a poor connection. After a stall the guest plays the missed motion back quickly instead of teleporting. Clicks that arrive together are queued and run in order.

## Play

The host uses the game's own controls, manages pause and saves the authoritative world. The guest uses these controls.

| Input | Guest action |
| --- | --- |
| Q / E | Spawn a catalog item or saved contraption in either direction |
| Left drag | Move a body near its center |
| F / hold F | Activate or fire, including repeated fire for automatic weapons |
| Delete | Remove the targeted object or cut the nearest wire in wire mode |
| B | Cycle cable, rigid, fixed, activation, power, spring, blue, red, blood and copper |
| Left drag in wire mode | Connect two bodies. Some tools also support world anchors |
| Backspace | Return to drag mode |
| F4 | Show or hide PlayLink |

**Contraptions.** The host can paste a vanilla build and the guest receives its supported objects and wire geometry. Guests can select their own saved build and press Q or E. The host can leave their selection alone. PlayLink uses the host's local copy when the file matches. Otherwise it rebuilds supported vanilla parts, poses, frozen bodies and connections from a limited description. Custom settings, mod components and unsupported joints may differ or be skipped. No save files cross the network. A previously saved local build may need to be copied into the isolated game's Contraptions folder. Workshop downloads must finish before selecting them.

**Weapons.** The host runs gunfire, hit detection, recoil and damage. Guests receive shot events, muzzle and sound cues, impact lines, projectile sprite positions, limb state and wound updates. Wire logic and joints run on the host. The guest attaches wire ends to the bodies it is drawing. Broken bones, wounds, healing and fire are decided only by the host.

**Menus and effects.** Esc opens your own menu while the session keeps running. The host controls pause and slow motion. PlayLink shares weather and floodlight settings and relays explosion, blood impact and lightning cues. Shots and impacts follow the guest's delayed playback. Local graphics and gore settings still apply.

## Scope and testing

- This release targets ordinary unlocked vanilla items. Modded content, custom tools, arbitrary machine state, specialty weapons and exact particles, blood, lighting and audio are outside the verified set. Replicas may differ visually. Save on the host.
- Limits are 256 tracked roots, 512 visible wires, 128 live launcher projectiles and 256 KiB per frame. Complex builds can reach the frame limit first. If a session loses sync, reconnect from an empty map.
- Tested with two local game processes: spawning, dragging, deletion, gunfire and impacts, ten wire types, cutting and flipped contraption pastes. The Steam login and private lobby were tested live.
- `NetworkLab` repeats those sessions with simulated round trips of about 80, 180 and 300 ms, jitter, 2 to 12% packet loss and 670 ms outages. It then pauses the host and compares every body, limb, wound, flame, wire and shot count on both sides.
- A two-account internet session remains unverified. The lab and the in-memory transport tests do not exercise Valve's network.
- Play with trusted friends. They can remove objects and change your scene. Back up important contraptions. A Steam lobby is private and limited to two members.

## Installation details

Installing, or the first launch of the ZIP version, prepares an independent game folder at `%LOCALAPPDATA%\PlayLinkPPG\27681857` using your installed Steam files and the [BepInEx 5.4.23.2 x64 release](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.2). The launcher checks the game assembly and loader archive hashes. Allow about 500 MB. Game settings and Steam data can still be shared. Normal Steam launch remains available. Uninstalling through Windows moves your PlayLink contraptions, mods, stats and settings to a **PlayLink backup** folder in Documents first. With the ZIP version, close the game, back up your multiplayer saves and remove the PlayLinkPPG folder and extracted release.

## Build and test

Install a .NET SDK. The plugin builds against the local game and BepInEx assemblies. Provide the unpacked loader root containing BepInEx/core, or omit -Loader after preparing the game with the release launcher.

```powershell
.\Build.ps1 -Game 'D:\SteamLibrary\steamapps\common\People Playground' -Loader 'D:\BepInEx-x64'
.\Launch.ps1 -Game 'D:\SteamLibrary\steamapps\common\People Playground'
dotnet run --project Tests/Transport.csproj
.\Package.ps1   # installer and ZIP in the Release folder
.\NetworkLab\Run.ps1
```

The network lab starts four hidden copies of the game for about a minute and keeps their logs in a temporary folder of about 2 GB, which you can delete afterwards. Run `Launch.ps1 -PrepareOnly` first.

The test project targets .NET 10 and uses a simulated Steam API. It checks version and map negotiation, lobby membership, frame backpressure and disconnects. Game and loader binaries are excluded from this repository. This project is independent of Studio Minus and Valve.
