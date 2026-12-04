using System.Collections.Generic;
using System.Text;
using Mirror;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 4 Dec 2026 (Mr.k): Tools > Pre-Thesis > One Step > Toilet Stall Doors.
/// Every toilet STALL door in the open scene (both toilet buildings: men's + women's = 4 toilets)
/// is replaced by the Staff room door model on a hinge (SwingDoor): push from outside, pull from inside,
/// it always opens INTO the stall, like a real restroom.
/// 4 Dec fix: ONE door leaf, like the Staff room door (that copy of "CinemaScreenRoomDoor" has its left
/// half removed; the prefab itself is a double door). The hinge is on the side away from the handle.
/// Running it again rebuilds the stall doors it made before.
///
/// What counts as a stall door: the children of ".../MenToiletRoom/Door" and ".../WomenToiletRoom/Door"
/// (TDoor1-4, WM_TDoor1-4) in the Toilet prefab copies.
/// For each one it:
///   - makes "Swing Door (toilet/door)" under "Toilet Stall Doors (swing)": NetworkIdentity + SwingDoor,
///     placed on the hinge (floor, one side of the doorway), blue Z arrow = out of the stall,
///   - puts the door model under its "Hinge", turned and sized to the old door (width, height),
///   - switches the old stall door off (a prefab override; switch it on again to undo),
///   - switches old Animators off and adds a box collider when the model has none (E needs one).
/// Which side is "inside the stall": away from the middle of the toilet room (same as the rule tool).
/// Wrong way? Set Open Degrees to minus on that SwingDoor. Safe to run again (done doors are skipped).
/// </summary>
public static class ToiletStallDoorsSetup
{
    private const string Title = "Toilet Stall Doors";
    private const string ModelName = "CinemaScreenRoomDoor";
    private const string HolderName = "Toilet Stall Doors (swing)";

    [MenuItem("Tools/Pre-Thesis/One Step/Toilet Stall Doors (swing: push in, pull out)", false, 132)]
    private static void Run()
    {
        if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog(Title, "Stop Play mode first.", "OK"); return; }
        GameObject source = FindStaffRoomDoor();
        if (source == null)
        {
            EditorUtility.DisplayDialog(Title, $"Cannot find the Staff room door (a one-leaf \"{ModelName}\" in this scene).", "OK");
            return;
        }

        Scene scene = SceneManager.GetActiveScene();
        var log = new StringBuilder();
        var skipped = new StringBuilder();

        // Re-run: take back the stall doors made before (old door on again, swing door gone), then rebuild.
        var done = new HashSet<GameObject>();
        int rebuilt = 0;
        foreach (SwingDoor s in Object.FindObjectsByType<SwingDoor>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (s.Replaced == null) continue;
            Undo.RecordObject(s.Replaced, Title);
            s.Replaced.SetActive(true);
            Undo.DestroyObjectImmediate(s.gameObject);
            rebuilt++;
        }

        var groups = new List<Transform>();
        foreach (Transform t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (t.gameObject.scene == scene && t.name == "Door" && t.parent != null && t.parent.name.EndsWith("ToiletRoom"))
                groups.Add(t);

        if (groups.Count == 0)
        {
            EditorUtility.DisplayDialog(Title, "No toilet stall doors in this scene (…/MenToiletRoom/Door, …/WomenToiletRoom/Door).\nOpen Cinema_GamePlay first.", "OK");
            return;
        }

        Transform holder = null;
        foreach (GameObject root in scene.GetRootGameObjects())
            if (root.name == HolderName) { holder = root.transform; break; }
        if (holder == null)
        {
            var h = new GameObject(HolderName);
            Undo.RegisterCreatedObjectUndo(h, Title);
            SceneManager.MoveGameObjectToScene(h, scene);
            holder = h.transform;
        }

        int made = 0;
        foreach (Transform group in groups)
        {
            Transform room = group.parent.parent != null ? group.parent.parent : group.parent; // MenToilet / WomenToilet
            Bounds roomBounds = BoundsOf(room.gameObject);
            string building = Building(group);
            foreach (Transform old in group)
            {
                string label = building + "/" + old.name;
                if (done.Contains(old.gameObject)) { skipped.AppendLine($"- {label}: already a swing door"); continue; }
                if (!old.gameObject.activeInHierarchy) { skipped.AppendLine($"- {label}: switched off (skipped)"); continue; }
                if (old.GetComponentInChildren<Renderer>() == null) { skipped.AppendLine($"- {label}: no mesh"); continue; }
                Build(source, holder, old, label, roomBounds.center);
                log.AppendLine("+ " + label);
                made++;
            }
        }

        EditorSceneManager.MarkSceneDirty(scene);
        string text = $"Stall doors replaced: {made}" + (rebuilt > 0 ? $" (rebuilt {rebuilt} made before)" : "") + ".\n" + log +
                      (skipped.Length > 0 ? "\nNot changed:\n" + skipped : "") +
                      "\nSave the scene (Ctrl+S). Play and press E on a stall door: push from outside, pull from inside." +
                      "\nOpens the wrong way? Set Open Degrees to minus on that SwingDoor. Undo: Ctrl+Z.";
        Debug.Log("[ToiletStallDoorsSetup]\n" + text);
        EditorUtility.DisplayDialog(Title, text.Length > 1800 ? text.Substring(0, 1800) + "\n... (full list in the Console)" : text, "OK");
    }

    /// <summary>The Staff room door in the scene: a "CinemaScreenRoomDoor" copy with ONE leaf (no "Left" parts).</summary>
    private static GameObject FindStaffRoomDoor()
    {
        GameObject best = null;
        foreach (Transform t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            if (!t.name.StartsWith(ModelName) || t.GetComponentInParent<SwingDoor>(true) != null) continue;
            bool left = false, right = false;
            foreach (Renderer r in t.GetComponentsInChildren<Renderer>(true))
            {
                if (r.name.StartsWith("Left")) left = true;
                if (r.name.StartsWith("Right")) right = true;
            }
            if (!right || left) continue;
            best = t.gameObject; // any one-leaf copy is the same door (it is turned and sized anyway)
            break;
        }
        return best;
    }

    /// <summary>"Toilet" or "HallewayToilet": the toilet building this stall door belongs to.</summary>
    private static string Building(Transform t)
    {
        GameObject root = PrefabUtility.GetOutermostPrefabInstanceRoot(t.gameObject);
        if (root != null) return root.name;
        Transform top = t;
        while (top.parent != null) top = top.parent;
        return top.name;
    }

    private static void Build(GameObject source, Transform holder, Transform old, string label, Vector3 roomCentre)
    {
        Bounds db = BoundsOf(old.gameObject);
        Vector3 size = db.size;

        // The door stands along X or Z. Its thin axis points in / out of the stall.
        bool thinIsX = size.x < size.z;
        Vector3 thin = thinIsX ? Vector3.right : Vector3.forward;
        float toRoom = Vector3.Dot(roomCentre - db.center, thin);
        Vector3 outward = toRoom >= 0f ? thin : -thin;     // out of the stall = toward the middle of the room
        float width = thinIsX ? size.z : size.x;
        float height = size.y;
        float thickness = Mathf.Max(0.04f, thinIsX ? size.x : size.z);

        // Root on the hinge: floor, one side of the doorway. Blue Z = out of the stall.
        Quaternion rotation = Quaternion.LookRotation(outward, Vector3.up);
        Vector3 right = rotation * Vector3.right;
        Vector3 hingePoint = new Vector3(db.center.x, db.min.y, db.center.z) - right * (width * 0.5f);

        var rootGo = new GameObject("Swing Door (" + label + ")");
        Undo.RegisterCreatedObjectUndo(rootGo, Title);
        Undo.SetTransformParent(rootGo.transform, holder, Title);
        rootGo.transform.SetPositionAndRotation(hingePoint, rotation);

        var hingeGo = new GameObject("Hinge");
        Undo.RegisterCreatedObjectUndo(hingeGo, Title);
        hingeGo.transform.SetParent(rootGo.transform, false);

        // "Fit" is scaled in the hinge's axes; the model under it may be turned 90 degrees.
        var fitGo = new GameObject("Fit");
        Undo.RegisterCreatedObjectUndo(fitGo, Title);
        fitGo.transform.SetParent(hingeGo.transform, false);

        GameObject model = Object.Instantiate(source); // a plain copy: one leaf, like the Staff room door
        model.name = ModelName + " (one leaf)";
        Undo.RegisterCreatedObjectUndo(model, Title);
        model.transform.SetParent(fitGo.transform, false);
        model.transform.localScale = Vector3.one;
        model.transform.localPosition = Vector3.zero;
        model.transform.localRotation = Quaternion.identity;

        // Turn the model so its thin side faces in / out (its width along the hinge's X).
        Vector3 local = LocalSize(model, hingeGo.transform);
        if (local.x < local.z) model.transform.localRotation = Quaternion.Euler(0f, 90f, 0f);
        local = LocalSize(model, hingeGo.transform);

        fitGo.transform.localScale = new Vector3(
            width / Mathf.Max(0.001f, local.x),
            height / Mathf.Max(0.001f, local.y),
            thickness / Mathf.Max(0.001f, local.z));

        // The hinge goes on the side AWAY from the handle: handle near X = 0? Turn the leaf around.
        Bounds firstFit = LocalBounds(model, hingeGo.transform);
        Vector3 handle = HandleCentre(model, hingeGo.transform, out bool hasHandle);
        if (hasHandle && handle.x < firstFit.center.x)
            model.transform.localRotation = Quaternion.Euler(0f, 180f, 0f) * model.transform.localRotation;

        // Move it so the leaf starts at the hinge (X = 0), stands on the floor (Y = 0), centred in Z.
        Bounds now = LocalBounds(model, hingeGo.transform);
        Vector3 shift = new Vector3(-now.min.x, -now.min.y, -now.center.z);
        fitGo.transform.localPosition += shift;

        // E needs a collider; old Animators would fight the swing.
        if (model.GetComponentInChildren<Collider>(true) == null)
            foreach (Renderer r in model.GetComponentsInChildren<Renderer>(true))
                Undo.AddComponent<BoxCollider>(r.gameObject);
        foreach (Animator a in model.GetComponentsInChildren<Animator>(true))
        {
            Undo.RecordObject(a, Title);
            a.enabled = false;
        }

        Undo.AddComponent<NetworkIdentity>(rootGo);
        SwingDoor door = Undo.AddComponent<SwingDoor>(rootGo);
        door.EditorSetup(hingeGo.transform, 90f, old.gameObject);
        EditorUtility.SetDirty(door);

        Undo.RecordObject(old.gameObject, Title);
        old.gameObject.SetActive(false);
        PrefabUtility.RecordPrefabInstancePropertyModifications(old.gameObject);
    }

    /// <summary>Middle of the handle meshes (names with "Handle") in <paramref name="space"/>.</summary>
    private static Vector3 HandleCentre(GameObject model, Transform space, out bool found)
    {
        found = false;
        Vector3 sum = Vector3.zero;
        int n = 0;
        foreach (Renderer r in model.GetComponentsInChildren<Renderer>(true))
        {
            if (r.name.IndexOf("handle", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
            sum += space.InverseTransformPoint(r.bounds.center);
            n++;
        }
        found = n > 0;
        return n > 0 ? sum / n : Vector3.zero;
    }

    /// <summary>Size of the model's meshes along the axes of <paramref name="space"/> (axis-aligned doors).</summary>
    private static Vector3 LocalSize(GameObject model, Transform space) => LocalBounds(model, space).size;

    private static Bounds LocalBounds(GameObject model, Transform space)
    {
        bool any = false;
        Bounds b = default;
        foreach (Renderer r in model.GetComponentsInChildren<Renderer>(true))
        {
            Bounds w = r.bounds;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = w.center + Vector3.Scale(w.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                Vector3 p = space.InverseTransformPoint(corner);
                if (!any) { b = new Bounds(p, Vector3.zero); any = true; }
                else b.Encapsulate(p);
            }
        }
        return b;
    }

    private static Bounds BoundsOf(GameObject go)
    {
        Renderer[] rs = go.GetComponentsInChildren<Renderer>(true);
        if (rs.Length == 0) return new Bounds(go.transform.position, Vector3.zero);
        Bounds b = rs[0].bounds;
        for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
        return b;
    }
}
