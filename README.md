# SGPrefabLoader

A MelonLoader mod for **Sledding Game** that spawns custom "prefabs" — groups of networked buildables
(rails, speed boosts, etc.) described in JSON — automatically when the **host starts a lobby**.

Drop a `.json` file in the watch directory, host a lobby, and the objects appear in the world, network-spawned
and placed exactly like hand-built objects.

## Install

1. Requires [MelonLoader](https://melonwiki.xyz/) (this game uses v0.7.3, IL2CPP) already installed.
2. Copy `SGPrefabLoader.dll` into `<Sledding Game>/Mods/`.
3. Prefab JSON files go in `<Sledding Game>/UserData/SGPrefabLoader/` (the mod creates this folder on first run
   and logs the exact path).

Building from source (`dotnet build -c Release`) auto-deploys both the DLL and any JSON in `prefabs/` to the game
(paths are in `Directory.Build.props`).

## Hierarchy

Everything the mod loads lives under one persistent, searchable root GameObject named **`SGPrefabLoader`**.
Each prefab gets its **own** parent (a child of the root), so prefabs can be moved/exported independently:

```
SGPrefabLoader            <- search for this to find everything the mod loaded
├── SnailCentrifuge       <- one prefab; its own movable handle
│   ├── Rail(Clone) ...
│   └── Speed Boost ...
└── <NextPrefab>
    └── ...
```

## How it works (load)

- The mod watches `NetworkManager.IsServerStarted`. On the rising edge (you open a lobby as host) it waits until
  the gameplay scene is ready (a `PlayerControl` exists and the FishNet spawnable-prefab table is available),
  then reads every `*.json` in the load directory.
- For each child it looks up the prefab by **FishNet prefab id** (`NetworkManager.SpawnablePrefabs.GetObject`),
  `Instantiate`s it, `ServerManager.Spawn`s it, and calls `BuildableObject.Server_Place(pos, rot, connId)` so the
  object is registered/placed (no "unplaced" blue-preview state).
- Each file becomes a child-group `GameObject` (named after the JSON `name`) under the `SGPrefabLoader` root.
- It spawns once per lobby session and re-arms when the server stops, so re-hosting respawns everything.

## Export (round-trip)

Press the **export hotkey** (default `F6`) in-game to snapshot **every built object in the world that is *not* part
of the prefab system** — i.e. every `BuildableObject` that isn't under the `SGPrefabLoader` root (so the things you
placed by hand, not the prefabs the mod loaded). They're written as a single `ServerExport_<timestamp>.json` (one
group, centered on the objects' centroid so it reloads as one movable prefab) in
`<Sledding Game>/UserData/SGPrefabLoader/exports/`.

The format is identical to the load format, so the workflow is: build a course by hand → press `F6` → copy the
`ServerExport_*.json` into the load directory (rename if you like) → it spawns on the next host.

The hotkey is configurable in `<Sledding Game>/UserData/MelonPreferences.cfg`:

```ini
[SGPrefabLoader]
ExportHotkey = "F6"   # any UnityEngine.KeyCode name
```

Export reads each buildable's live `PrefabId` and its local transform under the group parent — the exact inverse
of loading.

## JSON format

```jsonc
{
  "name": "SnailCentrifuge",                 // root GameObject name
  "parent": {                                // where the whole group sits in the world
    "position":      { "x": 171, "y": 30, "z": 61 },
    "rotationEuler": { "x": 0,   "y": 45, "z": 0  },
    "scale":         { "x": 1,   "y": 1,  "z": 1  }
  },
  "children": [
    {
      "prefabName": "Rail",                  // informational only
      "prefabId": 35,                        // REQUIRED — FishNet spawnable prefab id
      "collectionId": 0,                     // default collection (0)
      "localPosition":      { "x": -11.75, "y": 0.32, "z": 9.53 },  // relative to parent
      "localRotationEuler": { "x": 0, "y": 45, "z": 0 },
      "localScale":         { "x": 1, "y": 1, "z": 1 }
    }
    // ... more children
  ]
}
```

Known prefab ids (collection 0): **Rail = 35**, **Speed Boost (strong) = 100**. Other buildables can be discovered
via the RuntimeAPI (`NetworkObject.PrefabId`).

`SnailCentrifuge.json` (the spiral centrifuge loop) is included as a working example.

## Notes / limitations

- Only the default prefab collection (`collectionId: 0`) is supported.
- The `SGPrefabLoader` root and per-prefab parents are plain (non-networked) GameObjects, so in multiplayer remote
  clients see the individual buildables at the correct world positions but not the parent hierarchy.
- Export captures every `BuildableObject` in the scene **except** those under the `SGPrefabLoader` root (the
  prefab-system objects). Only buildables with a `NetworkObject` (a spawnable prefab id) are exported, since that
  id is what the loader needs to respawn them.
