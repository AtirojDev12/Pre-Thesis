using UnityEngine;

/// <summary>
/// 23 Nov 2026 (Mr.k): ONE cinema seat (the folding seat of a ScreenRoomChair model).
///   - Players: look at it and press E to sit, SPACE to stand up (SeatSystem does the rest).
///   - The seat cushion folds OPEN while someone (player or ghost) sits, and shuts again after.
///   - Ghost seats (audience members, the VIP seat) cannot be taken by players.
/// Made by Tools > Pre-Thesis > One Step > Map Rules (it finds every chair cushion).
/// The collider is the folded cushion only, so players still walk along the rows.
/// LOCAL interaction (no NetworkIdentity per seat): the sit request goes through SeatSystem.
/// </summary>
[DisallowMultipleComponent]
public sealed class CinemaSeat : MonoBehaviour, ILocalInteractable
{
    [Tooltip("Index in SeatSystem's seat list (set by the setup tool).")]
    [SerializeField] private int index = -1;
    [Tooltip("True = the ghost screen room.")]
    [SerializeField] private bool ghostRoom;
    [Tooltip("A ghost sits here (audience / VIP): players cannot take it.")]
    [SerializeField] private bool ghostOnly;
    [Tooltip("Always open (an audience ghost sits here all night).")]
    [SerializeField] private bool alwaysOpen;

    [Header("Folding cushion (set by the setup tool)")]
    [SerializeField] private Transform cushion;
    [SerializeField] private Vector3 closedLocalPosition, openLocalPosition;
    [SerializeField] private Quaternion closedLocalRotation = Quaternion.identity, openLocalRotation = Quaternion.identity;

    [Header("Places (world, set by the setup tool)")]
    [Tooltip("Floor point under the open cushion (a sitting body's feet / root).")]
    [SerializeField] private Vector3 floorPoint;
    [Tooltip("Where you stand after getting up (in front of the seat).")]
    [SerializeField] private Vector3 standPoint;
    [Tooltip("Facing while seated (towards the screen).")]
    [SerializeField] private float yaw;

    private float open01;
    private Collider ownCollider;

    public int Index => index;
    public bool GhostRoom => ghostRoom;
    public bool GhostOnly => ghostOnly;
    public Vector3 FloorPoint => floorPoint;
    /// <summary>23 Nov: the folding cushion part of the chair model (the VIP seat paints it gold).</summary>
    public Transform Cushion => cushion;
    public Vector3 StandPoint => standPoint;
    public float Yaw => yaw;
    public Quaternion Facing => Quaternion.Euler(0f, yaw, 0f);

    private void Awake() => ownCollider = GetComponent<Collider>();

    /// <summary>
    /// 5 Dec: OFFLINE only. An NPC customer sits here (offline walkers have no net id, so they are not in
    /// the seat list). The seat counts as taken and folds open.
    /// </summary>
    public bool NpcHeld { get; set; }

    private bool seatTopKnown;
    private float seatTopY;

    /// <summary>
    /// 5 Dec: world height of the seat surface = the top of the cushion when it is OPEN (flat), worked out
    /// from the cushion mesh and its open pose, so it is right even while the cushion is still folded.
    /// NPCs put their hips here (before, the folded cushion's top was used, so they floated).
    /// </summary>
    public float SeatTopY
    {
        get
        {
            if (!seatTopKnown) MeasureSeatTop();
            return seatTopY;
        }
    }

    private bool liveTopKnown;
    private float liveTop;

    /// <summary>
    /// 5 Dec: the seat height a sitter's bottom goes on. Cushion fully open = its real top (measured once);
    /// still folding = <see cref="SeatTopY"/> (worked out from the open pose).
    /// </summary>
    public float SurfaceY
    {
        get
        {
            if (open01 < 0.999f || cushion == null) return SeatTopY;
            if (!liveTopKnown)
            {
                float top = float.NegativeInfinity;
                foreach (Renderer r in cushion.GetComponentsInChildren<Renderer>(true))
                    if (r != null && r.enabled) top = Mathf.Max(top, r.bounds.max.y);
                if (float.IsNegativeInfinity(top)) return SeatTopY;
                liveTop = top;
                liveTopKnown = true;
            }
            return liveTop;
        }
    }

    private void MeasureSeatTop()
    {
        if (!alreadyHinged) { HingeAtBottom(); ApplyFold(); }
        seatTopKnown = true;
        seatTopY = floorPoint.y + 0.45f; // fallback: a normal seat height
        if (cushion == null) return;
        Transform parent = cushion.parent;
        Matrix4x4 parentToWorld = parent != null ? parent.localToWorldMatrix : Matrix4x4.identity;
        // cushion world matrix as if it were open, times "world -> cushion" for its children.
        Matrix4x4 openCushion = parentToWorld * Matrix4x4.TRS(openLocalPosition, openLocalRotation, cushion.localScale);
        Matrix4x4 toOpen = openCushion * cushion.worldToLocalMatrix;
        float top = float.NegativeInfinity;
        foreach (MeshFilter f in cushion.GetComponentsInChildren<MeshFilter>(true))
        {
            if (f == null || f.sharedMesh == null) continue;
            Bounds b = f.sharedMesh.bounds;
            Matrix4x4 m = toOpen * f.transform.localToWorldMatrix;
            for (int i = 0; i < 8; i++)
            {
                Vector3 corner = b.center + Vector3.Scale(b.extents,
                    new Vector3((i & 1) == 0 ? -1f : 1f, (i & 2) == 0 ? -1f : 1f, (i & 4) == 0 ? -1f : 1f));
                top = Mathf.Max(top, m.MultiplyPoint3x4(corner).y);
            }
        }
        if (!float.IsNegativeInfinity(top)) seatTopY = top;
    }

    // ---- E press (local) ---------------------------------------------------------------------

    public string GetInteractionPrompt() => MapRuleTuning.Current.sitPrompt;

    public bool CanInteract()
    {
        SeatSystem seats = SeatSystem.Instance;
        PlayerHealth me = PlayerHealth.LocalInstance;
        return seats != null && !ghostOnly && !alwaysOpen && me != null && !me.IsDead && !me.IsDowned
               && seats.LocalSeat < 0 && !seats.IsTaken(index);
    }

    public void Interact(GameObject interactor)
    {
        if (CanInteract()) SeatSystem.Instance.LocalRequestSit(index);
    }

    public Transform GetTransform() => transform;

    // ---- Fold open / shut --------------------------------------------------------------------

    private void Update()
    {
        SeatSystem seats = SeatSystem.Instance;
        bool open = (alwaysOpen && AudienceShown()) || (seats != null && seats.IsTaken(index));
        float target = open ? 1f : 0f;
        if (Mathf.Approximately(open01, target)) return;
        open01 = Mathf.MoveTowards(open01, target, Time.deltaTime / MapRuleTuning.Current.seatFoldSeconds);
        ApplyFold();
    }

    private void Start()
    {
        HingeAtBottom();
        open01 = alwaysOpen ? 1f : 0f;
        ApplyFold();
    }

    /// <summary>
    /// 5 Dec fix (everyone sat high, "floating"): the setup tool opens the cushion by turning it around its
    /// MIDDLE, so the open (flat) cushion stayed up at the height of the folded cushion's middle (armrest
    /// height), and players / NPCs sat on that. A real cinema seat turns around its BOTTOM edge (the hinge):
    /// the open cushion lies on the seat frame. Same open angle, only moved: done here at runtime, so the
    /// seats do not need the setup tool again.
    /// </summary>
    private void HingeAtBottom()
    {
        if (cushion == null || alreadyHinged) return;
        alreadyHinged = true;
        Transform parent = cushion.parent;
        Quaternion parentRot = parent != null ? parent.rotation : Quaternion.identity;
        // The folded cushion: its middle and its bottom edge (world).
        cushion.localPosition = closedLocalPosition;
        cushion.localRotation = closedLocalRotation;
        bool any = false;
        Bounds b = default;
        foreach (Renderer r in cushion.GetComponentsInChildren<Renderer>(true))
        {
            if (r == null) continue;
            if (!any) { b = r.bounds; any = true; }
            else b.Encapsulate(r.bounds);
        }
        if (!any) return;
        Vector3 middle = b.center;
        Vector3 hinge = new Vector3(middle.x, b.min.y, middle.z);
        // The open turn (world) = open rotation x inverse(closed rotation).
        Quaternion turn = (parentRot * openLocalRotation) * Quaternion.Inverse(parentRot * closedLocalRotation);
        // Turning around the hinge instead of the middle moves the result by (h - m) - turn * (h - m).
        Vector3 offset = hinge - middle;
        Vector3 shift = offset - turn * offset;
        Vector3 openWorld = (parent != null ? parent.TransformPoint(openLocalPosition) : openLocalPosition) + shift;
        openLocalPosition = parent != null ? parent.InverseTransformPoint(openWorld) : openWorld;
        seatTopKnown = false;
        liveTopKnown = false;
    }

    private bool alreadyHinged;

    private static GhostAudience audience;
    private static bool audienceSearched;

    /// <summary>The audience is in its seats (Staff Time hides it: the seats shut).</summary>
    private static bool AudienceShown()
    {
        if (!audienceSearched || (audience == null && Time.frameCount % 120 == 0))
        {
            audienceSearched = true;
            audience = FindAnyObjectByType<GhostAudience>();
        }
        return audience == null || audience.Visible;
    }

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics() { audience = null; audienceSearched = false; }

    private void ApplyFold()
    {
        if (cushion != null)
        {
            cushion.localPosition = Vector3.Lerp(closedLocalPosition, openLocalPosition, open01);
            cushion.localRotation = Quaternion.Slerp(closedLocalRotation, openLocalRotation, open01);
        }
        // An open seat never blocks: the sitter is inside it.
        if (ownCollider != null) ownCollider.enabled = open01 < 0.5f;
    }

    /// <summary>Editor tool.</summary>
    public void EditorSetup(int seatIndex, bool inGhostRoom, Transform cushionPart, Vector3 closedPos, Quaternion closedRot,
        Vector3 openPos, Quaternion openRot, Vector3 floor, Vector3 stand, float faceYaw)
    {
        index = seatIndex;
        ghostRoom = inGhostRoom;
        cushion = cushionPart;
        closedLocalPosition = closedPos;
        closedLocalRotation = closedRot;
        openLocalPosition = openPos;
        openLocalRotation = openRot;
        floorPoint = floor;
        standPoint = stand;
        yaw = faceYaw;
    }

    /// <summary>Editor tool: a ghost sits here (always open = an audience member all night).</summary>
    public void EditorSetGhost(bool onlyGhosts, bool openAllNight) { ghostOnly = onlyGhosts; alwaysOpen = openAllNight; }
    public void EditorSetIndex(int seatIndex) => index = seatIndex;
}
