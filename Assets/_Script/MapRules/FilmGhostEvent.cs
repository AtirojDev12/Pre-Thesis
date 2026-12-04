using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 23 Nov 2026 (Mr.k): FILM CHANGE TIME. While the ghost room's film is due (the movie stopped),
/// EVERY audience ghost leaves its seat and roams the whole map (the same NPC ghost model as on its
/// seat). The ghost screen room is empty. No dialog. Looking at any of them hurts (like
/// "Don't look at the audience"): health per second.
/// They are back in their seats the moment the film is changed (or the night ends).
/// Fix (23 Nov, clip): they come out of the ghost room DOOR one by one (they walked over the
/// chair rows from their seats before), and roam inside the building only (MapNav).
/// Fix (30 Nov, clip): they came out of the STAFF ROOM. The Staff room door uses the same door
/// model ("CinemaScreenRoomDoor") and was the nearest one in a straight line (through the wall).
/// Now every ghost STANDS UP on its own seat, then walks out (one by one) to the door that is
/// nearest by WALKING distance (NavMesh path) from the ghost room, then roams.
/// Numbers: MapRuleTuning (Film ghost). Walker role: "FilmGhost" (one walker per audience member).
/// </summary>
public sealed class FilmGhostEvent : MapEventBase
{
    public const string Role = "FilmGhost";

    private const float OutEverySeconds = 0.8f;   // one ghost leaves its seat row every 0.8 s
    private const float WalkOutGiveUp = 25f;      // still not at the door after this: roam from where it is
    private const float StuckSeconds = 3f;        // no progress while walking out: step to the door instead
    private const string DoorPrefix = "CinemaScreenRoomDoor";

    private readonly List<MapWalker> ghosts = new List<MapWalker>();
    private readonly List<MapWalker> waiting = new List<MapWalker>(); // standing at its seat, not walking yet
    private readonly List<OutWalk> walkingOut = new List<OutWalk>();  // on the way to the door
    private float nextOut;

    private sealed class OutWalk
    {
        public MapWalker walker;
        public float giveUpAt;
        public Vector3 lastPos;
        public float lastMoveAt;
    }
    private Vector3 doorPoint;
    private bool haveDoor;
    private GhostAudience audience;
    private ZoneChoreSpot film;
    private bool running;
    private readonly Dictionary<PlayerHealth, float> nextHit = new Dictionary<PlayerHealth, float>();
    private readonly List<PlayerHealth> players = new List<PlayerHealth>();

    /// <summary>The audience is out roaming right now (any PC can ask: the walkers' state is synced).</summary>
    public static bool GhostOut
    {
        get
        {
            foreach (MapWalker w in MapWalker.All) if (w != null && w.Role == Role && w.IsOut) return true;
            return false;
        }
    }

    /// <summary>SERVER. 23 Nov: F1 dev cheat: the audience roams even if the film is not due.</summary>
    public bool DevForced { get; set; }

    private void Update()
    {
        if (!IsServerSide) return;
        if (MatchDirector.WorldPaused) { if (running) Hold(Time.deltaTime); return; } // 4 Dec: the VIP is here
        bool due = NightRunning && (FilmDue() || DevForced);
        if (due && !running) Begin();
        else if (!due && running) End();
        if (running) Tick();
    }

    /// <summary>SERVER. 4 Dec: nothing happens while the VIP is here; the timers wait too.</summary>
    private void Hold(float dt)
    {
        nextOut += dt;
        foreach (OutWalk o in walkingOut)
        {
            o.giveUpAt += dt;
            o.lastMoveAt += dt;
        }
    }

    private bool FilmDue()
    {
        if (film == null)
            foreach (ZoneChoreSpot spot in ZoneChoreSpot.All)
                if (spot != null && spot.Kind == ZoneTaskKind.FilmChange && spot.CountsForZoneBoard) { film = spot; break; }
        return film != null && film.Needed;
    }

    private void Begin()
    {
        running = true;
        nextHit.Clear();
        ghosts.Clear();
        if (audience == null) audience = FindAnyObjectByType<GhostAudience>();
        waiting.Clear();
        walkingOut.Clear();
        int count = audience != null ? audience.Count : 1;
        for (int i = 0; i < count; i++)
        {
            MapWalker w = MapWalker.ServerTake(Role);
            if (w == null) break;
            waiting.Add(w);
            ghosts.Add(w);
        }
        haveDoor = FindDoor(out doorPoint);
        nextOut = 0f;
        if (audience != null) audience.ServerSetAway(true);
        // 30 Nov: every ghost stands up on its own seat at once (the seated model is hidden at the
        // same moment), then they walk out one by one (SendOutNext).
        for (int i = 0; i < ghosts.Count; i++) StandUp(ghosts[i], i);
        Debug.Log($"[Map Events] Film change time: {ghosts.Count} audience ghost(s) stand up and leave the ghost room " +
                  (haveDoor ? $"by its door ({doorPoint})" : "(no reachable CinemaScreenRoomDoor found: they roam from their seats)") + ".", this);
    }

    /// <summary>SERVER. Ghost i appears standing on its own seat (the same model as the seated one).</summary>
    private void StandUp(MapWalker w, int i)
    {
        if (w == null) return;
        Transform seat = audience != null && i < audience.Count ? audience.Member(i) : null;
        Vector3 from = seat != null ? seat.position : haveDoor ? doorPoint : film != null ? film.transform.position : transform.position;
        float yaw = seat != null ? seat.eulerAngles.y : 0f;
        w.ServerAppear(from, MapWalker.Body.AnyGhost, yaw);
        if (seat != null) w.ServerPlaceAt(seat.position, yaw); // exactly on the seat (ServerAppear snaps to the floor)
        w.ServerSetModelSeed(GhostAudience.MemberSeed(i));
        w.ServerSetSpeed(T.filmGhostSpeed);
        w.ServerSetLookReports(T.filmGhostLookAngle, T.filmGhostLookDistance);
        w.ServerStop();
    }

    /// <summary>SERVER. The next standing ghost walks out to the door (or roams when there is no door).</summary>
    private void SendOutNext()
    {
        if (waiting.Count == 0 || Time.time < nextOut) return;
        nextOut = Time.time + OutEverySeconds;
        MapWalker w = waiting[0];
        waiting.RemoveAt(0);
        if (w == null || !w.IsOut) return;
        if (!haveDoor) { w.ServerRoam(); return; }
        w.ServerGoTo(doorPoint);
        walkingOut.Add(new OutWalk { walker = w, giveUpAt = Time.time + WalkOutGiveUp, lastPos = w.transform.position, lastMoveAt = Time.time });
    }

    /// <summary>SERVER. Ghosts on the way to the door: roam once there. If one is stuck in a seat row
    /// (no progress for a few seconds), it steps to the door, like before the 30 Nov change.</summary>
    private void TickWalkingOut()
    {
        for (int k = walkingOut.Count - 1; k >= 0; k--)
        {
            OutWalk o = walkingOut[k];
            MapWalker w = o.walker;
            if (w == null || !w.IsOut) { walkingOut.RemoveAt(k); continue; }
            Vector3 p = w.transform.position;
            if ((p - o.lastPos).sqrMagnitude > 0.04f) { o.lastPos = p; o.lastMoveAt = Time.time; }
            bool arrived = w.ServerArrived(1f);
            bool stuck = Time.time - o.lastMoveAt > StuckSeconds;
            if (stuck && !arrived) w.ServerAppear(doorPoint, MapWalker.Body.AnyGhost, w.transform.eulerAngles.y);
            if (arrived || stuck || Time.time > o.giveUpAt)
            {
                if (stuck) // ServerAppear reset these: the same ghost again
                {
                    int i = ghosts.IndexOf(w);
                    w.ServerSetModelSeed(GhostAudience.MemberSeed(Mathf.Max(0, i)));
                    w.ServerSetSpeed(T.filmGhostSpeed);
                    w.ServerSetLookReports(T.filmGhostLookAngle, T.filmGhostLookDistance);
                }
                w.ServerRoam();
                walkingOut.RemoveAt(k);
            }
        }
    }

    /// <summary>
    /// The walkable point just outside the ghost room door. 30 Nov: the door is the screen room door
    /// with the SHORTEST WALK from the ghost room (NavMesh path), not the nearest in a straight line
    /// (that one was the Staff room door, behind a wall).
    /// </summary>
    private bool FindDoor(out Vector3 point)
    {
        point = default;
        Vector3 centre = Vector3.zero;
        int n = 0;
        for (int i = 0; audience != null && i < audience.Count; i++)
            if (audience.Member(i) != null) { centre += audience.Member(i).position; n++; }
        if (n == 0) return false;
        centre /= n;

        bool haveRoom = UnityEngine.AI.NavMesh.SamplePosition(centre, out UnityEngine.AI.NavMeshHit room, 6f, UnityEngine.AI.NavMesh.AllAreas);
        var test = new UnityEngine.AI.NavMeshPath(); // made here, never in a field initializer
        float bestCost = float.MaxValue;
        bool found = false;
        foreach (Transform t in FindObjectsByType<Transform>(FindObjectsInactive.Exclude))
        {
            // The door model ("CinemaScreenRoomDoor ...") sits under "Sliding Door (CinemaScreenRoomDoor ...)".
            if (!t.name.StartsWith(DoorPrefix, System.StringComparison.Ordinal)) continue;
            if (!OutsidePoint(Middle(t), centre, out Vector3 outside)) continue;
            float cost;
            if (haveRoom && UnityEngine.AI.NavMesh.CalculatePath(room.position, outside, UnityEngine.AI.NavMesh.AllAreas, test)
                && test.status == UnityEngine.AI.NavMeshPathStatus.PathComplete)
                cost = PathLength(test);
            else
                cost = 100000f + (outside - centre).magnitude; // not reachable by walking: only if nothing else is
            if (cost < bestCost) { bestCost = cost; point = outside; found = true; }
        }
        return found;
    }

    /// <summary>A walkable point just outside the door (away from the audience), else the doorway.</summary>
    private static bool OutsidePoint(Vector3 door, Vector3 centre, out Vector3 point)
    {
        point = default;
        Vector3 outward = door - centre;
        outward.y = 0f;
        outward = outward.sqrMagnitude > 0.01f ? outward.normalized : Vector3.forward;
        float[] steps = { 1.4f, 0.8f, 0f };
        foreach (float s in steps)
            if (UnityEngine.AI.NavMesh.SamplePosition(door + outward * s, out UnityEngine.AI.NavMeshHit hit, 2f, UnityEngine.AI.NavMesh.AllAreas))
            {
                point = hit.position;
                return true;
            }
        return false;
    }

    private static float PathLength(UnityEngine.AI.NavMeshPath path)
    {
        Vector3[] c = path.corners;
        float length = 0f;
        for (int i = 1; i < c.Length; i++) length += Vector3.Distance(c[i - 1], c[i]);
        return length;
    }

    private static Vector3 Middle(Transform t)
    {
        Renderer[] rs = t.GetComponentsInChildren<Renderer>();
        if (rs.Length == 0) return t.position;
        Bounds b = rs[0].bounds;
        for (int i = 1; i < rs.Length; i++) b.Encapsulate(rs[i].bounds);
        return new Vector3(b.center.x, b.min.y, b.center.z);
    }

    private void End()
    {
        running = false;
        foreach (MapWalker w in ghosts) if (w != null) w.ServerHide();
        ghosts.Clear();
        waiting.Clear();
        walkingOut.Clear();
        if (audience != null) audience.ServerSetAway(false);
        Debug.Log("[Map Events] Film changed (or night over): the audience is back in its seats.", this);
    }

    private void Tick()
    {
        SendOutNext();
        TickWalkingOut();
        Players(players);
        for (int i = 0; i < players.Count; i++)
        {
            PlayerHealth p = players[i];
            if (p.IsDowned || !LooksAtAny(p)) continue;
            if (nextHit.TryGetValue(p, out float next) && Time.time < next) continue;
            bool first = !nextHit.ContainsKey(p) || Time.time - next > 3f;
            nextHit[p] = Time.time + 1f;
            if (T.filmGhostDamagePerSecond > 0f) p.TakeDamage(T.filmGhostDamagePerSecond);
            if (first) ServerShow(p, false, T.filmGhostLookLine);
        }
    }

    private bool LooksAtAny(PlayerHealth p)
    {
        foreach (MapWalker w in ghosts) if (w != null && w.IsOut && w.ServerIsLooking(p)) return true;
        return false;
    }
}
