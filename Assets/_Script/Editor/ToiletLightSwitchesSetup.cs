using System.Collections.Generic;
using System.Text;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.SceneManagement;

/// <summary>
/// 4 Dec 2026 (Mr.k): Tools > Pre-Thesis > One Step > Toilet Light Switches (1 pair per toilet).
///
/// The 4 toilet rooms (2 buildings: "Toilet" + "HallewayToilet", men's + women's) each get ONE PAIR of
/// wall light switches (the cube switch, LightSwitchInteractable): one INSIDE next to the doorway,
/// one OUTSIDE on the same wall. Both switch the same room light (its Building Lights zone).
///
/// What it does, room by room (it never mixes rooms up: every step is matched by position):
///   1. Finds which Building Lights zone belongs to the room (the zone whose lamps hang in it).
///   2. Gives that zone its room box when it has none or a wrong one (the "Detection area"), so the
///      room really goes dark when its light is off, like the Ticket zone.
///   3. The toilet rule light (ToiletLight on the old pole switch): links it to ITS room's zone
///      (before, the women's rule light was linked to the other building's women's toilet), and hides
///      the pole (mesh + collider). The rules now follow the cube switches.
///   4. Adds the missing switches under "Toilet Light Switches" (the doorway is found with the NavMesh),
///      then REMOVES every other switch of that room's light (e.g. the old cube switches of the
///      Halleway toilets), so each room has exactly one pair.
/// Safe to run again: switches it made before are never moved (keep your hand-placed spots).
/// </summary>
public static class ToiletLightSwitchesSetup
{
    private const string Title = "Toilet Light Switches";
    private const string HolderName = "Toilet Light Switches";
    private const float SwitchHeight = 1.3f;

    private sealed class Room
    {
        public string label;
        public bool men;
        public Transform building;   // the Toilet prefab copy ("Toilet", "HallewayToilet")
        public Bounds footprint;     // the room's own meshes (stalls, urinals, walls): only for matching
        public Bounds box;           // the real room box (the light zone's area), set in step 3
        public int zoneIndex = -1;
        public string zoneId;
    }

    [MenuItem("Tools/Pre-Thesis/One Step/Toilet Light Switches (1 pair per toilet)", false, 133)]
    private static void Run()
    {
        if (EditorApplication.isPlaying) { EditorUtility.DisplayDialog(Title, "Stop Play mode first.", "OK"); return; }
        Scene scene = SceneManager.GetActiveScene();
        BuildingLightManager manager = Object.FindAnyObjectByType<BuildingLightManager>(FindObjectsInactive.Include);
        if (manager == null) { EditorUtility.DisplayDialog(Title, "No Building Lights in this scene. Open Cinema_GamePlay first.", "OK"); return; }

        var log = new StringBuilder();
        var problems = new StringBuilder();

        // ---- 1. The toilet rooms ----
        var rooms = new List<Room>();
        foreach (Transform t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
        {
            if (t.gameObject.scene != scene || (t.name != "MenToilet" && t.name != "WomenToilet")) continue;
            Bounds b = BoundsOf(t.gameObject, out bool any);
            if (!any) continue;
            GameObject root = PrefabUtility.GetOutermostPrefabInstanceRoot(t.gameObject);
            Transform building = root != null ? root.transform : t.parent != null ? t.parent : t;
            bool men = t.name == "MenToilet";
            rooms.Add(new Room { label = building.name + " / " + (men ? "Men" : "Women"), men = men, building = building, footprint = b, box = b });
        }
        if (rooms.Count == 0) { EditorUtility.DisplayDialog(Title, "No toilet rooms (MenToilet / WomenToilet) in this scene.", "OK"); return; }

        // ---- 2. Which light zone belongs to which room (by where its lamps hang) ----
        var so = new SerializedObject(manager);
        SerializedProperty zones = so.FindProperty("zones");
        for (int i = 0; i < zones.arraySize; i++)
        {
            SerializedProperty z = zones.GetArrayElementAtIndex(i);
            string id = z.FindPropertyRelative("zoneId").stringValue;
            if (string.IsNullOrWhiteSpace(id) || id.IndexOf("toilet", System.StringComparison.OrdinalIgnoreCase) < 0) continue;
            List<Vector3> lamps = LampPositions(z);
            Room best = null;
            int bestScore = 0;
            foreach (Room r in rooms)
            {
                // 4 Dec fix: flat test (X / Z only). The ceiling lamps hang ABOVE the room's meshes, so a
                // 3D test found no room at all and the tool made nothing.
                int score = 0;
                foreach (Vector3 p in lamps) if (InsideFlat(r.footprint, p, 1.5f)) score++;
                if (score > bestScore) { bestScore = score; best = r; }
            }
            if (best == null) { problems.AppendLine($"! Zone \"{id}\": none of its lamps is inside a toilet room. Not changed."); continue; }
            if (best.zoneIndex >= 0) { problems.AppendLine($"! Zone \"{id}\" and \"{best.zoneId}\" both light {best.label}. Fix the zones' Light Roots first."); continue; }
            best.zoneIndex = i;
            best.zoneId = id;
        }

        // ---- 3. Room boxes for the darkness ----
        // A room whose zone already has a good box keeps it. A room without one (the Halleway toilets)
        // gets the box of the SAME room in the other toilet building, moved and turned with the building
        // (both buildings are the same Toilet prefab).
        foreach (Room r in rooms)
        {
            if (r.zoneIndex < 0) continue;
            if (GoodArea(zones.GetArrayElementAtIndex(r.zoneIndex), r, out Bounds own)) r.box = own;
        }
        foreach (Room r in rooms)
        {
            if (r.zoneIndex < 0) { problems.AppendLine($"! {r.label}: no light zone found for it (no pair made)."); continue; }
            SerializedProperty z = zones.GetArrayElementAtIndex(r.zoneIndex);
            if (GoodArea(z, r, out _)) continue;
            Bounds box = r.footprint;
            box.Expand(new Vector3(0.5f, 0f, 0.5f));
            box.SetMinMax(box.min, new Vector3(box.max.x, Mathf.Max(box.max.y, box.min.y + 4.5f), box.max.z));
            foreach (Room twin in rooms)
            {
                if (twin == r || twin.men != r.men || twin.zoneIndex < 0 || twin.building == r.building) continue;
                if (!GoodArea(zones.GetArrayElementAtIndex(twin.zoneIndex), twin, out Bounds twinBox)) continue;
                Matrix4x4 m = r.building.localToWorldMatrix * twin.building.worldToLocalMatrix;
                Vector3 c = m.MultiplyPoint3x4(twinBox.center);
                Vector3 s = m.MultiplyVector(twinBox.size);
                box = new Bounds(c, new Vector3(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z)));
                break;
            }
            r.box = box;
            z.FindPropertyRelative("areaCenter").vector3Value = box.center;
            z.FindPropertyRelative("areaSize").vector3Value = box.size;
            log.AppendLine($"+ {r.zoneId}: room box set ({r.label}) - now it goes dark like the Ticket zone");
        }
        Undo.RecordObject(manager, Title);
        so.ApplyModifiedProperties();
        EditorUtility.SetDirty(manager);

        // ---- 4. Toilet rule lights: right zone, pole hidden ----
        foreach (ToiletLight tl in Object.FindObjectsByType<ToiletLight>(FindObjectsInactive.Include, FindObjectsSortMode.None))
        {
            Room r = RoomAt(rooms, tl.transform.position) ?? RoomAt(rooms, LampCentre(tl));
            if (r == null || r.zoneIndex < 0) { problems.AppendLine($"! {Path(tl.transform)}: not inside a toilet room with a light zone. Not changed."); continue; }
            var tlSo = new SerializedObject(tl);
            SerializedProperty zoneProp = tlSo.FindProperty("buildingZoneId");
            if (zoneProp.stringValue != r.zoneId)
            {
                log.AppendLine($"+ Rule light {Path(tl.transform)}: zone {Quote(zoneProp.stringValue)} -> {r.zoneId} (its own room: {r.label})");
                zoneProp.stringValue = r.zoneId;
                tlSo.ApplyModifiedProperties();
            }
            int hidden = HidePole(tl);
            if (hidden > 0) log.AppendLine($"+ Old pole switch hidden: {Path(tl.transform)} (the rule follows the cube switches now)");
        }

        // ---- 5. One pair of cube switches per room ----
        LightSwitchInteractable template = null;
        var switches = new List<LightSwitchInteractable>(Object.FindObjectsByType<LightSwitchInteractable>(FindObjectsInactive.Include, FindObjectsSortMode.None));
        foreach (LightSwitchInteractable s in switches)
            if (IsToiletZone(s.ZoneId, rooms) && s.transform.parent != null && s.transform.parent.name == HolderName) { template = s; break; }
        if (template == null)
            foreach (LightSwitchInteractable s in switches)
                if (IsToiletZone(s.ZoneId, rooms)) { template = s; break; }
        if (template == null && switches.Count > 0) template = switches[0];
        if (template == null) problems.AppendLine("! No cube light switch in the scene to copy. Add one (Tools > Pre-Thesis > Lighting > Set Up Selected Light Switch), then run this again.");

        Transform holder = Holder(scene);
        var made = new List<Object>();
        foreach (Room r in rooms)
        {
            if (r.zoneIndex < 0) continue;
            string inName = $"Light Switch ({r.zoneId}) inside";
            string outName = $"Light Switch ({r.zoneId}) outside";

            // 4 Dec: switches already made by this tool are NEVER moved (you may have placed them by hand).
            bool haveIn = holder.Find(inName) != null, haveOut = holder.Find(outName) != null;
            if ((!haveIn || !haveOut) && template != null)
            {
                if (!FindDoorway(r.box, out Vector3 door, out Vector3 outward))
                    problems.AppendLine($"! {r.label}: could not find its doorway on the NavMesh. Place the missing switch by hand (zone {r.zoneId}).");
                else
                {
                    Place(door, outward, out Vector3 inPos, out Quaternion inRot, out Vector3 outPos, out Quaternion outRot);
                    if (!haveIn) { made.Add(Make(template, holder, inName, r.zoneId, inPos, inRot)); log.AppendLine($"+ {r.label}: inside switch at {inPos:F1}"); }
                    if (!haveOut) { made.Add(Make(template, holder, outName, r.zoneId, outPos, outRot)); log.AppendLine($"+ {r.label}: outside switch at {outPos:F1}"); }
                }
            }

            // 4 Dec: ONE pair per room. When this room's pair is complete, every OTHER switch of the same
            // light is removed (the old cube switches in the Halleway toilets). They all switch the same
            // room light the rules read, so the new pair is the one kept.
            if (holder.Find(inName) == null || holder.Find(outName) == null) continue;
            foreach (LightSwitchInteractable s in switches)
            {
                if (s == null || s.ZoneId != r.zoneId || s.transform.IsChildOf(holder)) continue;
                log.AppendLine($"- {r.label}: old switch removed ({Path(s.transform)})");
                RemoveOld(s, problems);
            }
        }

        EditorSceneManager.MarkSceneDirty(scene);
        if (made.Count > 0) Selection.objects = made.ToArray(); // the new switches are selected: press F to find them
        var map = new StringBuilder();
        foreach (Room r in rooms) map.AppendLine($"  {r.label}  =  light zone {(r.zoneId ?? "(none)")}");
        string text = $"New switches: {made.Count} (selected in the Hierarchy, under \"{HolderName}\").\n\nRooms and their light:\n" + map + "\n" + log + (problems.Length > 0 ? "\n" + problems : "") +
                      "\nSave the scene (Ctrl+S). Play: each switch pair turns its own toilet dark / lit." +
                      "\nA switch in an odd place? Move it; it keeps working. Undo: Ctrl+Z.";
        Debug.Log("[ToiletLightSwitchesSetup]\n" + text);
        EditorUtility.DisplayDialog(Title, text.Length > 1800 ? text.Substring(0, 1800) + "\n... (full list in the Console)" : text, "OK");
    }

    // ---- Rooms and zones ----------------------------------------------------------------------

    private static List<Vector3> LampPositions(SerializedProperty zone)
    {
        var list = new List<Vector3>();
        SerializedProperty roots = zone.FindPropertyRelative("lightRoots");
        for (int i = 0; i < roots.arraySize; i++)
            if (roots.GetArrayElementAtIndex(i).objectReferenceValue is Transform t)
                foreach (Light l in t.GetComponentsInChildren<Light>(true)) list.Add(l.transform.position);
        SerializedProperty extra = zone.FindPropertyRelative("additionalLights");
        for (int i = 0; i < extra.arraySize; i++)
            if (extra.GetArrayElementAtIndex(i).objectReferenceValue is Light l) list.Add(l.transform.position);
        // No lamps listed: the area centre (if any) still tells the room.
        Vector3 size = zone.FindPropertyRelative("areaSize").vector3Value;
        if (list.Count == 0 && size.x > 0f && size.z > 0f) list.Add(zone.FindPropertyRelative("areaCenter").vector3Value);
        return list;
    }

    private static Room RoomAt(List<Room> rooms, Vector3 p)
    {
        foreach (Room r in rooms)
            if (InsideFlat(r.box, p, 0.2f)) return r;
        return null;
    }

    /// <summary>The middle of the ceiling lamps a toilet rule light drives (they hang in its room).</summary>
    private static Vector3 LampCentre(ToiletLight tl)
    {
        SerializedProperty lamps = new SerializedObject(tl).FindProperty("lamps");
        Vector3 sum = Vector3.zero;
        int n = 0;
        for (int i = 0; i < lamps.arraySize; i++)
            if (lamps.GetArrayElementAtIndex(i).objectReferenceValue is GameObject go) { sum += go.transform.position; n++; }
        return n > 0 ? sum / n : tl.transform.position;
    }

    private static bool IsToiletZone(string id, List<Room> rooms)
    {
        foreach (Room r in rooms) if (r.zoneId == id) return true;
        return false;
    }

    /// <summary>Hide the old pole switch: every mesh and collider on it, except the ceiling lamps it drives.</summary>
    private static int HidePole(ToiletLight tl)
    {
        var lampRoots = new List<Transform>();
        SerializedProperty lamps = new SerializedObject(tl).FindProperty("lamps");
        for (int i = 0; i < lamps.arraySize; i++)
            if (lamps.GetArrayElementAtIndex(i).objectReferenceValue is GameObject go) lampRoots.Add(go.transform);
        int n = 0;
        foreach (Renderer r in tl.GetComponentsInChildren<Renderer>(true))
        {
            if (UnderAny(r.transform, lampRoots) || !r.enabled) continue;
            Undo.RecordObject(r, Title);
            r.enabled = false;
            n++;
        }
        foreach (Collider c in tl.GetComponentsInChildren<Collider>(true))
        {
            if (UnderAny(c.transform, lampRoots) || !c.enabled) continue;
            Undo.RecordObject(c, Title);
            c.enabled = false;
            n++;
        }
        return n;
    }

    private static bool UnderAny(Transform t, List<Transform> roots)
    {
        foreach (Transform r in roots) if (r != null && t.IsChildOf(r)) return true;
        return false;
    }

    // ---- Doorway + switch places ------------------------------------------------------------

    /// <summary>The way out of the room on the NavMesh: where the walk leaves the room box, and its outward direction.</summary>
    private static bool FindDoorway(Bounds room, out Vector3 door, out Vector3 outward)
    {
        door = room.center;
        outward = Vector3.forward;
        if (!NavMesh.SamplePosition(new Vector3(room.center.x, room.min.y + 0.5f, room.center.z), out NavMeshHit start, 4f, NavMesh.AllAreas))
            return false;

        var goals = new List<Vector3>();
        foreach (ExitPoint e in Object.FindObjectsByType<ExitPoint>(FindObjectsInactive.Include, FindObjectsSortMode.None)) goals.Add(e.transform.position);
        foreach (ZoneChoreSpot c in Object.FindObjectsByType<ZoneChoreSpot>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (!room.Contains(c.transform.position)) goals.Add(c.transform.position);

        var path = new NavMeshPath();
        foreach (Vector3 g in goals)
        {
            if (!NavMesh.SamplePosition(g, out NavMeshHit end, 3f, NavMesh.AllAreas)) continue;
            if (!NavMesh.CalculatePath(start.position, end.position, NavMesh.AllAreas, path) || path.status != NavMeshPathStatus.PathComplete) continue;
            Vector3[] corners = path.corners;
            for (int i = 1; i < corners.Length; i++)
            {
                Vector3 a = corners[i - 1], b = corners[i];
                float len = Vector3.Distance(a, b);
                int steps = Mathf.Max(1, Mathf.CeilToInt(len / 0.1f));
                for (int k = 1; k <= steps; k++)
                {
                    Vector3 p = Vector3.Lerp(a, b, k / (float)steps);
                    if (InsideFlat(room, p)) continue;
                    Vector3 q = Vector3.Lerp(a, b, (k - 1) / (float)steps); // last point inside
                    door = q;
                    outward = FaceNormal(room, q);
                    return true;
                }
            }
        }
        return false;
    }

    private static bool InsideFlat(Bounds b, Vector3 p, float grow = 0f) =>
        p.x >= b.min.x - grow && p.x <= b.max.x + grow && p.z >= b.min.z - grow && p.z <= b.max.z + grow;

    /// <summary>The zone already has a room box over this room (its centre is on the room's footprint).</summary>
    private static bool GoodArea(SerializedProperty zone, Room r, out Bounds box)
    {
        Vector3 c = zone.FindPropertyRelative("areaCenter").vector3Value;
        Vector3 s = zone.FindPropertyRelative("areaSize").vector3Value;
        box = new Bounds(c, s);
        return s.x > 0f && s.y > 0f && s.z > 0f && InsideFlat(r.footprint, c, 1.5f);
    }

    /// <summary>The outward normal of the box side nearest to this point (X or Z).</summary>
    private static Vector3 FaceNormal(Bounds b, Vector3 p)
    {
        float dxMin = p.x - b.min.x, dxMax = b.max.x - p.x, dzMin = p.z - b.min.z, dzMax = b.max.z - p.z;
        float m = Mathf.Min(Mathf.Min(dxMin, dxMax), Mathf.Min(dzMin, dzMax));
        if (m == dxMin) return Vector3.left;
        if (m == dxMax) return Vector3.right;
        if (m == dzMin) return Vector3.back;
        return Vector3.forward;
    }

    /// <summary>On the wall beside the doorway: inside face (facing into the room) and outside face (facing out).</summary>
    private static void Place(Vector3 door, Vector3 outward, out Vector3 inPos, out Quaternion inRot, out Vector3 outPos, out Quaternion outRot)
    {
        Vector3 side = Vector3.Cross(Vector3.up, outward);
        Vector3 probe = door + Vector3.up * SwitchHeight;
        float a = Physics.Raycast(probe, side, out RaycastHit ha, 3f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ? ha.distance : 99f;
        float b = Physics.Raycast(probe, -side, out RaycastHit hb, 3f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore) ? hb.distance : 99f;
        Vector3 s = a <= b ? side : -side;
        float jamb = Mathf.Min(a, b);
        if (jamb > 3f) jamb = 0.6f;
        Vector3 lateral = probe + s * (jamb + 0.3f); // on the wall, 30 cm past the door frame

        inPos = lateral - outward * 0.3f;
        if (Physics.Raycast(lateral - outward * 1.5f, outward, out RaycastHit hi, 3f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            inPos = hi.point - outward * 0.03f;
        outPos = lateral + outward * 0.3f;
        if (Physics.Raycast(lateral + outward * 1.5f, -outward, out RaycastHit ho, 3f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
            outPos = ho.point + outward * 0.03f;
        inRot = Quaternion.LookRotation(-outward, Vector3.up);
        outRot = Quaternion.LookRotation(outward, Vector3.up);
    }

    /// <summary>
    /// Removes an old switch. It may sit inside a prefab copy (the Halleway "Toiletlight"): then it is
    /// removed as a prefab override. If Unity refuses, it is switched off for good instead (no mesh,
    /// no collider, no script), so it can never be used.
    /// </summary>
    private static void RemoveOld(LightSwitchInteractable s, StringBuilder problems)
    {
        GameObject go = s.gameObject;
        if (go.GetComponentInChildren<Light>(true) != null)
        {
            // Never delete lamps with it: only switch the switch off.
            Disable(go);
            return;
        }
        try { Undo.DestroyObjectImmediate(go); }
        catch (System.Exception e)
        {
            Disable(go);
            problems.AppendLine($"  ({Path(go.transform)} could not be deleted ({e.Message}); it is switched off instead.)");
        }
    }

    private static void Disable(GameObject go)
    {
        foreach (Renderer r in go.GetComponentsInChildren<Renderer>(true)) { if (r.GetComponentInParent<Light>() != null) continue; Undo.RecordObject(r, Title); r.enabled = false; }
        foreach (Collider c in go.GetComponentsInChildren<Collider>(true)) { Undo.RecordObject(c, Title); c.enabled = false; }
        foreach (LightSwitchInteractable l in go.GetComponents<LightSwitchInteractable>()) { Undo.RecordObject(l, Title); l.enabled = false; }
        foreach (InteractionNameLabel n in go.GetComponents<InteractionNameLabel>()) { Undo.RecordObject(n, Title); n.enabled = false; }
    }

    private static GameObject Make(LightSwitchInteractable template, Transform holder, string name, string zoneId, Vector3 pos, Quaternion rot)
    {
        GameObject copy = Object.Instantiate(template.gameObject);
        Undo.RegisterCreatedObjectUndo(copy, Title);
        copy.name = name;
        copy.transform.SetParent(holder, false);
        copy.transform.SetPositionAndRotation(pos, rot);
        copy.transform.localScale = template.transform.lossyScale;
        copy.SetActive(true);
        var s = new SerializedObject(copy.GetComponent<LightSwitchInteractable>());
        s.FindProperty("zoneId").stringValue = zoneId;
        s.ApplyModifiedPropertiesWithoutUndo();
        return copy;
    }

    private static Transform Holder(Scene scene)
    {
        foreach (GameObject root in scene.GetRootGameObjects())
            if (root.name == HolderName) return root.transform;
        var h = new GameObject(HolderName);
        Undo.RegisterCreatedObjectUndo(h, Title);
        SceneManager.MoveGameObjectToScene(h, scene);
        return h.transform;
    }

    // ---- Small helpers ------------------------------------------------------------------------

    private static string Building(Transform t)
    {
        GameObject root = PrefabUtility.GetOutermostPrefabInstanceRoot(t.gameObject);
        if (root != null) return root.name;
        Transform top = t;
        while (top.parent != null) top = top.parent;
        return top.name;
    }

    private static Bounds BoundsOf(GameObject go, out bool any)
    {
        any = false;
        Bounds b = default;
        foreach (Renderer r in go.GetComponentsInChildren<Renderer>())
        {
            if (!any) { b = r.bounds; any = true; }
            else b.Encapsulate(r.bounds);
        }
        return b;
    }

    private static string Quote(string s) => string.IsNullOrEmpty(s) ? "(none)" : s;

    private static string Path(Transform t)
    {
        string p = t.name;
        for (Transform q = t.parent; q != null; q = q.parent) p = q.name + "/" + p;
        return p;
    }
}
