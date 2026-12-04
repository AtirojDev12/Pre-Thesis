using System.Collections.Generic;
using System.Text;
using Mirror;
using Unity.AI.Navigation;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 4 Dec 2026 (Mr.k). Tools > Pre-Thesis > One Step > Colliders On Big Objects (nothing to walk through)
///
/// Players and NPCs walked through big props that had no collider. Each run:
///   1. CLEAN-UP: an object with the same Mesh Collider twice (an earlier run) keeps only one.
///   2. Looks at whole OBJECTS, not single parts: a prefab in the scene (e.g. Memphis_Chair) or a plain
///      object with its child parts. If the whole object is big (0.3 m tall, 0.35 m wide) and stands
///      on the floor, EVERY visible part of it gets a Mesh Collider (its own shape). 4 Dec fix: before,
///      each small part (a chair leg, a table top) was checked alone and skipped.
///   3. An object that already has any solid collider anywhere in it is left alone (no doubles).
/// It lists everything in the Console and asks first. Undo works (Ctrl+Z).
///
/// Skipped on purpose: doors and anything you press E on (they move), the folding seat cushions,
/// glass / windows / posters / signs / decals, lights, ghosts, players, NPC walkers, anything with a
/// Rigidbody or an Animator, LOD copies, and things hanging from the ceiling.
/// Nothing to bake afterwards: the NPCs look around with rays while they walk.
/// </summary>
public static class BigObjectCollidersSetup
{
    private const string Title = "Colliders on big objects";
    private static readonly string[] SkipNames = { "door", "glass", "window", "poster", "sign", "decal", "_lod1", "_lod2", "_lod3" };
    private static readonly List<Transform> cushions = new List<Transform>();

    [MenuItem("Tools/Pre-Thesis/One Step/Colliders On Big Objects (nothing to walk through)", false, 140)]
    private static void Run()
    {
        if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog(Title, "Stop Play mode first.", "OK"); return; }
        Scene scene = SceneManager.GetActiveScene();
        Undo.SetCurrentGroupName(Title);
        int group = Undo.GetCurrentGroup();

        int doubles = RemoveDoubles(scene);
        DoorsIntoNavMesh(scene); // only matters if the NavMesh is ever baked again (harmless otherwise)
        Physics.SyncTransforms();

        cushions.Clear();
        foreach (CinemaSeat s in Object.FindObjectsByType<CinemaSeat>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (s.Cushion != null) cushions.Add(s.Cushion);

        // Group every usable renderer under its object (the nearest prefab in the scene it belongs to, e.g.
        // Memphis_Chair; a cup standing on a couch is its own object). Not a prefab part: the renderer alone.
        var groups = new Dictionary<GameObject, List<MeshRenderer>>(); // editor-only scratch data (never saved)
        foreach (MeshRenderer r in Object.FindObjectsByType<MeshRenderer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (r.gameObject.scene != scene || !Usable(r)) continue;
            GameObject root = PrefabUtility.GetNearestPrefabInstanceRoot(r.gameObject);
            if (root == null) root = r.gameObject;
            if (!groups.TryGetValue(root, out List<MeshRenderer> list)) groups[root] = list = new List<MeshRenderer>();
            list.Add(r);
        }

        var add = new List<MeshRenderer>();
        var names = new StringBuilder();
        foreach (KeyValuePair<GameObject, List<MeshRenderer>> g in groups)
        {
            if (!BigAndBare(g.Key, g.Value)) continue;
            int before = add.Count;
            foreach (MeshRenderer r in g.Value)
                if (r.GetComponent<Collider>() == null) add.Add(r);
            if (add.Count > before) names.AppendLine($"  {PathOf(g.Key.transform)}  ({add.Count - before} parts)");
        }

        if (add.Count == 0)
        {
            Undo.CollapseUndoOperations(group);
            EditorUtility.DisplayDialog(Title, "Every big object already has colliders." +
                (doubles > 0 ? $"\n\nRemoved {doubles} double Mesh Colliders. Save the scene (Ctrl+S)." : ""), "OK");
            return;
        }
        Debug.Log($"[BigObjectColliders] {add.Count} parts get a Mesh Collider:\n{names}");
        if (!EditorUtility.DisplayDialog(Title,
                (doubles > 0 ? $"Removed {doubles} double Mesh Colliders.\n\n" : "") +
                $"{add.Count} parts of big objects have no collider (the list is in the Console).\n\nAdd a Mesh Collider (its own shape) to each one?",
                "Add colliders", "Cancel"))
        {
            Undo.CollapseUndoOperations(group);
            return;
        }

        var selected = new List<Object>();
        foreach (MeshRenderer r in add)
        {
            MeshFilter filter = r.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null) continue;
            MeshCollider c = Undo.AddComponent<MeshCollider>(r.gameObject);
            c.sharedMesh = filter.sharedMesh;
            selected.Add(r.gameObject);
        }
        Undo.CollapseUndoOperations(group);
        EditorSceneManager.MarkSceneDirty(scene);
        Selection.objects = selected.ToArray();
        EditorUtility.DisplayDialog(Title,
            $"Added {selected.Count} Mesh Colliders (selected; Ctrl+Z undoes all).\n\nSave the scene (Ctrl+S). Nothing else to do.", "OK");
    }

    /// <summary>A part that may get a collider (not moving, not pressed, not a person, not glass...).</summary>
    private static bool Usable(MeshRenderer r)
    {
        if (!r.enabled) return false;
        MeshFilter filter = r.GetComponent<MeshFilter>();
        if (filter == null || filter.sharedMesh == null) return false;
        Transform t = r.transform;
        if (t.GetComponent<Light>() != null) return false;
        if (t.GetComponentInParent<Canvas>(true) != null || t.GetComponentInParent<Camera>(true) != null ||
            t.GetComponentInParent<Rigidbody>(true) != null || t.GetComponentInParent<Animator>(true) != null ||
            t.GetComponentInParent<NetworkIdentity>(true) != null || t.GetComponentInParent<IInteractable>(true) != null ||
            t.GetComponentInParent<ILocalInteractable>(true) != null || t.GetComponentInParent<PlayerHealth>(true) != null ||
            t.GetComponentInParent<MapWalker>(true) != null || t.GetComponentInParent<CinemaSeat>(true) != null ||
            t.GetComponentInParent<ParticleSystem>(true) != null) return false;
        foreach (Transform cushion in cushions) if (t.IsChildOf(cushion)) return false; // the folding seat moves
        for (Transform p = t; p != null; p = p.parent)
        {
            string n = p.name.ToLowerInvariant();
            foreach (string skip in SkipNames) if (n.Contains(skip)) return false;
        }
        return true;
    }

    /// <summary>The whole object is big, stands on the floor, and has no solid collider yet.</summary>
    private static bool BigAndBare(GameObject root, List<MeshRenderer> parts)
    {
        Bounds b = parts[0].bounds;
        foreach (MeshRenderer r in parts) b.Encapsulate(r.bounds);
        if (b.size.y < 0.3f || Mathf.Max(b.size.x, b.size.z) < 0.35f) return false;

        // Already solid (a collider on the object or on one of its own parts, or a box on a parent)? Leave it.
        foreach (Collider c in root.GetComponents<Collider>())
            if (c != null && !c.isTrigger) return false;
        foreach (MeshRenderer r in parts)
            foreach (Collider c in r.GetComponents<Collider>())
                if (c != null && !c.isTrigger) return false;
        foreach (Collider c in root.GetComponentsInParent<Collider>(true))
            if (c != null && !c.isTrigger && c.bounds.Contains(b.center)) return false;

        // Standing near the floor (not hanging from the ceiling).
        if (Physics.Raycast(new Vector3(b.center.x, b.max.y + 0.05f, b.center.z), Vector3.down, out RaycastHit floor, 30f,
                Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
        {
            // the first hit can be the object itself only if it already has a collider (then we returned above)
            if (b.min.y - floor.point.y > 1.8f) return false;
        }
        return true;
    }

    /// <summary>Same Mesh Collider twice on one object (an earlier run): keep one. Returns how many were removed.</summary>
    private static int RemoveDoubles(Scene scene)
    {
        int removed = 0;
        foreach (MeshFilter f in Object.FindObjectsByType<MeshFilter>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (f.gameObject.scene != scene) continue;
            MeshCollider[] all = f.GetComponents<MeshCollider>();
            for (int i = 1; i < all.Length; i++)
            {
                bool same = false;
                for (int k = 0; k < i; k++)
                    if (all[k] != null && all[k].sharedMesh == all[i].sharedMesh && all[k].convex == all[i].convex && all[k].isTrigger == all[i].isTrigger)
                        same = true;
                if (!same) continue;
                Undo.DestroyObjectImmediate(all[i]);
                all[i] = null;
                removed++;
            }
        }
        if (removed > 0) EditorSceneManager.MarkSceneDirty(scene);
        return removed;
    }

    /// <summary>Unlocked doors: "Ignore From Build", only used if the NavMesh is ever baked again.</summary>
    private static void DoorsIntoNavMesh(Scene scene)
    {
        var doors = new List<GameObject>();
        foreach (SlidingDoor d in Object.FindObjectsByType<SlidingDoor>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (d.gameObject.scene == scene && !d.Locked) doors.Add(d.gameObject);
        foreach (SwingDoor d in Object.FindObjectsByType<SwingDoor>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (d.gameObject.scene == scene && !d.Locked) doors.Add(d.gameObject);
        foreach (GameObject door in doors)
        {
            NavMeshModifier modifier = door.GetComponent<NavMeshModifier>();
            if (modifier != null && modifier.ignoreFromBuild && modifier.applyToChildren) continue;
            if (modifier == null) modifier = Undo.AddComponent<NavMeshModifier>(door);
            else Undo.RecordObject(modifier, Title);
            modifier.ignoreFromBuild = true;
            modifier.applyToChildren = true;
            EditorUtility.SetDirty(modifier);
        }
    }

    private static string PathOf(Transform t)
    {
        string path = t.name;
        for (Transform p = t.parent; p != null; p = p.parent) path = p.name + "/" + path;
        return path;
    }
}
