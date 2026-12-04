using System;
using System.Collections.Generic;
using Mirror;
using TMPro;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.InputSystem;

/// <summary>
/// 23 Nov 2026 (Mr.k): ONE walking NPC for the map rules and map events
/// (film ghost, toilet ghosts, VIP guest, flashlight hunter, foreign things).
///
/// A scene object (made by Tools > Pre-Thesis > One Step > Map Rules), hidden until a
/// controller calls it, so nothing has to be registered as a spawnable prefab.
/// The body is the NPC ghost model (CustomerModels.asset, Ghost Models list):
///   female = the "F..." model, male = the first "M..." model.
///
/// What a controller can ask (SERVER): appear / hide, walk to a point, roam the whole
/// map, follow a player, stand still, say a line (speech bubble), carry a flashlight,
/// be pressed with E (prompt), be hit with the Bat or the mop, and report who looks at it.
///
/// SERVER AUTHORITY: movement runs on the server only. Clients get position + facing
/// through SyncVars and smooth it. Look reports and hits come from each player's own PC
/// and are checked again on the server (distance).
/// </summary>
[DisallowMultipleComponent]
public sealed class MapWalker : InteractableBase
{
    // 23 Nov: Guard = the flashlight hunter (security guard ghost), Vip = the VIP guest ghost.
    // Both are MOCKUP bodies (MapMockups), not the NPC ghost models.
    // 4 Dec: Human = a human customer NPC model (CustomerJourney), picked by the model seed.
    public enum Body : byte { None = 0, Female = 1, Male = 2, AnyGhost = 3, Guard = 4, Vip = 5, Human = 6 }

    [Tooltip("Which controller uses this walker (set by the setup tool). Example: VIP, Hunter, Foreign.")]
    [SerializeField] private string role = "";
    [SerializeField, Min(0.1f)] private float defaultSpeed = 2.2f;

    // Server writes, everyone reads.
    [SyncVar(hook = nameof(OnOutChanged))] private bool isOut;
    [SyncVar] private Vector3 netPosition;
    [SyncVar] private float netYaw;
    [SyncVar(hook = nameof(OnBodyChanged))] private Body body;
    [SyncVar(hook = nameof(OnSeedChanged))] private uint modelSeed; // 23 Nov: AnyGhost with this seed (0 = its netId)
    [SyncVar] private string bubble = "";
    [SyncVar] private bool lightOn;
    [SyncVar] private bool interactable;
    [SyncVar] private string prompt = "";
    [SyncVar] private bool hittable;
    [SyncVar] private float lookAngle;      // 0 = nobody reports looking at it
    [SyncVar] private float lookDistance = 20f;
    [SyncVar(hook = nameof(OnSeatedChanged))] private bool seatedLook; // 23 Nov: mockup "Seated" pose (VIP)
    // 4 Dec: a counter customer (CustomerJourney): steers around things and players; a human is solid
    // and pushes players back, walking through a ghost costs sanity + health.
    [SyncVar] private bool customer;

    public static readonly List<MapWalker> All = new List<MapWalker>();

    /// <summary>SERVER. Someone pressed E on it (while it allows that).</summary>
    public event Action<MapWalker, GameObject> ServerInteracted;
    /// <summary>SERVER. Someone hit it with the Bat or the mop (while it allows that).</summary>
    public event Action<MapWalker, GameObject> ServerHit;

    public string Role => role;
    public bool IsOut => isOut;
    public bool Reserved { get; set; }

    private enum Mode { Idle, GoTo, Roam, Follow }

    // Server only.
    private Mode mode;
    private float speed;
    private Vector3 goal;
    private Transform follow;
    private float followStop = 1.6f;
    private float nextPath, nextSync, nextPick;
    private Vector3 roamCheckPos;   // 30 Nov: roam progress check
    private float roamCheckAt;
    private NavMeshPath path;
    private Vector3[] corners = new Vector3[16];
    private int cornerCount, cornerIndex;
    private readonly Dictionary<uint, double> lookingSince = new Dictionary<uint, double>();

    // Client only.
    private CustomerModelVisual visual;
    private GameObject fallback;
    private GameObject mockup;   // 23 Nov: Guard / VIP mockup body (also kept in fallback)
    private Transform bobPart;
    private Body builtBody = (Body)255;
    private uint builtSeed;
    private Light torch;
    private Canvas bubbleCanvas;
    private TMP_Text bubbleText;
    private Vector3 lastPos;
    private bool walkingShown;
    private float lookTimer;
    private bool lookSent;
    private float lookSentAt = -99f;
    private CapsuleCollider pressCollider;

    private static double Now => NetworkMode.IsOffline ? Time.timeAsDouble : NetworkTime.time;
    private const double LookReportLife = 1.2;

    // ---- Lifetime ------------------------------------------------------------------------

    protected override void Awake()
    {
        base.Awake();
        path = new NavMeshPath();
        speed = defaultSpeed;
        pressCollider = GetComponent<CapsuleCollider>();
        if (pressCollider == null)
        {
            pressCollider = gameObject.AddComponent<CapsuleCollider>();
            pressCollider.radius = 0.35f;
            pressCollider.height = 1.8f;
            pressCollider.center = new Vector3(0f, 0.9f, 0f);
        }
        pressCollider.enabled = false;
    }

    private void OnEnable() { if (!All.Contains(this)) All.Add(this); }
    private void OnDisable() => All.Remove(this);

    public override void OnStartClient()
    {
        base.OnStartClient();
        if (isOut) transform.SetPositionAndRotation(netPosition, Quaternion.Euler(0f, netYaw, 0f));
        ApplyLook();
    }

    /// <summary>SERVER. A free walker of this role (not out, not taken), or null.</summary>
    public static MapWalker ServerTake(string role)
    {
        foreach (MapWalker w in All)
            if (w != null && w.role == role && !w.Reserved && !w.isOut && NetworkMode.HasServerAuthority(w))
            {
                w.Reserved = true;
                return w;
            }
        return null;
    }

    /// <summary>Every walker of this role (for counting / the setup tool).</summary>
    public static int Count(string role)
    {
        int n = 0;
        foreach (MapWalker w in All) if (w != null && w.role == role) n++;
        return n;
    }

    // ---- Server API -----------------------------------------------------------------------

    /// <summary>SERVER. Appear standing at a point (moved onto the NavMesh when one is near).</summary>
    public void ServerAppear(Vector3 at, Body look, float yaw = 0f)
    {
        if (!NetworkMode.HasServerAuthority(this)) return;
        if (NavMesh.SamplePosition(at, out NavMeshHit hit, 6f, NavMesh.AllAreas)) at = hit.position;
        transform.SetPositionAndRotation(at, Quaternion.Euler(0f, yaw, 0f));
        netPosition = at;
        netYaw = yaw;
        body = look;
        modelSeed = 0;
        seatedLook = false;
        mode = Mode.Idle;
        follow = null;
        speed = defaultSpeed;
        cornerCount = 0;
        isOut = true;
        ApplyLook();
    }

    /// <summary>SERVER. Go away (hidden, free for its controller again).</summary>
    public void ServerHide()
    {
        if (!NetworkMode.HasServerAuthority(this)) return;
        isOut = false;
        bubble = "";
        lightOn = false;
        interactable = false;
        prompt = "";
        hittable = false;
        lookAngle = 0f;
        seatedLook = false;
        mode = Mode.Idle;
        follow = null;
        lookingSince.Clear();
        customer = false;
        doorStuck = goingDirect = false;
        lookAt = null;
        lastNote = null;
        stuckPlayer = null;
        doorAhead = openedDoor = null;
        ghostInside.Clear();
        pushReadyAt.Clear();
        Reserved = false;
        ApplyLook();
    }

    /// <summary>SERVER. 4 Dec: this walker is a counter customer (see the <see cref="customer"/> field).</summary>
    public void ServerSetCustomer(bool on)
    {
        if (!NetworkMode.HasServerAuthority(this)) return;
        customer = on;
        scan8 = false;
        if (!on) { ghostInside.Clear(); pushReadyAt.Clear(); }
    }

    /// <summary>
    /// SERVER. 4 Dec: walking to the screen room: every 0.3 s it casts rays in 8 directions (front, back,
    /// left, right and the 4 diagonals) and walks the free one that gets closest to where it is going.
    /// </summary>
    public void ServerSetScan(bool on) { scan8 = on; scanDir = Vector3.zero; }
    private bool scan8;
    private Vector3 scanDir;
    private Vector3 scanEnd;
    private float nextScan;

    /// <summary>SERVER. Stand exactly here, facing <paramref name="yaw"/> (no NavMesh snap: a seat, a booth).</summary>
    public void ServerPlaceAt(Vector3 at, float yaw)
    {
        if (!NetworkMode.HasServerAuthority(this)) return;
        mode = Mode.Idle;
        follow = null;
        transform.SetPositionAndRotation(at, Quaternion.Euler(0f, yaw, 0f));
        netPosition = at;
        netYaw = yaw;
    }

    /// <summary>SERVER. 23 Nov: this exact ghost model (AnyGhost body), e.g. the same one as an audience member.</summary>
    public void ServerSetModelSeed(uint seed)
    {
        if (!NetworkMode.HasServerAuthority(this) || modelSeed == seed) return;
        modelSeed = seed;
        ApplyLook();
    }

    /// <summary>SERVER. 23 Nov: the mockup body sits (VIP on its seat) or stands.</summary>
    public void ServerSetSeated(bool seated)
    {
        if (!NetworkMode.HasServerAuthority(this) || seatedLook == seated) return;
        seatedLook = seated;
        MapMockups.SetSeated(mockup, seated);
    }

    public void ServerSetSpeed(float metresPerSecond) => speed = Mathf.Max(0.1f, metresPerSecond);
    public void ServerStop() { mode = Mode.Idle; follow = null; }
    public void ServerGoTo(Vector3 point) { mode = Mode.GoTo; goal = point; follow = null; nextPath = 0f; goingDirect = false; lookAt = null; }

    /// <summary>
    /// SERVER. 4 Dec: once it stands at its goal it turns (smoothly) to look at this point (null = no turn).
    /// A customer in a line looks at the counter, not at where it came from.
    /// </summary>
    public void ServerSetLookAt(Vector3? point) => lookAt = point;
    private Vector3? lookAt;

    /// <summary>SERVER. Degrees between where it faces and <paramref name="dir"/> (flat).</summary>
    public float ServerAngleTo(Vector3 dir)
    {
        dir.y = 0f;
        Vector3 f = transform.forward;
        f.y = 0f;
        return dir.sqrMagnitude < 0.0001f || f.sqrMagnitude < 0.0001f ? 0f : Vector3.Angle(f, dir);
    }
    public void ServerRoam()
    {
        mode = Mode.Roam;
        follow = null;
        goal = MapNav.RandomPoint(transform.position);
        nextPath = 0f;
        roamCheckPos = transform.position;
        roamCheckAt = Time.time + 3f;
    }
    public void ServerFollow(Transform target, float stopDistance) { mode = Mode.Follow; follow = target; followStop = stopDistance; nextPath = 0f; }
    public void ServerSay(string line) => bubble = line ?? "";
    public void ServerSetLight(bool on) => lightOn = on;
    public void ServerSetPress(string text) { prompt = text ?? ""; interactable = !string.IsNullOrEmpty(text); }
    public void ServerSetHittable(bool on) => hittable = on;
    public void ServerSetLookReports(float angle, float distance) { lookAngle = Mathf.Max(0f, angle); lookDistance = Mathf.Max(1f, distance); }

    /// <summary>SERVER. Reached the GoTo point (flat distance).</summary>
    public bool ServerArrived(float within = 0.6f) => FlatDistance(transform.position, goal) <= within;

    /// <summary>Head height point (for looks, beams and bubbles).</summary>
    public Vector3 Head => transform.position + Vector3.up * 1.6f;

    /// <summary>SERVER. Did this player report "I am looking at it" just now?</summary>
    public bool ServerIsLooking(PlayerHealth player)
    {
        if (player == null) return false;
        uint id = NetworkMode.IsOffline ? 1u : player.netId;
        return lookingSince.TryGetValue(id, out double at) && Now - at <= LookReportLife;
    }

    // ---- E press (InteractableBase) -----------------------------------------------------

    public override string GetInteractionPrompt() => prompt;
    public override bool CanInteract() => isOut && interactable && base.CanInteract();

    protected override void OnInteracted(GameObject interactor)
    {
        if (isOut && interactable) ServerInteracted?.Invoke(this, interactor);
    }

    // ---- Every frame ------------------------------------------------------------------------

    private void Update()
    {
        bool server = NetworkMode.HasServerAuthority(this);
        // 4 Dec: while the VIP is here every other walker stands still (MatchDirector.WorldPaused).
        bool frozen = MatchDirector.WorldPaused && role != MapRuleVip.Role;
        if (server && isOut && !frozen) ServerTick();
        if (!server && isOut) ClientSmooth();
        if (isOut) LocalTick();
        if (isOut || finderGlow != null) UpdateFinder(); // 4 Dec: also switches the glow off when it hides
        bool press = isOut && interactable;
        if (pressCollider != null && pressCollider.enabled != press) pressCollider.enabled = press;
        // 4 Dec: a human customer has a solid body (players bump into it). Ghosts stay see-through.
        bool solid = isOut && customer && body == Body.Human;
        if (solid && blocker == null) MakeBlocker();
        if (blocker != null && blocker.enabled != solid) blocker.enabled = solid;
    }

    // ---- 4 Dec: customers: solid humans, steering, touching players ---------------------------

    private CapsuleCollider blocker;
    private readonly List<uint> ghostInside = new List<uint>();             // players standing inside this ghost now
    private readonly List<(uint id, float at)> pushReadyAt = new List<(uint, float)>();
    private Vector3 steerDir;
    private float steerUntil, blockedFor;
    private static readonly RaycastHit[] probeHits = new RaycastHit[12];

    private void MakeBlocker()
    {
        var go = new GameObject("Body Blocker (human customer)");
        go.transform.SetParent(transform, false);
        go.layer = 2; // Ignore Raycast: the E ray, floor checks and the customers' own look-ahead pass through it
        blocker = go.AddComponent<CapsuleCollider>();
        blocker.radius = 0.28f;
        blocker.height = 1.7f;
        blocker.center = new Vector3(0f, 0.85f, 0f);
        Rigidbody rb = go.AddComponent<Rigidbody>();
        rb.isKinematic = true; // moved by the walker; pushes players instead of letting them pass
        rb.useGravity = false;
        blocker.enabled = false;
    }

    /// <summary>SERVER. Players touching this customer: ghost = sanity + health once per pass, human = pushed back.</summary>
    private void ServerContacts()
    {
        MapRuleTuning t = MapRuleTuning.Current;
        Vector3 pos = transform.position;
        bool ghost = body != Body.Human;
        IReadOnlyList<PlayerHealth> players = PlayerRegistry.All;
        for (int i = 0; i < players.Count; i++)
        {
            PlayerHealth p = players[i];
            if (p == null || p.IsDead || p.IsDowned || !PlayerRegistry.IsInRound(p)) continue;
            Vector3 d = p.transform.position - pos;
            if (Mathf.Abs(d.y) > 1.5f) continue; // another floor
            d.y = 0f;
            float dist = d.magnitude;
            uint id = NetworkMode.IsOffline ? 1u : p.netId;
            if (ghost)
            {
                bool inside = dist < 0.45f;
                if (inside && !ghostInside.Contains(id))
                {
                    ghostInside.Add(id);
                    if (t.ghostTouchHealth > 0f) p.TakeDamage(t.ghostTouchHealth);
                    if (t.ghostTouchSanity > 0f && p.TryGetComponent(out PlayerSanity sanity))
                        sanity.ServerDrain(t.ghostTouchSanity, "walked through a ghost customer", false);
                }
                else if (!inside && dist > 1f) ghostInside.Remove(id);
                continue;
            }
            if (dist > 0.75f || Time.time < PushReady(id)) continue;
            SetPushReady(id, Time.time + 0.8f);
            Vector3 dir = dist > 0.01f ? d / dist : -transform.forward;
            Knock(p, dir * t.humanPushSpeed, t.humanPushSeconds);
        }
    }

    private float PushReady(uint id)
    {
        foreach ((uint who, float at) in pushReadyAt) if (who == id) return at;
        return 0f;
    }

    private void SetPushReady(uint id, float at)
    {
        for (int i = 0; i < pushReadyAt.Count; i++)
            if (pushReadyAt[i].id == id) { pushReadyAt[i] = (id, at); return; }
        pushReadyAt.Add((id, at));
    }

    private void Knock(PlayerHealth p, Vector3 velocity, float seconds)
    {
        if (NetworkMode.IsOffline || p.isLocalPlayer)
        {
            if (p.TryGetComponent(out PlayerMovement move)) move.LocalKnockback(velocity, seconds);
            return;
        }
        if (p.connectionToClient != null) TargetKnockback(p.connectionToClient, velocity, seconds);
    }

    [TargetRpc]
    private void TargetKnockback(NetworkConnectionToClient target, Vector3 velocity, float seconds)
    {
        PlayerHealth me = PlayerHealth.LocalInstance;
        if (me != null && me.TryGetComponent(out PlayerMovement move)) move.LocalKnockback(velocity, seconds);
    }

    /// <summary>
    /// SERVER. Which way to step: around players in front, and around things straight ahead (it also looks
    /// a little left and right so it does not brush past them). Zero = boxed in: wait a moment.
    /// </summary>
    /// <summary>
    /// 5 Dec (Mr.k's rule, walking to the screen room only): every 0.3 s, 8 rays - front, back, left, right
    /// and the 4 diagonals. "Front" = toward the next path corner.
    ///   Front free  = walk the path as it is (this is how it walked out through the gap in the first version).
    ///   Front blocked = the free ray whose end is nearest the corner wins; it walks that way to the ray's end,
    ///   and the path is made again from there (re-planned every 0.5 s).
    ///   No ray free = wait (1.5 s at most, then push on).
    /// </summary>
    private Vector3 Scan8(Vector3 toward, Vector3 target)
    {
        Vector3 pos = transform.position;
        if (Time.time >= nextScan)
        {
            nextScan = Time.time + 0.3f;
            float reach = Mathf.Max(1f, MapRuleTuning.Current.customerLookAhead);
            float ahead = Mathf.Min(reach, FlatDistance(pos, target) + 0.05f);
            if (!Blocked(toward, ahead))
            {
                scanDir = Vector3.zero; // front free: follow the path
                blockedFor = 0f;
            }
            else
            {
                Vector3 best = Vector3.zero;
                float bestScore = float.MaxValue;
                for (int k = 1; k < 8; k++)
                {
                    Vector3 dir = Quaternion.Euler(0f, k * 45f, 0f) * toward;
                    if (Blocked(dir, reach)) continue;
                    float score = FlatDistance(pos + dir * reach, target);
                    if (score < bestScore) { bestScore = score; best = dir; }
                }
                if (best == Vector3.zero)
                {
                    blockedFor += 0.3f;
                    if (blockedFor < 1.5f) return Vector3.zero; // boxed in: wait a moment
                    best = toward; // boxed in too long: push on (never stuck for ever)
                }
                else blockedFor = 0f;
                scanDir = best;
                scanEnd = pos + best * reach;
            }
        }
        if (scanDir != Vector3.zero && FlatDistance(pos, scanEnd) < 0.1f) scanDir = Vector3.zero; // at the ray's end: back to the path
        return AroundPeople(scanDir != Vector3.zero ? scanDir : toward);
    }

    /// <summary>Step aside from players in front and keep off other customers (no walking through each other).</summary>
    private Vector3 AroundPeople(Vector3 dir)
    {
        MapRuleTuning t = MapRuleTuning.Current;
        Vector3 pos = transform.position;
        Vector3 right = Vector3.Cross(Vector3.up, dir);
        Vector3 push = Vector3.zero;
        IReadOnlyList<PlayerHealth> players = PlayerRegistry.All;
        for (int i = 0; i < players.Count; i++)
        {
            PlayerHealth p = players[i];
            if (p == null || p.IsDead) continue;
            Vector3 d = p.transform.position - pos;
            if (Mathf.Abs(d.y) > 1.5f) continue;
            d.y = 0f;
            float dist = d.magnitude;
            if (dist < 0.01f || dist > t.customerAvoidPlayer || Vector3.Dot(d / dist, dir) < 0.2f) continue;
            push += right * (Vector3.Dot(d, right) >= 0f ? -1f : 1f) * (1.6f * (1f - dist / t.customerAvoidPlayer));
        }
        foreach (MapWalker w in All)
        {
            if (w == null || w == this || !w.isOut || !w.customer || w.mode == Mode.Idle) continue; // seated ones stay put
            Vector3 d = w.transform.position - pos;
            if (Mathf.Abs(d.y) > 1.5f) continue;
            d.y = 0f;
            float dist = d.magnitude;
            if (dist > 0.8f) continue;
            if (dist < 0.01f) { push += right; continue; }
            bool sameWay = Vector3.Dot(w.transform.forward, dir) > 0.3f;
            if (dist < 0.55f && sameWay && Vector3.Dot(d / dist, dir) > 0.7f) return Vector3.zero; // walking ahead of us: let it go first
            if (!sameWay && Vector3.Dot(d / dist, dir) > 0.5f) push += right * 0.8f;                 // coming at us: both keep right
            push -= d / dist * (0.8f - dist) * 2f;                                       // keep apart
        }
        return push == Vector3.zero ? dir : (dir + push).normalized;
    }

    private Vector3 Steer(Vector3 dir)
    {
        MapRuleTuning t = MapRuleTuning.Current;

        // 1. Step aside from players in front, keep off other customers (4 Dec).
        dir = AroundPeople(dir);
        if (dir == Vector3.zero) return Vector3.zero;

        // 2. Keep a side step a short moment (no zig-zag every frame).
        if (Time.time < steerUntil && !Blocked(steerDir, t.customerLookAhead)) return steerDir;

        // 3. Something straight ahead: try a little, then more, to each side.
        if (Blocked(dir, t.customerLookAhead))
        {
            float[] tries = { 35f, -35f, 70f, -70f, 100f, -100f };
            foreach (float a in tries)
            {
                Vector3 d2 = Quaternion.Euler(0f, a, 0f) * dir;
                if (Blocked(d2, t.customerLookAhead)) continue;
                steerDir = d2;
                steerUntil = Time.time + 0.3f;
                blockedFor = 0f;
                return d2;
            }
            blockedFor += Time.deltaTime;
            return blockedFor > 1.5f ? dir : Vector3.zero; // boxed in: wait, then push on (never stuck forever)
        }
        blockedFor = 0f;

        // 4. Free ahead, but brushing something on one side: lean away from it.
        bool leftHit = Blocked(Quaternion.Euler(0f, -25f, 0f) * dir, t.customerLookAhead * 0.7f);
        bool rightHit = Blocked(Quaternion.Euler(0f, 25f, 0f) * dir, t.customerLookAhead * 0.7f);
        if (leftHit != rightHit) dir = Quaternion.Euler(0f, leftHit ? 15f : -15f, 0f) * dir;
        return dir;
    }

    /// <summary>Is there a solid thing (not the floor, a player, a customer or a seat cushion) within <paramref name="distance"/>?</summary>
    private bool Blocked(Vector3 dir, float distance)
    {
        Vector3 pos = transform.position;
        for (int h = 0; h < 2; h++)
        {
            Vector3 from = pos + Vector3.up * (h == 0 ? 0.45f : 1.2f);
            int count = Physics.SphereCastNonAlloc(from, 0.2f, dir, probeHits, distance, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < count; i++)
            {
                RaycastHit hit = probeHits[i];
                if (hit.collider == null || hit.distance <= 0f) continue;  // already touching it: do not freeze inside
                if (hit.normal.y > 0.6f) continue;                          // floor / a step: walkable
                Transform tr = hit.collider.transform;
                if (tr.IsChildOf(transform)) continue;
                if (tr.GetComponentInParent<SlidingDoor>() != null || tr.GetComponentInParent<SwingDoor>() != null) continue; // doors: the planner opens them / ghosts pass
                if (tr.GetComponentInParent<PlayerHealth>() != null || tr.GetComponentInParent<MapWalker>() != null ||
                    tr.GetComponentInParent<CustomerModelVisual>() != null || tr.GetComponentInParent<CinemaSeat>() != null) continue;
                return true;
            }
        }
        return false;
    }

    private void ServerTick()
    {
        switch (mode)
        {
            case Mode.GoTo: Move(goal); break;
            case Mode.Roam:
                // 30 Nov fix (clip): a roamer whose goal could not be reached stood still forever (it only
                // picked a new goal on arrival). No progress for 3 s = pick a new goal.
                if (Time.time >= roamCheckAt)
                {
                    bool noProgress = FlatDistance(transform.position, roamCheckPos) < 0.3f;
                    roamCheckPos = transform.position;
                    roamCheckAt = Time.time + 3f;
                    if (noProgress) { goal = transform.position; nextPick = 0f; } // forces the pick below
                }
                if (FlatDistance(transform.position, goal) < 1f && Time.time >= nextPick)
                {
                    nextPick = Time.time + 0.5f; // a failed pick (stays put) is not retried every frame
                    goal = MapNav.RandomPoint(transform.position);
                }
                Move(goal);
                break;
            case Mode.Follow:
                if (follow == null) { mode = Mode.Idle; break; }
                if (FlatDistance(transform.position, follow.position) > followStop) Move(follow.position);
                else Face(follow.position);
                break;
        }
        if (customer) { ServerContacts(); ShutOpenedDoor(); } // 4 Dec
        if (Time.time >= nextSync)
        {
            nextSync = Time.time + 0.05f;
            netPosition = transform.position;
            netYaw = transform.eulerAngles.y;
        }
    }

    private void Move(Vector3 to)
    {
        // Follow the NavMesh when there is one (no walking through walls), else straight.
        if (Time.time >= nextPath)
        {
            // 4 Dec: customers look for the best way again every 0.5 s (doors, players in the way).
            nextPath = Time.time + (customer ? 0.5f : 0.4f);
            if (customer) PlanCustomer(to);
            else Plan(to);
        }
        if (customer && doorStuck)
        {
            // 4 Dec: the way is shut. Walk to the nearest player and ask (the bubble), then wait there.
            if (stuckPlayer == null) return;
            if (FlatDistance(transform.position, stuckPlayer.transform.position) < 1.7f) { Face(stuckPlayer.transform.position); return; }
            to = stuckPlayer.transform.position;
        }
        if (customer && !doorStuck) OpenDoorAhead();
        // 4 Dec: standing at the goal: turn to look where it was told (smooth), do not walk on the spot.
        if (lookAt.HasValue && FlatDistance(transform.position, to) < 0.08f) { Face(lookAt.Value); return; }

        Vector3 next = to;
        if (cornerCount > 0 && !goingDirect)
        {
            AdvanceCorners();
            next = corners[Mathf.Clamp(cornerIndex, 0, cornerCount - 1)];
            // 4 Dec: the path ends before the goal (a seat inside a row is off the NavMesh): the last bit is straight.
            if (customer && !doorStuck && cornerIndex >= cornerCount - 1 && FlatDistance(transform.position, next) < 0.35f
                && FlatDistance(next, to) > 0.25f) goingDirect = true;
        }
        if (goingDirect)
        {
            Vector3 straight = Vector3.MoveTowards(transform.position, to, speed * Time.deltaTime);
            Face(straight);
            transform.position = straight;
            return;
        }
        Vector3 step = Vector3.MoveTowards(transform.position, next, speed * Time.deltaTime);
        // 4 Dec: customers go around things in the way and around players.
        Vector3 flat = next - transform.position;
        flat.y = 0f;
        if (customer && flat.sqrMagnitude > 0.0025f)
        {
            Vector3 dir = scan8 ? Scan8(flat.normalized, next) : Steer(flat.normalized);
            if (dir == Vector3.zero) { Face(next); return; } // boxed in: wait a moment
            step = transform.position + dir * Mathf.Min(speed * Time.deltaTime, flat.magnitude + 0.05f);
        }
        // 23 Nov fix: always on the walkable floor. Before, a ghost with no path (or between two far path
        // corners on stairs) walked in a straight line through the air.
        if (NavMesh.SamplePosition(step, out NavMeshHit onFloor, 1.2f, NavMesh.AllAreas)) step = onFloor.position;
        else if (cornerCount == 0) return; // off the NavMesh and no path: do not float away
        Face(step);
        transform.position = step;
    }

    /// <summary>The NavMesh path from here to <paramref name="to"/> into the corner list (the old way).</summary>
    private void Plan(Vector3 to)
    {
        cornerCount = 0;
        cornerIndex = 0;
        if (CalcPath(transform.position, to, path) == NavMeshPathStatus.PathInvalid) return;
        TakeCorners(path);
    }

    private NavMeshPathStatus CalcPath(Vector3 fromPoint, Vector3 to, NavMeshPath into)
    {
        if (NavMesh.SamplePosition(fromPoint, out NavMeshHit from, 2f, NavMesh.AllAreas)
            && NavMesh.SamplePosition(to, out NavMeshHit end, 3f, NavMesh.AllAreas)
            && NavMesh.CalculatePath(from.position, end.position, NavMesh.AllAreas, into))
            return into.status;
        return NavMeshPathStatus.PathInvalid;
    }

    private void TakeCorners(NavMeshPath from)
    {
        cornerCount = from.GetCornersNonAlloc(corners);
        if (cornerCount == corners.Length) { corners = new Vector3[corners.Length * 2]; cornerCount = from.GetCornersNonAlloc(corners); }
        cornerIndex = cornerCount > 1 ? 1 : 0;
    }

    /// <summary>
    /// Next corner when this one is reached, already passed, or (customers) a player stands on it.
    /// 4 Dec fix: a customer pushed aside could miss a corner by a little and walk round it in circles.
    /// </summary>
    private void AdvanceCorners()
    {
        float reach = customer ? 0.6f : 0.3f;
        while (cornerIndex < cornerCount - 1)
        {
            Vector3 c = corners[cornerIndex];
            bool reached = FlatDistance(transform.position, c) < reach;
            bool passed = customer && cornerIndex > 0 && Vector3.Dot(Flat(c - transform.position), Flat(c - corners[cornerIndex - 1])) < 0f;
            bool taken = customer && PlayerNear(c, 0.6f);
            if (!reached && !passed && !taken) break;
            cornerIndex++;
        }
    }

    private static Vector3 Flat(Vector3 v) { v.y = 0f; return v; }

    private static bool PlayerNear(Vector3 point, float radius)
    {
        IReadOnlyList<PlayerHealth> players = PlayerRegistry.All;
        for (int i = 0; i < players.Count; i++)
            if (players[i] != null && !players[i].IsDead && FlatDistance(players[i].transform.position, point) < radius
                && Mathf.Abs(players[i].transform.position.y - point.y) < 1.5f) return true;
        return false;
    }

    // ---- 4 Dec: customers and doors -------------------------------------------------------------
    //   Ghost customers walk through every door. Human customers:
    //     - a closed SCREEN ROOM door on the way: they open it, walk through, and shut it behind them;
    //     - any other closed door (the zone door), or no way at all: they walk to the nearest player
    //       they can reach and ask (speech bubble). Checked again every 0.5 s.

    private bool doorStuck, goingDirect;
    private PlayerHealth stuckPlayer;
    private SlidingDoor doorAhead, openedDoor;
    private float openedAt;
    private NavMeshPath testPath;
    private Vector3[] testCorners = new Vector3[16];

    /// <summary>SERVER. A human customer is waiting for a player to open the way (its timers should wait too).</summary>
    public bool ServerDoorStuck => doorStuck;

    private void PlanCustomer(Vector3 to)
    {
        cornerCount = 0;
        cornerIndex = 0;
        doorAhead = null;
        if (goingDirect) return;
        bool ghost = body != Body.Human;
        NavMeshPathStatus status = CalcPath(transform.position, to, path);
        if (status != NavMeshPathStatus.PathInvalid) TakeCorners(path);
        if (ghost) return; // ghosts: through doors, and the old way when there is no full path

        // A seat inside a row is off the NavMesh (the chairs are solid): a path that stops close to the goal
        // still counts (the last bit is walked straight). A path that stops far away = the way is shut.
        bool reachable = status == NavMeshPathStatus.PathComplete ||
            (status == NavMeshPathStatus.PathPartial && cornerCount > 0 && FlatDistance(corners[cornerCount - 1], to) < 3.5f
             && Mathf.Abs(corners[cornerCount - 1].y - to.y) < 2f);
        SlidingDoor shut = reachable ? ShutDoorOn(corners, cornerCount) : null;
        if (!reachable || (shut != null && !shut.NpcCanOpen))
        {
            doorStuck = true;
            bubble = MapRuleTuning.Current.customerDoorClosedLine;
            stuckPlayer = NearestReachablePlayer();
            Note(!reachable ? "no way to its goal (NavMesh path stops far away) -> asks the nearest player"
                : $"shut door \"{shut.name}\" on the way ({(shut.Locked ? "locked" : "customers may not open it")}) -> asks the nearest player");
            return;
        }
        if (doorStuck) { doorStuck = false; stuckPlayer = null; bubble = ""; }
        doorAhead = shut; // a screen room door we may open
        Note(shut != null ? $"will open \"{shut.name}\"" : "way is clear");
    }

    // 4 Dec: one Console line each time a customer's way changes (to see why one is waiting).
    private string lastNote;
    private void Note(string text)
    {
        if (text == lastNote) return;
        lastNote = text;
        if (text != "way is clear") Debug.Log($"[Customers] {name}: {text}.", this);
    }

    /// <summary>
    /// The first closed sliding door the path really goes THROUGH, or null.
    /// 4 Dec fix: before, a path that only passed close to a door (along a corridor wall) counted, so a
    /// customer stopped at a locked door it never needed and asked for help (stuck in one place).
    /// </summary>
    private SlidingDoor ShutDoorOn(Vector3[] points, int count)
    {
        Vector3 lift = Vector3.up * 0.6f;
        Vector3 a = transform.position + lift;
        for (int i = 0; i < count; i++)
        {
            Vector3 c = points[i] + lift;
            if ((c - a).sqrMagnitude > 0.0001f)
            {
                SlidingDoor best = null;
                float bestT = float.MaxValue;
                foreach (SlidingDoor door in SlidingDoor.All)
                {
                    if (door == null || door.IsOpen) continue;
                    if (Crosses(door.ClosedBounds, a, c, out float t) && t < bestT) { best = door; bestT = t; }
                }
                if (best != null) return best;
            }
            a = c;
        }
        return null;
    }

    /// <summary>Does the segment a-c go through the doorway (cross the thin side of the door box, inside its width)?</summary>
    private static bool Crosses(Bounds door, Vector3 a, Vector3 c, out float t)
    {
        t = 0f;
        bool thinX = door.size.x < door.size.z;
        float mid = thinX ? door.center.x : door.center.z;
        float half = (thinX ? door.extents.x : door.extents.z) + 0.15f;
        float pa = (thinX ? a.x : a.z) - mid, pc = (thinX ? c.x : c.z) - mid;
        if (pa * pc > 0f && Mathf.Abs(pa) > half && Mathf.Abs(pc) > half) return false; // both on one side
        t = Mathf.Abs(pc - pa) < 0.0001f ? 0.5f : Mathf.Clamp01(-pa / (pc - pa));
        Vector3 p = Vector3.Lerp(a, c, t);
        float along = (thinX ? p.z : p.x) - (thinX ? door.center.z : door.center.x);
        float width = thinX ? door.extents.z : door.extents.x;
        if (Mathf.Abs(along) > width + 0.1f) return false;               // beside the door, not through it
        return p.y > door.min.y - 1f && p.y < door.max.y + 0.5f;          // the same floor
    }

    /// <summary>The player with the shortest full path (no shut door it cannot open on the way). Takes that path.</summary>
    private PlayerHealth NearestReachablePlayer()
    {
        if (testPath == null) testPath = new NavMeshPath();
        PlayerHealth best = null;
        float bestLength = float.MaxValue;
        IReadOnlyList<PlayerHealth> players = PlayerRegistry.All;
        for (int i = 0; i < players.Count; i++)
        {
            PlayerHealth p = players[i];
            if (p == null || p.IsDead || !PlayerRegistry.IsInRound(p)) continue;
            if (CalcPath(transform.position, p.transform.position, testPath) != NavMeshPathStatus.PathComplete) continue;
            int n = testPath.GetCornersNonAlloc(testCorners);
            if (n == testCorners.Length) { testCorners = new Vector3[n * 2]; n = testPath.GetCornersNonAlloc(testCorners); }
            SlidingDoor shut = ShutDoorOn(testCorners, n);
            if (shut != null && !shut.NpcCanOpen) continue;
            float length = 0f;
            for (int k = 1; k < n; k++) length += Vector3.Distance(testCorners[k - 1], testCorners[k]);
            if (length >= bestLength) continue;
            bestLength = length;
            best = p;
        }
        if (best != null)
        {
            CalcPath(transform.position, best.transform.position, path);
            TakeCorners(path);
        }
        else cornerCount = 0;
        return best;
    }

    /// <summary>A screen room door on the way: open it when close.</summary>
    private void OpenDoorAhead()
    {
        if (doorAhead == null || doorAhead.IsOpen) return;
        if (FlatDistance(transform.position, doorAhead.ClosedBounds.center) > 2.2f) return;
        doorAhead.ServerSetOpen(true);
        openedDoor = doorAhead;
        openedAt = Time.time;
    }

    /// <summary>The door this customer opened: shut it once it is through and nobody is in the way.</summary>
    private void ShutOpenedDoor()
    {
        if (openedDoor == null) return;
        if (!openedDoor.IsOpen) { openedDoor = null; return; }
        Vector3 c = openedDoor.ClosedBounds.center;
        if (Time.time - openedAt < 1.5f || FlatDistance(transform.position, c) < 2.5f) return;
        if (PlayerNear(c, 2f)) return;
        foreach (MapWalker w in All)
            if (w != null && w != this && w.isOut && w.customer && FlatDistance(w.transform.position, c) < 2.5f) return;
        openedDoor.ServerSetOpen(false);
        openedDoor = null;
    }

    private void Face(Vector3 point)
    {
        Vector3 dir = point - transform.position;
        dir.y = 0f;
        if (dir.sqrMagnitude > 0.0001f)
            transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(dir.normalized, Vector3.up), 1f - Mathf.Exp(-10f * Time.deltaTime));
    }

    private static float FlatDistance(Vector3 a, Vector3 b)
    {
        a.y = 0f;
        b.y = 0f;
        return Vector3.Distance(a, b);
    }

    private void ClientSmooth()
    {
        transform.position = Vector3.Lerp(transform.position, netPosition, 1f - Mathf.Exp(-12f * Time.deltaTime));
        transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.Euler(0f, netYaw, 0f), 1f - Mathf.Exp(-10f * Time.deltaTime));
    }

    // ---- Local (every PC): looks, walk animation, bubble, light, hits ---------------------------

    private void LocalTick()
    {
        // Walk animation from how far the body moved.
        float moved = FlatDistance(transform.position, lastPos) / Mathf.Max(0.0001f, Time.deltaTime);
        lastPos = transform.position;
        bool walking = moved > 0.3f;
        if (walking != walkingShown)
        {
            walkingShown = walking;
            if (visual != null) visual.SetWalking(walking);
        }
        // 23 Nov: the mockup bodies have no animation: a small bob while walking.
        if (bobPart != null)
        {
            float y = walking && !seatedLook ? Mathf.Abs(Mathf.Sin(Time.time * 7f)) * 0.035f : 0f;
            Vector3 lp = bobPart.localPosition;
            lp.y = Mathf.Lerp(lp.y, y, 1f - Mathf.Exp(-20f * Time.deltaTime));
            bobPart.localPosition = lp;
        }

        if (torch != null && torch.enabled != lightOn) torch.enabled = lightOn;
        UpdateBubble();

        if (lookAngle > 0f)
        {
            lookTimer -= Time.deltaTime;
            if (lookTimer <= 0f)
            {
                lookTimer = 0.15f;
                ReportLooking(LocalLooks());
            }
            else if (lookSent) ReportLooking(true); // keep the "yes" alive
        }
        else if (lookSent) ReportLooking(false);

        if (hittable) LocalHitCheck();
    }

    // ---- 4 Dec: hidden things are easier to find (glow + giggle) ------------------------------

    private Light finderGlow;
    private AudioSource finderSound;
    private SoundCategoryVolume finderVolume;
    private float nextGiggle;

    /// <summary>LOCAL. A hittable walker (Map Rule 1 hidden thing) glows softly and giggles now and then.</summary>
    private void UpdateFinder()
    {
        bool on = isOut && hittable;
        if (!on)
        {
            if (finderGlow != null && finderGlow.enabled) finderGlow.enabled = false;
            if (finderSound != null && finderSound.isPlaying) finderSound.Stop();
            return;
        }
        MapRuleTuning t = MapRuleTuning.Current;
        if (finderGlow == null) MakeFinder();

        finderGlow.enabled = t.foreignGlowIntensity > 0f;
        finderGlow.color = t.foreignGlowColor;
        finderGlow.range = t.foreignGlowRange;
        finderGlow.intensity = t.foreignGlowIntensity * (0.7f + 0.3f * Mathf.Sin(Time.time * 2.4f));

        finderSound.maxDistance = t.foreignSoundDistance;
        finderVolume.SetBaseVolume(t.foreignSoundVolume);
        if (t.foreignSound != null)
        {
            // A real giggle: once every few seconds.
            if (finderSound.loop) { finderSound.loop = false; finderSound.Stop(); }
            if (Time.time >= nextGiggle)
            {
                nextGiggle = Time.time + UnityEngine.Random.Range(2.5f, 5f) + t.foreignSound.length;
                finderSound.PlayOneShot(t.foreignSound);
            }
        }
        else if (!finderSound.isPlaying)
        {
            finderSound.clip = RuleFx.PlaceholderClip(RuleFx.PlaceholderSound.Whisper);
            finderSound.loop = true;
            finderSound.Play();
        }
    }

    private void MakeFinder()
    {
        var glowGo = new GameObject("Hidden Thing Glow");
        glowGo.transform.SetParent(transform, false);
        glowGo.transform.localPosition = new Vector3(0f, 1.1f, 0f);
        glowGo.AddComponent<IndependentLight>(); // not building power: it glows in the dark
        finderGlow = glowGo.AddComponent<Light>();
        finderGlow.type = LightType.Point;
        finderGlow.shadows = LightShadows.None;
        finderGlow.enabled = false;

        var soundGo = new GameObject("Hidden Thing Giggle");
        soundGo.transform.SetParent(transform, false);
        soundGo.transform.localPosition = new Vector3(0f, 1.4f, 0f);
        finderSound = soundGo.AddComponent<AudioSource>();
        finderSound.spatialBlend = 1f;
        finderSound.rolloffMode = AudioRolloffMode.Linear;
        finderSound.minDistance = 1.5f;
        finderSound.playOnAwake = false;
        finderSound.dopplerLevel = 0f;
        finderVolume = soundGo.AddComponent<SoundCategoryVolume>();
        finderVolume.Category = SoundCategory.Sfx;
        nextGiggle = Time.time + UnityEngine.Random.Range(0.5f, 2f);
    }

    private bool LocalLooks()
    {
        PlayerHealth me = PlayerHealth.LocalInstance;
        if (me == null || me.IsDead) return false;
        Camera cam = RuleFx.LocalCamera();
        Transform model = visual != null ? visual.transform : fallback != null ? fallback.transform : transform;
        return RuleFx.IsLookingAt(cam != null ? cam.transform : null, Head, lookAngle, lookDistance, model, me.transform);
    }

    private void ReportLooking(bool looking)
    {
        if (looking == lookSent && (!looking || Time.unscaledTime - lookSentAt < 0.5f)) return;
        lookSent = looking;
        lookSentAt = Time.unscaledTime;
        if (NetworkMode.IsOffline) ServerSetLooking(1u, looking);
        else if (NetworkClient.isConnected) CmdLooking(looking);
    }

    [Command(requiresAuthority = false, channel = Channels.Unreliable)]
    private void CmdLooking(bool looking, NetworkConnectionToClient sender = null)
    {
        if (sender != null && sender.identity != null) ServerSetLooking(sender.identity.netId, looking);
    }

    private void ServerSetLooking(uint id, bool looking)
    {
        if (looking) lookingSince[id] = Now;
        else lookingSince.Remove(id);
    }

    /// <summary>LOCAL. Left Click with the Bat in hand (or the mop) while close and aiming at it.</summary>
    private void LocalHitCheck()
    {
        Mouse mouse = Mouse.current;
        if (mouse == null || !mouse.leftButton.wasPressedThisFrame) return;
        if (GameplayInput.Blocked || Cursor.lockState != CursorLockMode.Locked) return;
        if (!LocalHoldsHitter()) return;
        PlayerHealth me = PlayerHealth.LocalInstance;
        if (me == null || me.IsDead || me.IsDowned) return;
        Camera cam = RuleFx.LocalCamera();
        if (cam == null) return;
        Vector3 chest = transform.position + Vector3.up * 1.1f;
        Vector3 to = chest - cam.transform.position;
        if (to.magnitude > MapRuleTuning.Current.hitReach || Vector3.Angle(cam.transform.forward, to) > 30f) return;
        if (NetworkMode.IsOffline) ServerTakeHit(me.gameObject);
        else if (NetworkClient.isConnected) CmdHit();
        RuleFx.Toast(MapRuleTuning.Current.hitLine, 1.2f);
    }

    /// <summary>LOCAL. The Bat is the selected hotbar item, or the mop is in your hands.</summary>
    public static bool LocalHoldsHitter()
    {
        PlayerInventory inventory = PlayerInventory.Local;
        bool bat = inventory != null && inventory.HeldSlot.itemId == ItemCatalog.Bat;
        return bat || CarryProp.LocalMopReady; // 4 Dec: the mop only with the other hand empty
    }

    [Command(requiresAuthority = false)]
    private void CmdHit(NetworkConnectionToClient sender = null)
    {
        if (sender != null && sender.identity != null) ServerTakeHit(sender.identity.gameObject);
    }

    private void ServerTakeHit(GameObject player)
    {
        if (!isOut || !hittable || player == null) return;
        if ((player.transform.position - transform.position).sqrMagnitude > Mathf.Pow(MapRuleTuning.Current.hitReach + 1.5f, 2f)) return;
        ServerHit?.Invoke(this, player);
    }

    // ---- Look: body, light, bubble ----------------------------------------------------------

    private void OnOutChanged(bool oldValue, bool newValue)
    {
        if (newValue) { transform.position = netPosition; lastPos = netPosition; }
        ApplyLook();
    }

    private void OnBodyChanged(Body oldValue, Body newValue) => ApplyLook();
    private void OnSeedChanged(uint oldValue, uint newValue) => ApplyLook();
    private void OnSeatedChanged(bool oldValue, bool newValue) => MapMockups.SetSeated(mockup, newValue);

    private void ApplyLook()
    {
        if (isOut && (builtBody != body || builtSeed != modelSeed)) BuildBody();
        MapMockups.SetSeated(mockup, seatedLook);
        if (visual != null && visual.gameObject.activeSelf != isOut)
        {
            visual.gameObject.SetActive(isOut);
            // 30 Nov fix (clip): switching the model off resets its Animator (IsWalking back to false), but
            // walkingShown kept "walking", so the next time the ghost came out it slid in its idle pose.
            if (isOut) ResetWalkAnimation();
        }
        if (fallback != null && fallback.activeSelf != isOut) fallback.SetActive(isOut);
        if (torch == null) MakeTorch();
        torch.enabled = isOut && lightOn;
        if (!isOut && bubbleCanvas != null) bubbleCanvas.gameObject.SetActive(false);
    }

    /// <summary>LOCAL. Start the walk animation from "not walking" (LocalTick sends "walking" again when it moves).</summary>
    private void ResetWalkAnimation()
    {
        walkingShown = false;
        lastPos = transform.position;
        if (visual != null) visual.SetWalking(false);
    }

    private void BuildBody()
    {
        builtBody = body;
        builtSeed = modelSeed;
        if (torch != null && torch.transform.parent != transform)
        {
            // 23 Nov: the torch sat in the old mockup's hand: back on the walker before that body goes.
            torch.transform.SetParent(transform, false);
            torch.transform.localPosition = new Vector3(0.25f, 1.35f, 0.3f);
            torch.transform.localRotation = Quaternion.Euler(8f, 0f, 0f);
        }
        if (visual != null) Destroy(visual.gameObject);
        if (fallback != null) Destroy(fallback);
        visual = null;
        fallback = null;
        mockup = null;
        bobPart = null;
        if (body == Body.None) return;

        // 23 Nov: Guard / VIP = mockup bodies (feet at the root, no capsule-centre offset).
        if (MapMockups.Handles(body))
        {
            mockup = MapMockups.Build(body, transform);
            fallback = mockup;
            bobPart = MapMockups.BobPart(mockup);
            MapMockups.SetSeated(mockup, seatedLook);
            Transform lens = mockup.transform.Find(MapMockups.LensName);
            if (lens == null) lens = mockup.transform.Find(MapMockups.StandingName + "/" + MapMockups.LensName);
            if (lens != null)
            {
                if (torch == null) MakeTorch();
                torch.transform.SetParent(lens.parent, true);
                torch.transform.position = lens.position;
                torch.transform.rotation = Quaternion.LookRotation(lens.up, Vector3.up); // the lens cylinder points along its up
            }
            return;
        }

        uint seed = body == Body.Female ? GhostSeed(true) : body == Body.Male ? GhostSeed(false)
            : modelSeed != 0 ? modelSeed : (netId != 0 ? netId : 7u);
        visual = CustomerModelVisual.TryCreate("Body (" + body + ")", transform.position + Vector3.up, transform.rotation,
            seed, false, 0.25f, false, body != Body.Human);
        if (visual != null)
        {
            visual.transform.SetParent(transform, true);
            visual.transform.localPosition = Vector3.up; // capsule-centre convention of the customer bodies
            visual.transform.localRotation = Quaternion.identity;
            ResetWalkAnimation(); // 30 Nov: a new model starts idle; send "walking" again when it moves
            return;
        }
        // No ghost model set up: a dark capsule.
        fallback = GameObject.CreatePrimitive(PrimitiveType.Capsule);
        fallback.name = "Body (capsule)";
        Destroy(fallback.GetComponent<Collider>());
        fallback.transform.SetParent(transform, false);
        fallback.transform.localPosition = Vector3.up;
        Renderer r = fallback.GetComponent<Renderer>();
        if (r != null) r.material.color = new Color(0.12f, 0.12f, 0.14f);
    }

    private static readonly Dictionary<bool, uint> seeds = new Dictionary<bool, uint>();

    /// <summary>A seed whose ghost model is female ("F...") or male ("M..."). Same on every PC.</summary>
    private static uint GhostSeed(bool female)
    {
        if (seeds.TryGetValue(female, out uint known)) return known;
        uint pick = 1;
        CustomerModelLibrary library = CustomerModelLibrary.Instance;
        if (library != null)
            for (uint s = 1; s < 400; s++)
            {
                if (!library.TryPick(s, true, out CustomerModelLibrary.Entry e) || e.model == null) continue;
                bool isFemale = e.model.name.StartsWith("F", StringComparison.OrdinalIgnoreCase);
                if (isFemale == female) { pick = s; break; }
            }
        seeds[female] = pick;
        return pick;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        All.Clear();
        seeds.Clear();
    }

    private void MakeTorch()
    {
        var go = new GameObject("Flashlight");
        go.transform.SetParent(transform, false);
        go.transform.localPosition = new Vector3(0.25f, 1.35f, 0.3f);
        go.transform.localRotation = Quaternion.Euler(8f, 0f, 0f);
        go.AddComponent<IndependentLight>(); // 4 Dec fix: building power must not switch the guard's own flashlight
        torch = go.AddComponent<Light>();
        torch.type = LightType.Spot;
        MapRuleTuning t = MapRuleTuning.Current;
        torch.range = t.hunterBeamRange + 2f;
        torch.spotAngle = t.hunterBeamAngle * 2f;
        torch.intensity = t.hunterLightIntensity;
        torch.color = new Color(1f, 0.95f, 0.8f);
        torch.shadows = LightShadows.Soft;
        torch.enabled = false;
    }

    private void UpdateBubble()
    {
        bool show = !string.IsNullOrEmpty(bubble);
        if (!show) { if (bubbleCanvas != null && bubbleCanvas.gameObject.activeSelf) bubbleCanvas.gameObject.SetActive(false); return; }
        if (bubbleCanvas == null) MakeBubble();
        if (!bubbleCanvas.gameObject.activeSelf) bubbleCanvas.gameObject.SetActive(true);
        if (bubbleText.text != bubble) bubbleText.text = bubble;
        Transform anchor = visual != null ? visual.LabelAnchor : null;
        bubbleCanvas.transform.position = anchor != null ? anchor.position : transform.position + Vector3.up * 2.2f;
        Camera cam = RuleFx.LocalCamera();
        if (cam != null) bubbleCanvas.transform.rotation = Quaternion.LookRotation(bubbleCanvas.transform.position - cam.transform.position, Vector3.up);
    }

    private void MakeBubble()
    {
        // 4 Dec: own name, so the UI Hub lists it ("NPC Speech Bubble", Ghosts and Rules).
        var go = new GameObject("NPC Speech Bubble", typeof(RectTransform));
        go.transform.SetParent(transform, false);
        bubbleCanvas = go.AddComponent<Canvas>();
        bubbleCanvas.renderMode = RenderMode.WorldSpace;
        var rect = (RectTransform)go.transform;
        rect.sizeDelta = new Vector2(420f, 110f);
        rect.localScale = Vector3.one * 0.0045f;
        var bg = new GameObject("Back", typeof(RectTransform)).AddComponent<UnityEngine.UI.Image>();
        bg.transform.SetParent(go.transform, false);
        bg.color = new Color(0.05f, 0.03f, 0.03f, 0.82f);
        var bgRect = bg.rectTransform;
        bgRect.anchorMin = Vector2.zero; bgRect.anchorMax = Vector2.one; bgRect.offsetMin = bgRect.offsetMax = Vector2.zero;
        var textGo = new GameObject("Text", typeof(RectTransform));
        textGo.transform.SetParent(go.transform, false);
        bubbleText = textGo.AddComponent<TextMeshProUGUI>();
        bubbleText.fontSize = 34f;
        bubbleText.alignment = TextAlignmentOptions.Center;
        bubbleText.color = new Color(1f, 0.9f, 0.85f);
        bubbleText.textWrappingMode = TextWrappingModes.Normal;
        var tr = bubbleText.rectTransform;
        tr.anchorMin = Vector2.zero; tr.anchorMax = Vector2.one; tr.offsetMin = new Vector2(14f, 8f); tr.offsetMax = new Vector2(-14f, -8f);
    }

    /// <summary>Editor tool.</summary>
    public void EditorSetRole(string value) => role = value;
}

/// <summary>
/// 23 Nov 2026 (Mr.k): random walkable points on the map's NavMesh (cached per scene).
/// Fix (23 Nov, clip): ONLY points INSIDE the cinema building. Before, ghosts walked out to the
/// street. A point counts as inside when:
///   1. something is above it (roof / ceiling, up to 15 m), and
///   2. walls are around it (at least 3 of 4 flat rays hit something within 40 m;
///      this drops the entrance canopy outside the front door), and
///   3. the walker can really walk there from where it is (complete NavMesh path;
///      this drops table tops and other islands).
/// </summary>
public static class MapNav
{
    private const float RoofHeight = 15f;
    private const float WallReach = 40f;
    private const int Tries = 24;

    private static Vector3[] vertices;
    private static int[] indices;
    private static float[] cumulative;
    private static UnityEngine.SceneManagement.Scene builtFor;
    private static NavMeshPath testPath;
    private static readonly Vector3[] flat = { Vector3.forward, Vector3.back, Vector3.left, Vector3.right };

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() { vertices = null; indices = null; cumulative = null; builtFor = default; testPath = null; }

    /// <summary>A random point INSIDE the building that a walker at <paramref name="near"/> can walk to.</summary>
    public static Vector3 RandomPoint(Vector3 near)
    {
        UnityEngine.SceneManagement.Scene scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
        if (vertices == null || scene != builtFor) Build(scene);
        if (testPath == null) testPath = new NavMeshPath();
        bool haveFrom = NavMesh.SamplePosition(near, out NavMeshHit from, 2f, NavMesh.AllAreas);
        if (!haveFrom || !Inside(from.position))
        {
            // Asked from outside / off the NavMesh (a controller object): test reachability from a task spot.
            Vector3 anchor = Anchor();
            haveFrom = NavMesh.SamplePosition(anchor, out from, 3f, NavMesh.AllAreas);
        }
        bool table = cumulative != null && cumulative.Length > 0 && cumulative[cumulative.Length - 1] > 0f;
        for (int t = 0; t < Tries; t++)
        {
            Vector3 p;
            if (table) p = PickOnTable();
            else
            {
                Vector3 q = near + new Vector3(UnityEngine.Random.Range(-12f, 12f), 0f, UnityEngine.Random.Range(-12f, 12f));
                if (!NavMesh.SamplePosition(q, out NavMeshHit h, 4f, NavMesh.AllAreas)) continue;
                p = h.position;
            }
            if (!Inside(p)) continue;
            if (haveFrom && !(NavMesh.CalculatePath(from.position, p, NavMesh.AllAreas, testPath)
                              && testPath.status == NavMeshPathStatus.PathComplete)) continue;
            return p;
        }
        return haveFrom ? from.position : near; // nothing good: stay put (never walk outside)
    }

    /// <summary>A walkable point surely inside: the first task spot that passes <see cref="Inside"/>.</summary>
    private static Vector3 Anchor()
    {
        foreach (ZoneChoreSpot spot in ZoneChoreSpot.All)
            if (spot != null && NavMesh.SamplePosition(spot.transform.position, out NavMeshHit h, 3f, NavMesh.AllAreas) && Inside(h.position))
                return h.position;
        return Vector3.zero;
    }

    /// <summary>True when the point is inside the building (roof above + walls around).</summary>
    public static bool Inside(Vector3 point)
    {
        Vector3 up = point + Vector3.up * 0.3f;
        if (!Physics.Raycast(up, Vector3.up, RoofHeight, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) return false;
        Vector3 chest = point + Vector3.up * 1.2f;
        int walls = 0;
        for (int i = 0; i < flat.Length; i++)
            if (Physics.Raycast(chest, flat[i], WallReach, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore)) walls++;
        return walls >= 3;
    }

    private static Vector3 PickOnTable()
    {
        float r = UnityEngine.Random.value * cumulative[cumulative.Length - 1];
        int lo = 0, hi = cumulative.Length - 1;
        while (lo < hi) { int mid = (lo + hi) / 2; if (cumulative[mid] < r) lo = mid + 1; else hi = mid; }
        Vector3 a = vertices[indices[lo * 3]], b = vertices[indices[lo * 3 + 1]], c = vertices[indices[lo * 3 + 2]];
        float u = UnityEngine.Random.value, v = UnityEngine.Random.value;
        if (u + v > 1f) { u = 1f - u; v = 1f - v; }
        return a + (b - a) * u + (c - a) * v;
    }

    private static void Build(UnityEngine.SceneManagement.Scene scene)
    {
        builtFor = scene;
        NavMeshTriangulation tri = NavMesh.CalculateTriangulation();
        vertices = tri.vertices;
        indices = tri.indices;
        int count = indices.Length / 3;
        cumulative = new float[count];
        float total = 0f, all = 0f;
        for (int i = 0; i < count; i++)
        {
            Vector3 a = vertices[indices[i * 3]], b = vertices[indices[i * 3 + 1]], c = vertices[indices[i * 3 + 2]];
            float area = Vector3.Cross(b - a, c - a).magnitude * 0.5f;
            all += area;
            // Outside triangles (street, canopy, roof top) never get picked.
            if (Inside((a + b + c) / 3f)) total += area;
            cumulative[i] = total;
        }
        Debug.Log($"[MapNav] Walk area inside the building: {total:0} of {all:0} m2 ({count} triangles).");
    }
}
