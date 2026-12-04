using System.Collections.Generic;
using Mirror;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// 23 Nov 2026 (Mr.k): MAP RULE 1 - hidden things.
///   Right after the VIP (Map Rule 3) is over (3 AM on), a few things hide around the
///   building, against walls, away from players. Find them and hit them (Left Click) with
///   the Bat (lobby shop) or the mop: they are driven out.
///   One that is not hit in time GETS IN and pesters until morning:
///     - it walks to a chore spot and blocks it for a short time, then moves on,
///     - every time you see it you lose a little sanity.
/// 4 Dec 2026 (Mr.k): easier to find. Fewer things with more time (tuning asset), hidden 8-30 m from
///   a player (not the farthest corner), a purple glow + giggle on each (MapWalker), a speech
///   bubble, and a status line with how many are left and the time (Progression Bar).
///   While the VIP is here (MatchDirector.WorldPaused) their timers wait.
/// Numbers: MapRuleTuning (Map Rule 1). Walker role: "Foreign" (one walker per thing).
/// </summary>
public sealed class MapRuleForeign : MapEventBase
{
    public const string Role = "Foreign";
    private const float BlockRadius = 2.5f;

    private sealed class Thing
    {
        public MapWalker walker;
        public bool pest;
        public double deadline;
        public ZoneChoreSpot spot;
        public float blockUntil;
        public bool blocking;
    }

    private enum State { Waiting, Running, Over }

    private State state;
    private readonly List<Thing> things = new List<Thing>();
    private readonly List<PlayerHealth> players = new List<PlayerHealth>();
    private readonly Dictionary<PlayerHealth, float> nextDrain = new Dictionary<PlayerHealth, float>();
    private static MapRuleForeign instance;

    // 4 Dec: every PC shows "N left, time" on the Progression Bar.
    [SyncVar] private int hiddenShown;
    [SyncVar] private double nextDeadline;
    private string shownLine = "";
    private int shownLeft = -1, shownSeconds = -1;

    /// <summary>Hidden things still to find (not hit, not in yet). SERVER / host.</summary>
    public static int HiddenLeft => instance != null ? instance.CountHidden() : 0;
    /// <summary>Things that got in. SERVER / host.</summary>
    public static int PestCount => instance != null ? instance.CountPests() : 0;

    private void Awake() => instance = this;
    private void OnDestroy()
    {
        if (instance == this) instance = null;
        ProgressionBar.SetLine(ProgressionBar.HiddenLine, "");
    }

    /// <summary>SERVER. A thing that got in stands at this chore spot: nobody can work on it.</summary>
    public static bool ServerBlocks(ZoneChoreSpot spot)
    {
        if (instance == null || spot == null) return false;
        foreach (Thing t in instance.things)
            if (t.pest && t.blocking && t.walker != null && t.walker.IsOut &&
                Flat(t.walker.transform.position, spot.transform.position) <= BlockRadius) return true;
        return false;
    }

    private void Update()
    {
        if (IsServerSide) ServerUpdate();
        LocalStatus();
    }

    private void ServerUpdate()
    {
        switch (state)
        {
            case State.Waiting:
                if (NightRunning && MapRuleVip.Instance != null && MapRuleVip.Instance.Finished) Begin();
                break;
            case State.Running:
                if (!NightRunning) { End(); break; }
                if (MatchDirector.WorldPaused) { WaitForVip(); break; } // 4 Dec: the VIP is here
                Tick();
                break;
        }
        SyncStatus();
    }

    /// <summary>SERVER. 4 Dec: the VIP stops everything: hidden things keep their time left.</summary>
    private void WaitForVip()
    {
        foreach (Thing t in things) if (!t.pest) t.deadline += Time.deltaTime;
    }

    /// <summary>SERVER. 4 Dec: how many are hidden and the soonest time, for the status line.</summary>
    private void SyncStatus()
    {
        int left = 0;
        double soonest = 0d;
        if (state == State.Running)
            foreach (Thing t in things)
            {
                if (t.pest || t.walker == null || !t.walker.IsOut) continue;
                left++;
                if (soonest <= 0d || t.deadline < soonest) soonest = t.deadline;
            }
        if (hiddenShown != left) hiddenShown = left;
        // Moved by WaitForVip every frame: only resend when it moved by half a second.
        if (System.Math.Abs(nextDeadline - soonest) > 0.5d) nextDeadline = soonest;
    }

    // ---- Client: status line ---------------------------------------------------------------

    private void LocalStatus()
    {
        bool show = hiddenShown > 0 && MatchDirector.Instance != null && MatchDirector.Instance.InMatch;
        int seconds = show ? Mathf.Max(0, Mathf.CeilToInt((float)(nextDeadline - Now))) : -1;
        if (show && MatchDirector.WorldPaused && shownSeconds >= 0) seconds = shownSeconds; // frozen for the VIP
        int left = show ? hiddenShown : -1;
        if (left == shownLeft && seconds == shownSeconds) return;
        shownLeft = left;
        shownSeconds = seconds;
        shownLine = show ? T.foreignStatusLine.Replace("{left}", left.ToString()).Replace("{time}", $"{seconds / 60}:{seconds % 60:00}") : "";
        ProgressionBar.SetLine(ProgressionBar.HiddenLine, shownLine);
    }

    /// <summary>SERVER. 23 Nov: F1 dev cheat: new hidden things now (without the VIP).</summary>
    public void ServerDevStart()
    {
        if (!IsServerSide || !NightRunning) return;
        if (state == State.Running) End();
        Begin();
    }

    /// <summary>SERVER. 23 Nov: F1 dev cheat: every hidden thing gets in now (pests).</summary>
    public void ServerDevAllIn()
    {
        if (!IsServerSide || state != State.Running) return;
        foreach (Thing t in things) if (!t.pest && t.walker != null && t.walker.IsOut) GetIn(t);
    }

    /// <summary>SERVER. 23 Nov: F1 dev cheat: remove every hidden thing and pest.</summary>
    public void ServerDevClear() { if (IsServerSide && state == State.Running) End(); }

    private void Begin()
    {
        state = State.Running;
        things.Clear();
        Players(players);
        for (int i = 0; i < T.foreignCount; i++)
        {
            MapWalker w = MapWalker.ServerTake(Role);
            if (w == null) break;
            Vector3 at = HidePoint(out float yaw);
            w.ServerAppear(at, MapWalker.Body.AnyGhost, yaw);
            w.ServerSetHittable(true);
            w.ServerSay(T.foreignBubble); // 4 Dec: easier to find
            w.ServerHit -= OnHit;
            w.ServerHit += OnHit;
            things.Add(new Thing { walker = w, deadline = Now + T.foreignSeconds });
        }
        if (things.Count > 0) ServerShowAll(false, T.foreignStartLine);
        Debug.Log($"[Map Rules] {things.Count} hidden things. {T.foreignSeconds:0} s each to hit them out.", this);
    }

    private void End()
    {
        state = State.Over;
        foreach (Thing t in things)
        {
            if (t.walker == null) continue;
            t.walker.ServerHit -= OnHit;
            t.walker.ServerHide();
        }
        things.Clear();
    }

    /// <summary>
    /// Against a wall (NavMesh edge), away from every player.
    /// 4 Dec: not the farthest corner any more: the first point between foreignMinPlayerDistance and
    /// foreignMaxPlayerDistance from the nearest player (and not next to another thing) wins.
    /// </summary>
    private Vector3 HidePoint(out float yaw)
    {
        Vector3 best = transform.position;
        Vector3 bestNormal = Vector3.forward;
        float bestNear = -1f;
        float want = T.foreignMinPlayerDistance * T.foreignMinPlayerDistance;
        float most = T.foreignMaxPlayerDistance > 0f ? T.foreignMaxPlayerDistance * T.foreignMaxPlayerDistance : float.MaxValue;
        for (int i = 0; i < 24; i++)
        {
            Vector3 p = MapNav.RandomPoint(transform.position);
            Vector3 normal = Vector3.forward;
            if (NavMesh.FindClosestEdge(p, out NavMeshHit edge, NavMesh.AllAreas) && edge.distance < 4f && MapNav.Inside(edge.position))
            {
                p = edge.position;
                normal = edge.normal;
            }
            float near = float.MaxValue;
            foreach (PlayerHealth h in players) near = Mathf.Min(near, (h.transform.position - p).sqrMagnitude);
            bool spread = true;
            foreach (Thing t in things) if (t.walker != null && (t.walker.transform.position - p).sqrMagnitude < want) spread = false;
            bool good = near >= want && near <= most && spread;
            if (good) { best = p; bestNormal = normal; break; }
            float score = spread ? near : near * 0.25f; // no good point: the farthest, apart from the others
            if (score > bestNear) { bestNear = score; best = p; bestNormal = normal; }
        }
        // Faces the wall (hiding): the edge normal points away from the wall.
        Vector3 face = -bestNormal;
        face.y = 0f;
        yaw = face.sqrMagnitude > 0.01f ? Quaternion.LookRotation(face.normalized).eulerAngles.y : Random.Range(0f, 360f);
        return best;
    }

    private void OnHit(MapWalker walker, GameObject who)
    {
        foreach (Thing t in things)
        {
            if (t.walker != walker || t.pest) continue;
            walker.ServerHit -= OnHit;
            walker.ServerHide();
            t.walker = null;
            if (who != null && who.TryGetComponent(out PlayerHealth p)) ServerShow(p, false, T.foreignOutLine);
            Debug.Log($"[Map Rules] A hidden thing was driven out by {(who != null ? who.name : "?")}.", this);
            return;
        }
    }

    private void Tick()
    {
        foreach (Thing t in things)
        {
            if (t.walker == null || !t.walker.IsOut) continue;
            if (!t.pest) { if (Now >= t.deadline) GetIn(t); continue; }
            Pester(t);
        }
        DrainOnSight();
    }

    private void GetIn(Thing t)
    {
        t.pest = true;
        t.walker.ServerSetHittable(false);
        t.walker.ServerSay("");
        t.walker.ServerSetSpeed(T.pestSpeed);
        t.walker.ServerSetLookReports(T.pestSightAngle, 30f);
        NextSpot(t);
        ServerShowAll(false, T.foreignInLine);
        Debug.Log("[Map Rules] A hidden thing got in. It pesters until morning.", this);
    }

    private void NextSpot(Thing t)
    {
        t.blocking = false;
        var spots = new List<ZoneChoreSpot>();
        foreach (ZoneChoreSpot s in ZoneChoreSpot.All) if (s != null && s != t.spot) spots.Add(s);
        t.spot = spots.Count > 0 ? spots[Random.Range(0, spots.Count)] : null;
        if (t.spot != null) t.walker.ServerGoTo(t.spot.transform.position);
        else t.walker.ServerRoam();
    }

    private void Pester(Thing t)
    {
        if (t.spot == null) return;
        if (!t.blocking)
        {
            if (Flat(t.walker.transform.position, t.spot.transform.position) <= BlockRadius * 0.8f)
            {
                t.blocking = true;
                t.blockUntil = Time.time + T.pestBlockSeconds;
                t.walker.ServerStop();
                t.walker.ServerSay(T.pestBlockLine);
            }
        }
        else if (Time.time >= t.blockUntil)
        {
            t.walker.ServerSay("");
            NextSpot(t);
        }
    }

    private void DrainOnSight()
    {
        if (T.pestSanityOnSight <= 0f) return;
        Players(players);
        foreach (PlayerHealth p in players)
        {
            if (nextDrain.TryGetValue(p, out float next) && Time.time < next) continue;
            foreach (Thing t in things)
            {
                if (!t.pest || t.walker == null || !t.walker.IsOut || !t.walker.ServerIsLooking(p)) continue;
                nextDrain[p] = Time.time + T.pestSightCooldown;
                if (p.TryGetComponent(out PlayerSanity s)) s.ServerDrain(T.pestSanityOnSight, "saw a thing that got in");
                break;
            }
        }
    }

    private int CountHidden() { int n = 0; foreach (Thing t in things) if (!t.pest && t.walker != null && t.walker.IsOut) n++; return n; }
    private int CountPests() { int n = 0; foreach (Thing t in things) if (t.pest && t.walker != null && t.walker.IsOut) n++; return n; }

    private static float Flat(Vector3 a, Vector3 b) { a.y = 0f; b.y = 0f; return Vector3.Distance(a, b); }
}
