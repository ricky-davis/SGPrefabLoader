using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using MelonLoader;
using MelonLoader.Utils;
using UnityEngine;
using Il2Cpp;                     // PlayerControl, BuildableObject (Assembly-CSharp global types)
using Il2CppFishNet.Managing;     // NetworkManager
using Il2CppFishNet.Object;       // NetworkObject

[assembly: MelonInfo(typeof(SGPrefabLoader.SGPrefabLoaderMod), "SGPrefabLoader", "1.0.0", "dubshelix")]
[assembly: MelonColor]

namespace SGPrefabLoader
{
    /// <summary>
    /// Loads JSON "prefab" definitions and spawns them as networked buildables when the host starts a lobby,
    /// and exports the current loaded prefabs back to JSON on a hotkey.
    ///
    /// Hierarchy: every loaded prefab lives under one persistent, searchable root GameObject named
    /// "SGPrefabLoader". Each prefab gets its OWN parent (a child of the root) so it can be moved/exported
    /// independently:
    ///     SGPrefabLoader            (search for this to find everything loaded)
    ///       ├─ SnailCentrifuge      (one prefab; its own movable handle)
    ///       │    ├─ Rail(Clone) ...
    ///       │    └─ Speed Boost ...
    ///       └─ ...
    ///
    /// Load: drop *.json in &lt;Game&gt;/UserData/SGPrefabLoader/. On the rising edge of NetworkManager.IsServerStarted
    /// (host opening a lobby), once the gameplay scene is ready, each file's children are instantiated from the
    /// registered spawnable prefabs (by FishNet prefab id), network-spawned, and placed via Server_Place.
    ///
    /// Export: press the export hotkey (default F6, configurable in UserData/MelonPreferences.cfg under
    /// [SGPrefabLoader]) to snapshot every BuildableObject in the world that is NOT part of the prefab system
    /// (i.e. not under the SGPrefabLoader root) into a single ServerExport_*.json in
    /// &lt;Game&gt;/UserData/SGPrefabLoader/exports/. Same schema as load, so you can build by hand in-game and
    /// round-trip it: copy the export into the load directory and it spawns on the next host.
    ///
    /// Schema (see SnailCentrifuge.json):
    /// {
    ///   "name": "MyThing",
    ///   "parent":   { "position": {x,y,z}, "rotationEuler": {x,y,z}, "scale": {x,y,z} },
    ///   "children": [ { "prefabId": 35, "collectionId": 0,
    ///                   "localPosition": {x,y,z}, "localRotationEuler": {x,y,z}, "localScale": {x,y,z} }, ... ]
    /// }
    /// </summary>
    public class SGPrefabLoaderMod : MelonMod
    {
        // ---- JSON model (System.Text.Json, fields included) ----
        private class Vec  { public float x; public float y; public float z; }
        private class ParentDef { public Vec position; public Vec rotationEuler; public Vec scale; }
        private class ChildDef
        {
            public string name;
            public string prefabName;
            public int prefabId;
            public int collectionId;
            public Vec localPosition;
            public Vec localRotationEuler;
            public Vec localScale;
        }
        private class PrefabDef { public string name; public ParentDef parent; public List<ChildDef> children; }

        private static readonly JsonSerializerOptions ReadOpts =
            new JsonSerializerOptions { IncludeFields = true, PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        private static readonly JsonSerializerOptions WriteOpts =
            new JsonSerializerOptions { IncludeFields = true, WriteIndented = true };

        private const string RootName         = "SGPrefabLoader";  // unique, searchable container object
        private const float  ReadyDelaySeconds = 1.0f;             // wait after scene is ready before spawning
        private const int    HostConnectionId  = 32767;            // clientHost connection fallback

        private string _loadDir;
        private string _exportDir;
        private KeyCode _exportKey = KeyCode.F6;

        private NetworkManager _nm;
        private GameObject _root;
        private bool _prevServerStarted;
        private bool _spawnedThisSession;
        private float _readyTimer;

        public override void OnInitializeMelon()
        {
            _loadDir   = Path.Combine(MelonEnvironment.UserDataDirectory, "SGPrefabLoader");
            _exportDir = Path.Combine(_loadDir, "exports");
            try { Directory.CreateDirectory(_loadDir); Directory.CreateDirectory(_exportDir); }
            catch (Exception e) { MelonLogger.Warning($"[SGPrefabLoader] could not create dirs: {e.Message}"); }

            try
            {
                var cat = MelonPreferences.CreateCategory("SGPrefabLoader");
                var entry = cat.CreateEntry("ExportHotkey", "F6", description: "Key that exports loaded prefab groups to UserData/SGPrefabLoader/exports/");
                if (!Enum.TryParse<KeyCode>(entry.Value, true, out _exportKey)) _exportKey = KeyCode.F6;
            }
            catch (Exception e) { MelonLogger.Warning($"[SGPrefabLoader] prefs failed, using F6: {e.Message}"); }

            MelonLogger.Msg($"[SGPrefabLoader] Load dir: {_loadDir}");
            MelonLogger.Msg($"[SGPrefabLoader] Export dir: {_exportDir} (hotkey: {_exportKey})");
        }

        public override void OnUpdate()
        {
            if (Input.GetKeyDown(_exportKey))
            {
                try { ExportAll(); }
                catch (Exception e) { MelonLogger.Error($"[SGPrefabLoader] export failed: {e}"); }
            }

            if (_nm == null) _nm = UnityEngine.Object.FindObjectOfType<NetworkManager>();
            bool started = _nm != null && _nm.IsServerStarted;

            if (started && !_prevServerStarted)
            {
                _spawnedThisSession = false;
                _readyTimer = 0f;
                _root = null;   // previous root belonged to the prior session/scene
                MelonLogger.Msg("[SGPrefabLoader] Lobby/server started — will load prefabs once the scene is ready.");
            }
            if (!started && _prevServerStarted)
                _spawnedThisSession = false;   // re-arm for the next lobby
            _prevServerStarted = started;

            if (!started || _spawnedThisSession) return;

            // Readiness: a PlayerControl exists (gameplay scene loaded) and the spawnable prefab table is available.
            bool ready = _nm.SpawnablePrefabs != null && UnityEngine.Object.FindObjectOfType<PlayerControl>() != null;
            if (!ready) { _readyTimer = 0f; return; }

            _readyTimer += Time.unscaledDeltaTime;
            if (_readyTimer < ReadyDelaySeconds) return;

            _spawnedThisSession = true;
            try { LoadAll(); }
            catch (Exception e) { MelonLogger.Error($"[SGPrefabLoader] load failed: {e}"); }
        }

        private GameObject GetOrCreateRoot()
        {
            if (_root != null) return _root;
            _root = GameObject.Find(RootName);
            if (_root == null) _root = new GameObject(RootName);
            return _root;
        }

        // ---------- Load ----------

        private void LoadAll()
        {
            string[] files;
            try { files = Directory.GetFiles(_loadDir, "*.json"); }
            catch (Exception e) { MelonLogger.Warning($"[SGPrefabLoader] cannot read {_loadDir}: {e.Message}"); return; }

            if (files.Length == 0) { MelonLogger.Msg("[SGPrefabLoader] No prefab JSON files to load."); return; }

            int connId = HostConnectionId;
            try { if (_nm.ClientManager != null && _nm.ClientManager.Connection != null) connId = _nm.ClientManager.Connection.ClientId; }
            catch { /* keep fallback */ }

            var root = GetOrCreateRoot();
            MelonLogger.Msg($"[SGPrefabLoader] Loading {files.Length} prefab file(s) under '{RootName}'...");
            foreach (var f in files)
            {
                try { SpawnFile(f, connId, root); }
                catch (Exception e) { MelonLogger.Warning($"[SGPrefabLoader] {Path.GetFileName(f)}: {e.GetType().Name}: {e.Message}"); }
            }
        }

        private void SpawnFile(string path, int connId, GameObject root)
        {
            string fileName = Path.GetFileName(path);
            PrefabDef def = JsonSerializer.Deserialize<PrefabDef>(File.ReadAllText(path), ReadOpts);
            if (def == null || def.children == null || def.children.Count == 0)
            {
                MelonLogger.Warning($"[SGPrefabLoader] {fileName}: no children, skipping.");
                return;
            }

            // Per-prefab parent (a child of the shared root) so this prefab can be moved/exported on its own.
            var group = new GameObject(string.IsNullOrEmpty(def.name) ? Path.GetFileNameWithoutExtension(path) : def.name);
            group.transform.SetParent(root.transform, false);
            if (def.parent != null)
            {
                group.transform.position    = V(def.parent.position);
                group.transform.eulerAngles = V(def.parent.rotationEuler);
                group.transform.localScale  = def.parent.scale != null ? V(def.parent.scale) : Vector3.one;
            }

            var serverManager = _nm.ServerManager;
            int ok = 0;
            foreach (var c in def.children)
            {
                if (c.collectionId != 0)
                    MelonLogger.Warning($"[SGPrefabLoader] {fileName}: child prefabId {c.prefabId} has collectionId {c.collectionId}; only the default collection (0) is supported, trying anyway.");

                NetworkObject prefab = _nm.SpawnablePrefabs.GetObject(true, c.prefabId);
                if (prefab == null) { MelonLogger.Warning($"[SGPrefabLoader] {fileName}: prefabId {c.prefabId} ('{c.prefabName}') not found in spawnable prefabs."); continue; }

                // World transform = group * local.
                Vector3 worldPos = group.transform.TransformPoint(V(c.localPosition));
                Quaternion worldRot = group.transform.rotation * Quaternion.Euler(V(c.localRotationEuler));

                var go = UnityEngine.Object.Instantiate(prefab.gameObject, worldPos, worldRot).Cast<GameObject>();
                if (c.localScale != null) go.transform.localScale = V(c.localScale);

                var nob = go.GetComponent<NetworkObject>();
                serverManager.Spawn(nob, null, default(UnityEngine.SceneManagement.Scene));

                var bo = go.GetComponent<BuildableObject>();
                if (bo != null) bo.Server_Place(worldPos, worldRot, connId);

                // Loaded prefabs are indestructible.
                var health = go.GetComponent<Health>();
                if (health != null) health.isInvincible = true;

                try { go.transform.SetParent(group.transform, true); } catch { /* host-local grouping only */ }
                ok++;
            }
            MelonLogger.Msg($"[SGPrefabLoader] {fileName}: spawned {ok}/{def.children.Count} buildables for '{group.name}'.");
        }

        // ---------- Export ----------

        // Snapshot every BuildableObject currently in the world EXCEPT those the mod loaded (under the
        // SGPrefabLoader root) into a single JSON group, centered on their centroid so it reloads as one
        // movable prefab.
        private void ExportAll()
        {
            var rootGo = GameObject.Find(RootName);
            Transform rootT = rootGo != null ? rootGo.transform : null;

            var all = UnityEngine.Object.FindObjectsOfType<BuildableObject>();
            var captured = new List<Transform>();
            foreach (var b in all)
            {
                if (b == null) continue;
                var t = b.transform;
                if (rootT != null && IsDescendantOf(t, rootT)) continue;   // skip mod-loaded prefabs
                if (t.GetComponent<NetworkObject>() == null) continue;     // need a prefab id to respawn
                captured.Add(t);
            }

            if (captured.Count == 0)
            {
                MelonLogger.Msg("[SGPrefabLoader] No built objects to export (outside the prefab system).");
                return;
            }

            // Group origin = centroid of all captured objects (parent rotation/scale left at identity/one,
            // so child local rotation/scale equal world rotation/scale and the load round-trips exactly).
            Vector3 centroid = Vector3.zero;
            foreach (var t in captured) centroid += t.position;
            centroid /= captured.Count;

            var def = new PrefabDef
            {
                name = "ServerExport",
                parent = new ParentDef { position = Vof(centroid), rotationEuler = Vof(Vector3.zero), scale = Vof(Vector3.one) },
                children = new List<ChildDef>()
            };

            foreach (var t in captured)
            {
                var nob = t.GetComponent<NetworkObject>();
                string prefabName = null;
                try { var pf = _nm != null && _nm.SpawnablePrefabs != null ? _nm.SpawnablePrefabs.GetObject(true, nob.PrefabId) : null; if (pf != null) prefabName = pf.gameObject.name; }
                catch { }

                def.children.Add(new ChildDef
                {
                    name = t.name,
                    prefabName = prefabName,
                    prefabId = nob.PrefabId,
                    collectionId = nob.SpawnableCollectionId,
                    localPosition = Vof(t.position - centroid),   // parent is unrotated/unscaled at centroid
                    localRotationEuler = Vof(t.eulerAngles),
                    localScale = Vof(t.lossyScale)
                });
            }

            try { Directory.CreateDirectory(_exportDir); } catch { }
            string file = Path.Combine(_exportDir, $"ServerExport_{DateTime.Now:yyyyMMdd_HHmmss}.json");
            try
            {
                File.WriteAllText(file, JsonSerializer.Serialize(def, WriteOpts));
                MelonLogger.Msg($"[SGPrefabLoader] Exported {def.children.Count} built object(s) (excluding prefab-system objects) -> {file}");
            }
            catch (Exception e) { MelonLogger.Warning($"[SGPrefabLoader] export failed: {e.Message}"); }
        }

        private static bool IsDescendantOf(Transform t, Transform ancestor)
        {
            for (var p = t; p != null; p = p.parent)
                if (p == ancestor) return true;
            return false;
        }

        // ---------- helpers ----------

        private static Vector3 V(Vec v) => v == null ? Vector3.zero : new Vector3(v.x, v.y, v.z);
        private static Vec Vof(Vector3 v) => new Vec { x = v.x, y = v.y, z = v.z };
    }
}
