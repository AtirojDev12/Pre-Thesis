using System.Collections.Generic;
using Mirror;
using UnityEngine;
using UnityEngine.AI;

/// <summary>
/// 4 Dec 2026 (Mr.k): customers (human or ghost) and the LINES at the two counters.
///
///   1. New customers walk in from the counter's spawn point and join the END of its line
///      (they walk on the NavMesh, like a person). The line follows the counter's own route
///      backwards: counter -> approach points -> spawn point, one customer every 0.9 m.
///   2. While a line holds 3 customers (MapRuleTuning > Customers), no new customer comes
///      to that counter. Below 3, new ones come again.
///   3. When the counter is free, the first in line steps up to the counter and is served.
///   4. Done at one counter (sold or not): it walks straight to the END of the OTHER counter's
///      line (ticket -> food, food -> ticket). It may be the 4th, 5th... in that line.
///   5. Done at both counters: it walks into its screen room and sits on a free seat:
///        ghost -> ghost screen room, human -> human screen room.
///      (FINAL GAME: a ticket check point comes before the screen room. Not built yet.)
///
/// RULES
///   - Every customer in a line or on the way is a MapWalker (role "Customer", made by
///     Tools > Pre-Thesis > One Step > Map Rules). It keeps the same NPC model (model seed)
///     the whole way. Only the customer being served is the counter's own customer.
///   - Walker pool used up: the customer who sat down first goes home.
///   - No "Customer" walkers in the scene (or Play offline): the counters work the old way.
///   - After the VIP has come (no more humans): no new humans, humans in a line go to their seats.
///   - While the VIP is here (world paused): nobody walks, nobody new comes.
///   - A ghost holding a counter (Missing Parts ghost): no new customers for that counter.
///   - Seats: never the audience / VIP seats (ghost only), never a Staff Time shadow seat,
///     never a seat someone sits on. No free seat: it walks into the room and is gone.
///   - New match: every customer is hidden and every seat is free again.
///
/// SERVER ONLY (made by the counters when they first ask). The walkers sync themselves.
/// Runtime data only (not saved, not sent): Lists, no Dictionary.
/// </summary>
public sealed class CustomerJourney : MonoBehaviour
{
    public const string Role = "Customer";

    public enum Counter : byte { Ticket = 0, Food = 1 }
    /// <summary>Fresh = no lines here (old counter way). Hold = nobody ready yet. Visitor = the first in line is at the counter.</summary>
    public enum Next : byte { Fresh = 0, Hold = 1, Visitor = 2 }

    /// <summary>The customer who just stepped up to the counter.</summary>
    public struct Visitor
    {
        public uint id;
        public bool ghost;
        public uint seed;
    }

    private enum Step { Line, Approach, AtCounter, ToSeat, Seated, Leaving }

    private sealed class Trip
    {
        public uint id;
        public bool ghost;
        public uint seed;
        public Counter target;
        public Step step;
        public int joined;      // place in the line: lower = earlier
        public int visited;     // 1 = bought at the ticket counter, 2 = at the food counter
        public MapWalker walker;
        public int seat = -1;
        public float timer;
        public float seatedAt;
        public Vector3 goal = new Vector3(float.MaxValue, 0f, float.MaxValue);
        public readonly List<Vector3> via = new List<Vector3>(); // 5 Dec: walk these points first, in order
        public int viaIndex;
        public bool OnVia => viaIndex < via.Count;
        public float pace = 1f;   // 5 Dec: speed x this (two going to the end of the same line)
        public bool racing;
    }

    private const float Reach = 0.6f;
    private const float StuckSeconds = 30f;       // away from its line spot this long: placed there
    private const float ApproachSeconds = 20f;    // walking up to the counter this long: served anyway

    private static CustomerJourney instance;
    private readonly List<Trip> trips = new List<Trip>();
    private readonly List<int> freeSeats = new List<int>();
    private readonly List<Vector3>[] routes = { new List<Vector3>(), new List<Vector3>() };
    private readonly bool[] routeOk = new bool[2];
    private readonly float[] spawnIn = new float[2];
    private readonly List<Vector3> scratch = new List<Vector3>();
    private readonly float[] nextRouteTry = new float[2];
    private readonly bool[] routeTried = new bool[2];
    private uint nextId = 1;
    private int joinCount;
    private TicketMinigame ticket;
    private PopcornMinigameBootstrap food;

    private static MapRuleTuning T => MapRuleTuning.Current;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() { instance = null; spotCache.Clear(); warned.Clear(); }

    private static bool IsServer => NetworkMode.IsOffline || NetworkServer.active;

    private static CustomerJourney Server
    {
        get
        {
            if (instance == null) instance = new GameObject("[Customer Journey]").AddComponent<CustomerJourney>();
            return instance;
        }
    }

    private void OnDestroy() { if (instance == this) instance = null; }

    private static bool RoundRunning
    {
        get
        {
            MatchDirector m = MatchDirector.Instance;
            return m != null && m.RoundRunning;
        }
    }

    // ---- Counters ask --------------------------------------------------------------------------

    /// <summary>
    /// SERVER. The counter is free: is someone ready? Calling this also calls the first in line up to
    /// the counter. Does not take the customer (see <see cref="ServerNext"/>).
    /// </summary>
    public static Next ServerPoll(Counter counter)
    {
        if (!IsServer) return Next.Fresh;
        CustomerJourney j = Server;
        if (!j.Available(counter)) return Next.Fresh;
        if (!RoundRunning) return Next.Hold;
        Trip up = j.Approacher(counter);
        if (up != null) return j.ReachedCounter(up) ? Next.Visitor : Next.Hold;
        Trip front = j.Front(counter);
        if (front != null)
        {
            front.step = Step.Approach;
            front.timer = 0f;
            Walk(front, j.Spot(counter, 0));
        }
        return Next.Hold;
    }

    /// <summary>SERVER. Like <see cref="ServerPoll"/>, and takes the customer at the counter (the walker hides).</summary>
    public static Next ServerNext(Counter counter, out Visitor visitor)
    {
        visitor = default;
        Next next = ServerPoll(counter);
        if (next != Next.Visitor) return next;
        CustomerJourney j = instance;
        Trip up = j.Approacher(counter);
        visitor = new Visitor { id = up.id, ghost = up.ghost, seed = up.seed };
        j.HideWalker(up);
        up.step = Step.AtCounter;
        return Next.Visitor;
    }

    /// <summary>
    /// SERVER. A customer is done at a counter (sold or not). <paramref name="journey"/> = 0 for a customer
    /// the counter made itself (old way). True = a walker took it over: remove the counter's own customer NOW.
    /// False = no walker: let the counter's customer walk out the old way.
    /// </summary>
    public static bool ServerLeave(Counter from, uint journey, bool ghost, uint seed, Vector3 at, float yaw)
    {
        if (!IsServer || !RoundRunning) return false;
        CustomerJourney j = Server;
        Trip t = journey != 0 ? j.Find(journey) : null;
        MapWalker walker = j.TakeWalker();
        if (walker == null)
        {
            if (t != null) j.trips.Remove(t);
            return false;
        }
        if (t == null)
        {
            t = new Trip { id = j.nextId++, ghost = ghost, seed = seed != 0 ? seed : 1u };
            j.trips.Add(t);
        }
        t.walker = walker;
        t.timer = 0f;
        t.goal = new Vector3(float.MaxValue, 0f, float.MaxValue);
        Appear(walker, t, at, yaw);
        t.visited |= from == Counter.Ticket ? 1 : 2;

        Counter other = from == Counter.Ticket ? Counter.Food : Counter.Ticket;
        bool otherDone = (t.visited & (other == Counter.Ticket ? 1 : 2)) != 0;
        bool humanBlocked = !t.ghost && MapRuleVip.HumansGone;
        if (!otherDone && !humanBlocked && j.Available(other))
        {
            j.JoinLine(t, other);
            if (from == Counter.Ticket) j.SetVia(t, SnackBarSpots()); // 5 Dec: ticket -> snack bar: spots 1, 2, 3, then the line
        }
        else j.GoToSeat(t);
        return true;
    }

    // ---- Every frame (server) -------------------------------------------------------------------

    private void Update()
    {
        MatchDirector m = MatchDirector.Instance;
        if (m == null || !m.RoundRunning)
        {
            if (trips.Count > 0) ResetAll();
            spawnIn[0] = spawnIn[1] = 1f;
            return;
        }
        if (MatchDirector.WorldPaused) return; // the VIP is here: nobody walks (MapWalker stands still too), nobody comes

        TickSpawn(Counter.Ticket);
        TickSpawn(Counter.Food);
        PaceLines(); // 5 Dec: two walking to the end of the same line never arrive together

        for (int i = trips.Count - 1; i >= 0; i--)
        {
            Trip t = trips[i];
            if (t.step == Step.AtCounter) continue;
            if (t.walker == null || !t.walker.IsOut) { DropTrip(t); continue; }
            switch (t.step)
            {
                case Step.Line:
                case Step.Approach:
                    if (!t.ghost && MapRuleVip.HumansGone) { GoToSeat(t); break; } // no more humans at the counters
                    if (t.walker.ServerDoorStuck) { t.timer = 0f; break; } // 4 Dec: waiting for a player to open the way
                    if (t.step == Step.Line) TickLine(t);
                    else t.timer += Time.deltaTime;
                    break;
                case Step.ToSeat:
                    if (!t.walker.ServerDoorStuck) t.timer += Time.deltaTime; // no sitting "anyway" through a shut door
                    TickSeat(t);
                    break;
                case Step.Leaving:
                    if (!t.walker.ServerDoorStuck) t.timer += Time.deltaTime;
                    if (WalkVia(t)) break; // 5 Dec: the screen room spots first
                    CinemaSeat room = AnySeatOfRoom(t.ghost);
                    if (room != null) Walk(t, room.StandPoint);
                    if (t.walker.ServerArrived(1f)) DropTrip(t); // 5 Dec: no time limit (it vanished while stuck at a door)
                    break;
            }
        }
    }

    /// <summary>A new customer walks in when the line is short enough.</summary>
    private void TickSpawn(Counter counter)
    {
        int c = (int)counter;
        if (!Available(counter) || GateHeld(counter)) return;
        if (LineCount(counter) >= Mathf.Max(1, T.customerLineMax)) return;
        spawnIn[c] -= Time.deltaTime;
        if (spawnIn[c] > 0f) return;
        float min = T.customerSpawnMinSeconds;
        spawnIn[c] = Random.Range(min, Mathf.Max(min, T.customerSpawnMaxSeconds));

        MapWalker walker = TakeWalker();
        if (walker == null) return;
        bool ghost = MapRuleVip.HumansGone || Random.value < T.customerGhostChance;
        var t = new Trip { id = nextId++, ghost = ghost, seed = (uint)Random.Range(1, int.MaxValue), walker = walker };
        trips.Add(t);
        List<Vector3> route = routes[c];
        Vector3 spawn = route[route.Count - 1];
        Vector3 look = Flat(route[route.Count - 2] - spawn);
        Appear(walker, t, spawn, look.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(look).eulerAngles.y : 0f);
        JoinLine(t, counter);
    }

    // ---- 5 Dec (Mr.k): two customers walking to the END of the same line at once -------------
    //   (one walks in from the spawn, the other comes over from the other counter). They arrived
    //   together, stood almost inside each other and got stuck for a while.
    //   Now: the one NEARER the end of the line walks x1.5 and takes the first free place; every other
    //   one walking to that line walks / 1.5. When the nearer one stands in the line, the rest walk at
    //   normal speed again (or the next nearest leads, if two are still walking). Only customers within
    //   RacePullDistance of the line's end count (one far away is not slowed down).

    private const float RaceFast = 1.5f;
    private const float RacePullDistance = 12f;
    private readonly List<Trip> racers = new List<Trip>();
    private readonly Trip[] raceLeader = new Trip[2];

    private void PaceLines()
    {
        foreach (Trip t in trips) t.racing = false;
        PaceLine(Counter.Ticket);
        PaceLine(Counter.Food);
        foreach (Trip t in trips) if (!t.racing) SetPace(t, 1f);
    }

    private void PaceLine(Counter counter)
    {
        int c = (int)counter;
        racers.Clear();
        int standing = 0;
        foreach (Trip t in trips)
        {
            if (t.target != counter || t.step != Step.Line || t.OnVia || t.walker == null) continue;
            if (AtLineSpot(t)) standing++;
            else racers.Add(t);
        }
        Vector3 tail = Spot(counter, standing + 1); // the first free place at the end of the line
        for (int i = racers.Count - 1; i >= 0; i--)
            if (Flat(racers[i].walker.transform.position - tail).magnitude > RacePullDistance) racers.RemoveAt(i);
        if (racers.Count < 2) { raceLeader[c] = null; return; }

        // The leader is picked once (the nearest), and stays the leader until it stands in the line.
        Trip leader = raceLeader[c];
        if (leader == null || !racers.Contains(leader))
        {
            float best = float.MaxValue;
            foreach (Trip t in racers)
            {
                float d = Flat(t.walker.transform.position - tail).magnitude;
                if (d < best) { best = d; leader = t; }
            }
            raceLeader[c] = leader;
            // The leader takes the first free place (earliest place number among the walkers): no crossing.
            Trip first = leader;
            foreach (Trip t in racers) if (t.joined < first.joined) first = t;
            if (first != leader) (first.joined, leader.joined) = (leader.joined, first.joined);
        }
        foreach (Trip t in racers)
        {
            t.racing = true;
            SetPace(t, t == leader ? RaceFast : 1f / RaceFast);
        }
    }

    /// <summary>Standing at its place in the line (not walking to it).</summary>
    private bool AtLineSpot(Trip t) => Flat(t.walker.transform.position - Spot(t.target, LineIndex(t) + 1)).magnitude <= 0.3f;

    private static void SetPace(Trip t, float pace)
    {
        if (Mathf.Approximately(t.pace, pace) || t.walker == null) return;
        t.pace = pace;
        t.walker.ServerSetSpeed(T.customerWalkSpeed * pace);
    }

    private static bool GateHeld(Counter counter) =>
        counter == Counter.Ticket ? GhostCounterGate.TicketHeld : GhostCounterGate.PopcornHeld;

    private void TickLine(Trip t)
    {
        if (t.OnVia)
        {
            if (WalkVia(t)) { t.timer = 0f; return; }
            t.joined = ++joinCount; // 5 Dec: the spots are done: NOW it joins the END of the line
        }
        int index = LineIndex(t) + 1;                     // spot 0 = the counter
        Vector3 spot = Spot(t.target, index);
        float away = Flat(t.walker.transform.position - spot).magnitude;
        if (away <= 0.3f)
        {
            // 4 Dec: in the line, look at the one in front (towards the counter), never back where it came from.
            t.walker.ServerSetLookAt(Spot(t.target, index - 1));
            t.timer = 0f;
            return;
        }
        t.timer += Time.deltaTime;
        if (t.timer > StuckSeconds) { t.walker.ServerPlaceAt(spot, t.walker.transform.eulerAngles.y); t.timer = 0f; return; }
        Walk(t, spot);
    }

    private void TickSeat(Trip t)
    {
        SeatSystem seats = SeatSystem.Instance;
        CinemaSeat chair = seats != null ? seats.Seat(t.seat) : null;
        if (chair == null) { DropTrip(t); return; }
        if (seats.IsTaken(t.seat)) { t.seat = -1; GoToSeat(t); return; } // a player sat there first
        if (WalkVia(t)) return; // 5 Dec: the screen room spots and the door first
        Walk(t, chair.StandPoint);
        if (!t.walker.ServerArrived(0.5f)) return; // 5 Dec: no "sit anyway" jump (it vanished while stuck at a door)
        t.walker.ServerPlaceAt(chair.FloorPoint, chair.Yaw);
        if (t.walker.netId == 0) SetPose(t.walker, true, chair); // offline test: no net id for the seat list
        else if (!seats.ServerSit(t.seat, t.walker.netId)) { t.seat = -1; GoToSeat(t); return; }
        t.step = Step.Seated;
        t.seatedAt = Time.time;
    }

    // ---- Lines ---------------------------------------------------------------------------------

    private void JoinLine(Trip t, Counter counter)
    {
        t.target = counter;
        t.step = Step.Line;
        t.joined = ++joinCount;
        t.timer = 0f;
        t.via.Clear();
        t.viaIndex = 0;
        if (t.walker != null) t.walker.ServerSetScan(false);
    }

    /// <summary>Customers in this counter's line (also walking to it, and the one stepping up).</summary>
    private int LineCount(Counter counter)
    {
        int n = 0;
        foreach (Trip t in trips) if (t.target == counter && (t.step == Step.Line || t.step == Step.Approach)) n++;
        return n;
    }

    private int LineIndex(Trip me)
    {
        int index = 0;
        foreach (Trip t in trips)
            if (t != me && t.target == me.target && t.step == Step.Line && !t.OnVia && t.joined < me.joined) index++;
        return index;
    }

    private Trip Front(Counter counter)
    {
        Trip best = null;
        foreach (Trip t in trips)
            if (t.target == counter && t.step == Step.Line && !t.OnVia && (best == null || t.joined < best.joined)) best = t;
        return best;
    }

    private Trip Approacher(Counter counter)
    {
        foreach (Trip t in trips) if (t.target == counter && t.step == Step.Approach) return t;
        return null;
    }

    /// <summary>
    /// At the counter AND turned to face the seller (4 Dec: it turns smoothly first, so the counter's own
    /// customer that replaces it does not snap round).
    /// </summary>
    private bool ReachedCounter(Trip t)
    {
        if (t.walker == null || t.timer > ApproachSeconds) return true;
        if (Flat(t.walker.transform.position - Spot(t.target, 0)).magnitude > Reach) return false;
        Vector3 facing = CounterFacing(t.target) * Vector3.forward;
        t.walker.ServerSetLookAt(t.walker.transform.position + facing);
        return t.walker.ServerAngleTo(facing) < 12f;
    }

    private Quaternion CounterFacing(Counter counter)
    {
        if (counter == Counter.Ticket) return ticket != null ? ticket.ServerCounterFacing : Quaternion.identity;
        return food != null ? food.ServerCounterFacing : Quaternion.identity;
    }

    /// <summary>This counter can have a line: its route is known and Customer walkers exist.</summary>
    private bool Available(Counter counter)
    {
        int walkers = MapWalker.Count(Role);
        bool ok = walkers > 0 && Route(counter);
        Report(counter, ok, walkers);
        return ok;
    }

    // 4 Dec: say ONCE in the Console why the lines are on or off (one line per counter, again only if it changes).
    private readonly int[] reported = { -1, -1 };

    private void Report(Counter counter, bool ok, int walkers)
    {
        int state = ok ? 1 : walkers == 0 ? 2 : 3;
        if (reported[(int)counter] == state || (state == 3 && !routeTried[(int)counter])) return;
        reported[(int)counter] = state;
        if (ok) Debug.Log($"[Customers] {counter} counter: lines ON ({walkers} Customer walkers).", this);
        else if (walkers == 0)
            Debug.LogWarning($"[Customers] {counter} counter: lines OFF, the counter works the old way. No active \"Customer\" walkers: " +
                             "run Tools > Pre-Thesis > One Step > Map Rules (Cinema) and save the scene.", this);
        else Debug.LogWarning($"[Customers] {counter} counter: lines OFF. Its route is missing (spawn point / counter point).", this);
    }

    private bool Route(Counter counter)
    {
        int c = (int)counter;
        if (routeOk[c]) return true;
        if (Time.unscaledTime < nextRouteTry[c]) return false;
        nextRouteTry[c] = Time.unscaledTime + 2f;
        routeTried[c] = true;
        scratch.Clear();
        bool ok;
        if (counter == Counter.Ticket)
        {
            if (ticket == null) ticket = FindAnyObjectByType<TicketMinigame>();
            ok = ticket != null && ticket.isActiveAndEnabled && ticket.ServerRoute(scratch);
        }
        else
        {
            if (food == null) food = FindAnyObjectByType<PopcornMinigameBootstrap>();
            ok = food != null && food.isActiveAndEnabled && food.ServerRoute(scratch);
        }
        List<Vector3> route = routes[c];
        route.Clear();
        if (ok)
            foreach (Vector3 p in scratch)
            {
                Vector3 floor = OnFloor(p);
                if (route.Count == 0 || Flat(floor - route[route.Count - 1]).sqrMagnitude > 0.01f) route.Add(floor);
            }
        routeOk[c] = ok && route.Count >= 2;
        return routeOk[c];
    }

    /// <summary>Line spot <paramref name="index"/> (0 = at the counter), on the route backwards from the counter.</summary>
    private Vector3 Spot(Counter counter, int index)
    {
        List<Vector3> route = routes[(int)counter];
        if (route.Count == 0) return Vector3.zero;
        float left = index * T.customerLineGap;
        for (int i = 0; i < route.Count - 1; i++)
        {
            float length = Flat(route[i + 1] - route[i]).magnitude;
            if (left <= length) return OnFloor(Vector3.Lerp(route[i], route[i + 1], length > 0.0001f ? left / length : 0f));
            left -= length;
        }
        Vector3 last = route[route.Count - 1];
        Vector3 dir = route.Count >= 2 ? Flat(last - route[route.Count - 2]).normalized : Vector3.forward;
        return OnFloor(last + dir * left);
    }

    // ---- Seats ---------------------------------------------------------------------------------

    private void GoToSeat(Trip t)
    {
        t.timer = 0f;
        if (t.walker != null) t.walker.ServerSetScan(true); // 4 Dec: 8-ray look-around on the way to the screen room
        // 5 Dec: a human starting for the screen room: spots 1, 2, 3, 4, then the human room's door, then the seat.
        // (Picking another seat on the way keeps the spots it has already done.)
        bool fresh = t.step != Step.ToSeat && t.step != Step.Leaving;
        if (fresh)
        {
            t.via.Clear();
            t.viaIndex = 0;
            if (!t.ghost) SetVia(t, ScreenRoomSpots(true));
        }
        int seat = PickSeat(t.ghost);
        if (seat >= 0)
        {
            t.seat = seat;
            t.step = Step.ToSeat;
            if (!WalkVia(t)) Walk(t, SeatSystem.Instance.Seat(seat).StandPoint);
            return;
        }
        // No free seat: walk into the room, then go.
        t.seat = -1;
        t.step = Step.Leaving;
        CinemaSeat any = AnySeatOfRoom(t.ghost);
        if (any == null) { DropTrip(t); return; }
        if (!WalkVia(t)) Walk(t, any.StandPoint);
    }

    // ---- 5 Dec (Mr.k): walk-through spots ------------------------------------------------------
    //   Ticket -> snack bar: "Walk to this spot to go to Snack bar 1", 2, 3, then the END of the food line.
    //   Human -> screen room: "Walk to this spot for go in to Screen room 1", 2, 3, 4, then the human
    //   screen room's door, then the seat. The spots are found by these names in the scene.
    //   A missing spot is skipped (one Console warning).

    private const float ViaReach = 0.6f;
    private const string SnackSpot = "Walk to this spot to go to Snack bar ";
    private const string ScreenSpot = "Walk to this spot for go in to Screen room ";

    private void SetVia(Trip t, List<Vector3> points)
    {
        t.via.Clear();
        t.via.AddRange(points);
        t.viaIndex = 0;
        if (t.step == Step.Line) t.joined = int.MaxValue; // not in the line yet: nobody waits behind it
        WalkVia(t);
    }

    /// <summary>Walks the next spot. False = no spots left.</summary>
    private static bool WalkVia(Trip t)
    {
        while (t.OnVia && Flat(t.walker.transform.position - t.via[t.viaIndex]).magnitude <= ViaReach) t.viaIndex++;
        if (!t.OnVia) return false;
        Walk(t, t.via[t.viaIndex]);
        return true;
    }

    private static readonly List<Vector3> spotList = new List<Vector3>();

    private static List<Vector3> SnackBarSpots()
    {
        spotList.Clear();
        AddSpots(SnackSpot, 3);
        return spotList;
    }

    private static List<Vector3> ScreenRoomSpots(bool withDoor)
    {
        spotList.Clear();
        AddSpots(ScreenSpot, 4);
        if (withDoor && spotList.Count > 0)
        {
            SlidingDoor door = HumanRoomDoor(spotList[spotList.Count - 1]);
            if (door != null) spotList.Add(OnFloor(door.ClosedBounds.size.sqrMagnitude > 0f ? door.ClosedBounds.center : door.transform.position));
        }
        return spotList;
    }

    private static readonly List<string> warned = new List<string>();

    private static void AddSpots(string prefix, int count)
    {
        for (int i = 1; i <= count; i++)
        {
            string name = prefix + i;
            Transform spot = FindSpot(name);
            if (spot != null) { spotList.Add(OnFloor(spot.position)); continue; }
            if (warned.Contains(name)) continue;
            warned.Add(name);
            Debug.LogWarning($"[Customers] No object named \"{name}\" in the scene (or it is off): that spot is skipped.");
        }
    }

    private static readonly List<Transform> spotCache = new List<Transform>();

    private static Transform FindSpot(string name)
    {
        foreach (Transform t in spotCache) if (t != null && t.name == name) return t;
        GameObject go = GameObject.Find(name);
        if (go == null) return null;
        spotCache.Add(go.transform);
        return go.transform;
    }

    /// <summary>The human screen room's door: the "CinemaScreenRoomDoor" nearest the last screen room spot.</summary>
    private static SlidingDoor HumanRoomDoor(Vector3 near)
    {
        SlidingDoor best = null;
        float bestDistance = float.MaxValue;
        foreach (SlidingDoor d in SlidingDoor.All)
        {
            if (d == null || !d.isActiveAndEnabled || !d.name.Contains("CinemaScreenRoomDoor")) continue;
            Vector3 at = d.ClosedBounds.size.sqrMagnitude > 0f ? d.ClosedBounds.center : d.transform.position;
            float distance = (at - near).sqrMagnitude;
            if (distance < bestDistance) { bestDistance = distance; best = d; }
        }
        return best;
    }

    private int PickSeat(bool ghost)
    {
        SeatSystem seats = SeatSystem.Instance;
        if (seats == null) return -1;
        int vipSeat = -1;
        MapRuleVip vip = MapRuleVip.Instance;
        if (vip != null && vip.Seat != null) vipSeat = seats.NearestSeat(vip.Seat.position, 1.5f, true);
        freeSeats.Clear();
        for (int i = 0; i < seats.Count; i++)
        {
            CinemaSeat s = seats.Seat(i);
            if (s == null || s.GhostRoom != ghost || s.GhostOnly || i == vipSeat || seats.IsTaken(i)) continue;
            if (SeatReserved(i) || RuleStaffTime.IsShadowSeat(i)) continue;
            freeSeats.Add(i);
        }
        return freeSeats.Count > 0 ? freeSeats[Random.Range(0, freeSeats.Count)] : -1;
    }

    private bool SeatReserved(int seat)
    {
        foreach (Trip t in trips) if (t.seat == seat && (t.step == Step.ToSeat || t.step == Step.Seated)) return true;
        return false;
    }

    private static CinemaSeat AnySeatOfRoom(bool ghost)
    {
        SeatSystem seats = SeatSystem.Instance;
        if (seats == null) return null;
        for (int i = 0; i < seats.Count; i++)
        {
            CinemaSeat s = seats.Seat(i);
            if (s != null && s.GhostRoom == ghost) return s;
        }
        return null;
    }

    // ---- Walkers -------------------------------------------------------------------------------

    private static void Appear(MapWalker walker, Trip t, Vector3 at, float yaw)
    {
        walker.ServerAppear(at, t.ghost ? MapWalker.Body.AnyGhost : MapWalker.Body.Human, yaw);
        walker.ServerSetModelSeed(t.seed);
        walker.ServerSetSpeed(T.customerWalkSpeed);
        t.pace = 1f;
        walker.ServerSay("");
        walker.ServerSetCustomer(true); // 4 Dec: steers around things / players, solid human, ghost touch
    }

    /// <summary>Walk to a point (a new path only when the point really changed).</summary>
    private static void Walk(Trip t, Vector3 point)
    {
        if (Flat(t.goal - point).sqrMagnitude < 0.04f) return;
        t.goal = point;
        t.walker.ServerGoTo(point);
    }

    private MapWalker TakeWalker()
    {
        MapWalker w = MapWalker.ServerTake(Role);
        if (w != null) return w;
        // Pool used up: the customer who sat down first goes home.
        Trip oldest = null;
        foreach (Trip t in trips)
            if (t.step == Step.Seated && (oldest == null || t.seatedAt < oldest.seatedAt)) oldest = t;
        if (oldest == null) return null;
        DropTrip(oldest);
        return MapWalker.ServerTake(Role);
    }

    private void HideWalker(Trip t)
    {
        if (t.walker == null) return;
        if (t.walker.netId == 0) SetPose(t.walker, false, t.seat >= 0 && SeatSystem.Instance != null ? SeatSystem.Instance.Seat(t.seat) : null);
        else if (SeatSystem.Instance != null) SeatSystem.Instance.ServerFree(t.walker.netId);
        t.walker.ServerHide();
        t.walker = null;
    }

    private void DropTrip(Trip t)
    {
        HideWalker(t);
        trips.Remove(t);
    }

    private void ResetAll()
    {
        for (int i = trips.Count - 1; i >= 0; i--) HideWalker(trips[i]);
        trips.Clear();
        routeOk[0] = routeOk[1] = false; // the counters' routes are read again next match
        nextRouteTry[0] = nextRouteTry[1] = 0f;
    }

    private Trip Find(uint id)
    {
        foreach (Trip t in trips) if (t.id == id) return t;
        return null;
    }

    /// <summary>Offline only (no net id): the pose, and the seat marked taken so it folds open (5 Dec).</summary>
    private static void SetPose(MapWalker walker, bool sitting, CinemaSeat seat)
    {
        if (seat != null) seat.NpcHeld = sitting;
        SitPose pose = SitPose.For(walker.gameObject);
        if (pose == null) return;
        pose.Sitting = sitting;
        pose.FitOnSeat(sitting ? seat : null);
    }

    private static Vector3 Flat(Vector3 v) { v.y = 0f; return v; }

    private static Vector3 OnFloor(Vector3 p) =>
        NavMesh.SamplePosition(p, out NavMeshHit hit, 3f, NavMesh.AllAreas) ? hit.position : p;
}
