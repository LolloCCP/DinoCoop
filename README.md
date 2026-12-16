# DINO Co-op

Unofficial 2-player co-op mod for **Diplomacy is Not an Option**. One player hosts, a friend connects
through a Steam invite, and both control **the same faction** in the host's game.

> Experimental. Not affiliated with or endorsed by Door 407. Back up your saves.
>
> Only join people you trust: the host's save is loaded on your PC, and the game's save format can carry harmful code.

## Install (both players)

1. Install [BepInEx 5](https://github.com/BepInEx/BepInEx/releases) (x64, 5.4.23 or newer) into the game
   folder, next to `Diplomacy is Not an Option.exe`. You can find the folder from Steam:
   right-click the game → *Manage* → *Browse local files*.
2. Copy `DinoCoop.dll` into `BepInEx\plugins\DinoCoop\`.
3. Start the game. Press **F8**: the co-op window should appear.

Both players need the **same game version and the same mod version** (shown in the F8 window).

To uninstall, delete `winhttp.dll` from the game folder.

## Play

**Host**
1. Start or load any mission.
2. Press **F8**, click **Host co-op**, then **Invite friend**.
3. When your friend has joined, click **Start co-op with my current game**.

**Friend**
1. Accept the Steam invite. That's all: you can wait in the main menu.

The host's game is saved, sent to the friend, and loaded on both PCs (a short loading screen for both).
From then on, every order either player gives runs on both PCs.

### Things to know
- One shared army, but each player has their own selection, building placement, camera and menus.
- Opening a menu no longer pauses. Only the host can pause or change the game speed; it affects both players. Quick-load is disabled.
- If either PC lags, both slow down; if it stays too slow for 15 s, the game drops from 60 to 30 ticks per second. If the partner disconnects for 30 s, co-op stops.
- Each start overwrites a save slot called `DinoCoop` on both PCs.
- A yellow **DESYNC** banner means the two games stopped matching. The host clicks
  **Resync partner to my game** to fix it. Please report the tick number with both
  `BepInEx\LogOutput.log` files.

## How it works

Deterministic lockstep, the usual approach for RTS games. Only player commands go over the network
(Steam P2P, relayed, with no port forwarding), never unit positions. Each PC runs the full simulation:

- `UIInputHandler` is the game's single funnel from input to commands. The mod splits its output into
  local commands (camera, panels) and shared commands, sends the shared ones, and runs them on both PCs
  a tenth of a second later.
- The game runs at a fixed timestep (60 ticks per second; 20 or 30 can be chosen before starting).
- `UnityEngine.Random` is reseeded every tick, and real-time timers in the simulation use the tick.
- Systems that read the mouse directly get the issuing player's input snapshot. Box selection uses the
  issuing player's camera.
- Units get stable ids so a target means the same unit on both PCs.
- Units are visited in the same order on both PCs. Whatever only one player sees (hover highlights, health bars, work
  sounds, panels) never changes the units in memory or takes their entity numbers.
- The PC that is ahead runs 5% slower until both are level.
- Every second the two PCs compare a hash of all units' positions and health to detect desyncs.

## Build

Requires the .NET SDK and the game installed (it references the game's DLLs; none are included here).

```
dotnet build -c Release -p:GameDir="<path to the game folder>"
```

## Self-test (one PC)

Create `BepInEx\config\dinocoop-selftest.txt` containing `save=<save name>`, `ticks=900` and `label=A`, then start
the game. It loads the save, runs lockstep against a scripted partner, writes `BepInEx\dinocoop-selftest-A.log`, and
quits (the file is then deleted). Run it again with `label=B`: identical hashes in both logs mean the simulation is
deterministic. `me=0` in one run and `me=1` with `noise=1` in the other compare what the host and a partner who keeps
looking around would get; all options are listed at the top of `SelfTest.cs`.

Without `GameDir`, the default Steam path is used. The build copies the DLL into `BepInEx\plugins\DinoCoop\`.
