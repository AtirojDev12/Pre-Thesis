using System.Collections.Generic;
using Mirror;
using UnityEngine;

/// <summary>
/// 23 Nov 2026 (Mr.k): MAP RULE 2 - lights out + the flashlight hunter (the security guard).
///   4 Dec 2026 (Mr.k): it walks at 01:30, 02:30 and 03:30 (MapRuleTuning.hunterStartMinutes),
///   30 in-game minutes each time (hunterMinutes). No longer tied to the VIP.
///   While it walks EVERY light is out (BuildingLightManager.SetPowerCut, so other flickers cannot
///   switch them back on); after it, the lights go back to how they were (03:00 blackout included).
///   Its beam spots you -> it runs at you -> it touches you = jumpscare + instant death.
///   It gives up when it has not seen you for a few seconds.
///   While the VIP is here (MatchDirector.WorldPaused) it stands still and catches nobody.
/// Numbers: MapRuleTuning (Map Rule 2). Walker role: "Hunter".
/// </summary>
public sealed class MapRuleHunter : MapEventBase
{
    public const string Role = "Hunter";

    private MapWalker hunter;
    private PlayerHealth target;
    private float lastSeen;
    private float nextLook;
    private int doneMask;          // 4 Dec: patrols already walked this match (bit per start time)
    private bool heldStill;        // 4 Dec: stopped for the VIP
    private int shownEnd = -1;     // client: status line already written for this end time
    private string shownLine = "";
    private MatchDirector startedFor;
    private readonly List<PlayerHealth> players = new List<PlayerHealth>();
    private readonly RaycastHit[] hits = new RaycastHit[16];

    // 4 Dec: every PC knows when it walks (status line on the Progression Bar).
    [SyncVar] private bool hunting;
    [SyncVar] private int endMinute;

    private static MapRuleHunter instance;

    /// <summary>Map Rule 2 is running right now (lights out, guard walking). Every machine.</summary>
    public static bool Active => instance != null && instance.hunting;

    private void Awake() => instance = this;

    private void OnDestroy()
    {
        if (instance == this) instance = null;
        ProgressionBar.SetLine(ProgressionBar.GuardLine, "");
    }

    private void Update()
    {
        if (IsServerSide) ServerUpdate();
        LocalStatus();
    }

    private void ServerUpdate()
    {
        MatchDirector match = MatchDirector.Instance;
        if (match != null && !ReferenceEquals(match, startedFor) && match.Phase == MatchPhase.PreShift)
        {
            startedFor = match;
            doneMask = 0;
            if (hunting) End();
        }

        if (hunting)
        {
            if (!NightRunning || NightMinutes >= endMinute) { End(); return; }
            if (MatchDirector.WorldPaused) { HoldStill(); return; } // the VIP is here: it waits
            if (heldStill)
            {
                heldStill = false;
                if (hunter != null) hunter.ServerRoam();
            }
            Tick();
            return;
        }

        if (!NightRunning || MatchDirector.WorldPaused) return;
        int now = NightMinutes;
        int[] starts = T.hunterStartMinutes;
        if (starts == null) return;
        for (int i = 0; i < starts.Length && i < 31; i++)
        {
            if ((doneMask & (1 << i)) != 0) continue;
            if (now < starts[i]) continue;
            doneMask |= 1 << i;                                     // passed (also when skipped by a clock jump)
            if (now < starts[i] + T.hunterMinutes) { Begin(starts[i] + T.hunterMinutes); return; }
        }
    }

    /// <summary>SERVER. 23 Nov: F1 dev cheat: lights out + the guard now (for one patrol).</summary>
    public void ServerDevStart() { if (IsServerSide && NightRunning && !hunting) Begin(NightMinutes + T.hunterMinutes); }

    /// <summary>SERVER. 23 Nov: F1 dev cheat: the patrol ends now (lights back).</summary>
    public void ServerDevEnd() { if (IsServerSide && hunting) End(); }

    private void Begin(int untilMinute)
    {
        if (startedFor == null) startedFor = MatchDirector.Instance;
        hunting = true;
        endMinute = untilMinute;
        if (BuildingLightManager.Instance != null) BuildingLightManager.Instance.SetPowerCut(true);
        hunter = MapWalker.ServerTake(Role);
        if (hunter != null)
        {
            hunter.ServerAppear(FarPoint(), MapWalker.Body.Guard); // 23 Nov: security guard ghost mockup
            hunter.ServerSetLight(true);
            hunter.ServerSetSpeed(T.hunterWalkSpeed);
            hunter.ServerRoam();
        }
        else Debug.LogWarning("[Map Rules] No free \"Hunter\" walker: run Tools > Pre-Thesis > One Step > Map Rules.", this);
        target = null;
        ServerShowAll(false, T.lightsOutLine);
        Debug.Log($"[Map Rules] Security guard patrol: lights out until {endMinute / 60:00}:{endMinute % 60:00}.", this);
    }

    private void End()
    {
        hunting = false;
        heldStill = false;
        if (hunter != null) hunter.ServerHide();
        hunter = null;
        target = null;
        if (BuildingLightManager.Instance != null) BuildingLightManager.Instance.SetPowerCut(false);
        if (NightRunning) ServerShowAll(false, T.lightsBackLine);
        Debug.Log("[Map Rules] The security guard's patrol is over. Power back.", this);
    }

    /// <summary>SERVER. 4 Dec: frozen while the VIP is here (stops chasing; walks on afterwards).</summary>
    private void HoldStill()
    {
        if (hunter == null || heldStill) return;
        heldStill = true;
        target = null;
        hunter.ServerSetSpeed(T.hunterWalkSpeed);
        hunter.ServerStop();
    }

    // ---- Client: status line ---------------------------------------------------------------

    private void LocalStatus()
    {
        bool show = hunting && MatchDirector.Instance != null && MatchDirector.Instance.InMatch;
        int end = show ? endMinute : -1;
        if (end == shownEnd) return; // the text only changes with the patrol
        shownEnd = end;
        shownLine = show ? T.hunterStatusLine.Replace("{time}", $"{endMinute / 60:00}:{endMinute % 60:00}") : "";
        ProgressionBar.SetLine(ProgressionBar.GuardLine, shownLine);
    }

    /// <summary>A NavMesh point far from every player (tries a few).</summary>
    private Vector3 FarPoint()
    {
        Players(players);
        Vector3 best = transform.position;
        float bestNear = -1f;
        for (int i = 0; i < 12; i++)
        {
            Vector3 p = MapNav.RandomPoint(transform.position);
            float near = float.MaxValue;
            foreach (PlayerHealth h in players) near = Mathf.Min(near, (h.transform.position - p).sqrMagnitude);
            if (near > bestNear) { bestNear = near; best = p; }
        }
        return best;
    }

    private void Tick()
    {
        if (hunter == null) return;

        // Catch.
        if (target != null)
        {
            if (!PlayerRegistry.IsHuntable(target)) { LoseTarget(); }
            else if (Flat(target.transform.position, hunter.transform.position) <= T.hunterCatchRange)
            {
                PlayerHealth caught = target;
                ServerShow(caught, true, null);
                caught.ServerKill("caught by the flashlight hunter");
                Debug.Log($"[Map Rules] The hunter caught {caught.name}.", this);
                LoseTarget();
                return;
            }
        }

        if (Time.time < nextLook) return;
        nextLook = Time.time + 0.15f;

        if (target != null)
        {
            if (CanSee(target, target != null)) lastSeen = Time.time;
            else if (Time.time - lastSeen > T.hunterGiveUpSeconds) LoseTarget();
            return;
        }

        Players(players);
        PlayerHealth spotted = null;
        float bestSqr = float.MaxValue;
        foreach (PlayerHealth p in players)
        {
            if (p.IsDowned || !CanSee(p, false)) continue;
            float sqr = (p.transform.position - hunter.transform.position).sqrMagnitude;
            if (sqr < bestSqr) { bestSqr = sqr; spotted = p; }
        }
        if (spotted == null) return;
        target = spotted;
        lastSeen = Time.time;
        hunter.ServerSetSpeed(T.hunterRunSpeed);
        hunter.ServerFollow(spotted.transform, 0.2f);
        ServerShow(spotted, false, T.hunterSpottedLine);
        Debug.Log($"[Map Rules] The hunter's beam spotted {spotted.name}.", this);
    }

    private void LoseTarget()
    {
        target = null;
        if (hunter == null) return;
        hunter.ServerSetSpeed(T.hunterWalkSpeed);
        hunter.ServerRoam();
    }

    /// <summary>In the beam (range + cone), nothing in between. Chasing = the cone is wider (it turns to you).</summary>
    private bool CanSee(PlayerHealth p, bool chasing)
    {
        Vector3 eye = hunter.Head;
        Vector3 chest = p.transform.position + Vector3.up * 1.1f;
        Vector3 to = chest - eye;
        float distance = to.magnitude;
        float range = chasing ? T.hunterBeamRange * 1.5f : T.hunterBeamRange;
        if (distance > range || distance < 0.05f) return false;
        if (!chasing && Vector3.Angle(hunter.transform.forward, to) > T.hunterBeamAngle) return false;
        int n = Physics.RaycastNonAlloc(eye, to / distance, hits, distance - 0.2f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < n; i++)
        {
            Collider c = hits[i].collider;
            if (c == null || c.transform.IsChildOf(hunter.transform)) continue;
            if (c.GetComponentInParent<PlayerHealth>() != null) continue; // players never hide each other
            return false;
        }
        return true;
    }

    private static float Flat(Vector3 a, Vector3 b) { a.y = 0f; b.y = 0f; return Vector3.Distance(a, b); }
}
