using System.Collections;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

public enum PopcornFlavor
{
    None,
    Cheese,
    BBQ,
    Ghost, // Reserved for existing serialized scenes; seasoning is now a separate flag.
    Paprika,
    Drink, // Water: preserve serialized value 5.
    Pepsi,
    Fanta,
    OrangeJuice
}

public enum PopcornCustomerType
{
    Human,
    Ghost
}

[System.Serializable]
public sealed class PopcornFocusSettings
{
    [Header("Flavor names")]
    public string bbq = "BBQ Flavor";
    public string cheese = "Cheese Flavor";
    public string paprika = "Paprika Flavor";
    public string ghost = "Ghost Flavor";

    [Header("Station names")]
    public string bucket = "Popcorn Bucket";
    public string cup = "Drink Cup";
    public string tank = "Popcorn Tank";
    public string maker = "Popcorn Maker";
    public string water = "Water Dispenser";
    public string pepsi = "Pepsi Dispenser";
    public string fanta = "Fanta Dispenser";
    public string orangeJuice = "Orange Juice Dispenser";
    public string placedCup = "Drink Cup";
    public string customer = "Customer";

    [Header("Player HUD layout")]
    [Tooltip("Position relative to the centre of the player HUD. Negative Y moves down.")]
    public Vector2 screenOffset = new Vector2(0, -65);
    public Vector2 textBoxSize = new Vector2(640, 44);
    [Min(1)] public float fontSize = 26;
    public Color textColor = Color.white;
    [Tooltip("Optional TMP font asset. Choose a font with Thai glyphs for Thai names.")]
    public TMP_FontAsset font;

    public string NameOf(IInteractable target)
    {
        if (target is PlacedBottleInteractable) return placedCup;
        if (target is PopcornCustomer) return customer;
        if (!(target is PopcornStation station)) return null;
        switch (station.Kind)
        {
            case PopcornStationKind.Bucket: return bucket;
            case PopcornStationKind.Cup: return cup;
            case PopcornStationKind.Tank: return tank;
            case PopcornStationKind.Maker: return maker;
            case PopcornStationKind.Ghost: return ghost;
            case PopcornStationKind.Scoop:
                return station.Flavor == PopcornFlavor.BBQ ? bbq :
                    station.Flavor == PopcornFlavor.Cheese ? cheese : paprika;
            case PopcornStationKind.Water:
                return station.Flavor == PopcornFlavor.Pepsi ? pepsi :
                    station.Flavor == PopcornFlavor.Fanta ? fanta :
                    station.Flavor == PopcornFlavor.OrangeJuice ? orangeJuice : water;
            default: return null;
        }
    }
}

/// <summary>
/// Scene entry point for the Zone 1 popcorn prototype. The authored counter and
/// machine meshes remain untouched; this component mounts the gameplay UI onto
/// them and coordinates the deliberately modular single CounterSlot.
/// </summary>
[DisallowMultipleComponent]
public sealed class PopcornMinigameBootstrap : MonoBehaviour
{
    [Header("Focus names on player HUD")]
    [SerializeField] private PopcornFocusSettings focusNames = new PopcornFocusSettings();
    public PopcornFocusSettings FocusNames => focusNames;

    [Header("Scene objects")]
    [SerializeField] private string cashierObjectName = "Cashier (1)";
    [SerializeField] private string popcornMakerObjectName = "Popcorn Maker (1)";
    [Tooltip("Optional direct references for maps with repeated object names.")]
    [SerializeField] private Transform cashierObject;
    [SerializeField] private Transform popcornMakerObject;

    [Header("Preparation stations")]
    [SerializeField] private Transform bucketSpawner;
    [SerializeField] private Transform cupSpawner;
    [SerializeField] private Transform cheeseStation;
    [SerializeField] private Transform bbqStation;
    [SerializeField] private Transform paprikaStation;
    [SerializeField] private Transform ghostStation;
    [Tooltip("Optional GhostFavor relocation anchors. Empty uses the ticket booth; add anchors here for future random locations.")]
    [SerializeField] private Transform[] ghostFavorRelocationPoints = new Transform[0];
    [SerializeField] private Transform[] waterDispensers = new Transform[0];
    [Tooltip("One cup base anchor per machine, matching the order of waterDispensers. Shared by the corresponding water/Fanta/juice/Pepsi stations. Move and rotate these in Scene view.")]
    [SerializeField] private Transform[] bottlePlacementAnchors = new Transform[0];
    [SerializeField] private GameObject emptyBucketPrefab;
    [SerializeField] private GameObject emptyCupPrefab;
    [SerializeField] private GameObject filledCupPrefab;
    [SerializeField] private GameObject ghostCupPrefab;

    [Header("Popcorn supply")]
    [SerializeField] private Transform popcornTank;
    [SerializeField] private Transform refillMaker;
    [SerializeField] private GameObject newPopcornPrefab;
    [SerializeField, Min(1)] private int tankCapacity = 20;
    [SerializeField, Min(1)] private int refillServings = 10;
    [SerializeField] private Transform[] fantaDispensers = new Transform[0];
    [SerializeField] private Transform[] orangeJuiceDispensers = new Transform[0];
    [SerializeField] private Transform[] pepsiDispensers = new Transform[0];
    [SerializeField] private GameObject fantaCupPrefab;
    [SerializeField] private GameObject orangeJuiceCupPrefab;
    [SerializeField] private GameObject pepsiCupPrefab;

    [Header("Held popcorn")]
    [SerializeField] private GameObject heldPopcornPrefab;
    [SerializeField] private GameObject bbqPopcornPrefab;
    [SerializeField] private GameObject cheesePopcornPrefab;
    [SerializeField] private GameObject paprikaPopcornPrefab;
    [SerializeField] private GameObject ghostPopcornPrefab;
    [SerializeField] private Vector3 heldPopcornPosition = new Vector3(-0.3f, -0.24f, 0.65f);
    [SerializeField] private Vector3 heldPopcornRotation = new Vector3(-10f, 0f, -8f);

    [Header("Scene-editable UI anchors")]
    [Tooltip("Use the Rect Tool (T) or change Width and Height on a RectTransform to resize the cashier display. Older Transform anchors use Scale.")]
    [SerializeField] private Transform cashierUiAnchor;

    [Header("Scene-editable customer route")]
    [Tooltip("Where a new customer first appears.")]
    [SerializeField] private Transform customerSpawnPoint;
    [Tooltip("The single occupied position at the counter.")]
    [SerializeField] private Transform customerWaitPoint;
    [Tooltip("The destination used after the order is resolved.")]
    [SerializeField] private Transform customerExitPoint;
    [SerializeField] private Transform[] customerApproachPath = new Transform[0];
    [SerializeField] private Transform[] customerDeparturePath = new Transform[0];
    [Tooltip("Customer walking speed in metres per second, for both arrival and departure. Can be adjusted during Play Mode.")]
    [SerializeField, Min(0.1f)] private float customerWalkSpeed = 2.2f;
    [SerializeField, Min(0f)] private float delayBetweenCustomers = 2f;

    public float CustomerWalkSpeed => Mathf.Max(0.1f, customerWalkSpeed);

    /// <summary>
    /// 4 Dec (CustomerJourney): this counter's route BACKWARDS: wait point, approach points (last to
    /// first), spawn point. The line stands along it; new customers appear at the last point.
    /// </summary>
    /// <summary>4 Dec: which way a customer at the counter faces (towards the seller).</summary>
    public Quaternion ServerCounterFacing => customerWaitPoint != null ? customerWaitPoint.rotation : Quaternion.identity;

    public bool ServerRoute(List<Vector3> points)
    {
        points.Clear();
        if (customerWaitPoint == null || customerSpawnPoint == null) return false;
        points.Add(customerWaitPoint.position);
        if (customerApproachPath != null)
            for (int i = customerApproachPath.Length - 1; i >= 0; i--)
                if (customerApproachPath[i] != null) points.Add(customerApproachPath[i].position);
        points.Add(customerSpawnPoint.position);
        return true;
    }

    private void Awake()
    {
        EnsureEventSystem();

        Transform cashier = cashierObject != null ? cashierObject : FindSceneObject(cashierObjectName);
        Transform maker = popcornMakerObject != null ? popcornMakerObject : FindSceneObject(popcornMakerObjectName);
        if (cashier == null || maker == null || !HasAllAnchors())
        {
            Debug.LogError(
                $"[PopcornMinigame] Scene setup is incomplete. Check the cashier/maker names and assign all " +
                "UI/customer anchor Transforms on Popcorn Minigame Systems.", this);
            enabled = false;
            return;
        }

        PopcornItemHoldingSystem holder = gameObject.AddComponent<PopcornItemHoldingSystem>();
        CounterSlot counterSlot = gameObject.AddComponent<CounterSlot>();
        PopcornGameManager manager = gameObject.AddComponent<PopcornGameManager>();

        counterSlot.Configure(customerSpawnPoint.position, customerWaitPoint.position, customerExitPoint.position);
        counterSlot.ConfigureRoute(customerApproachPath, customerDeparturePath, customerWaitPoint.rotation);
        holder.Configure(heldPopcornPrefab, heldPopcornPosition, heldPopcornRotation);
        holder.ConfigurePopcornFlavors(bbqPopcornPrefab, cheesePopcornPrefab, paprikaPopcornPrefab, ghostPopcornPrefab);
        holder.ConfigureContainers(emptyBucketPrefab, emptyCupPrefab, filledCupPrefab, ghostCupPrefab);
        holder.ConfigureSupply(newPopcornPrefab, fantaCupPrefab, orangeJuiceCupPrefab, pepsiCupPrefab);
        holder.BuildUi();
        PopcornPreparation preparation = gameObject.AddComponent<PopcornPreparation>();
        preparation.Configure(holder);
        preparation.ConfigureSupply(tankCapacity, refillServings);
        preparation.AddStation(popcornTank, PopcornStationKind.Tank);
        preparation.AddStation(refillMaker, PopcornStationKind.Maker);
        preparation.AddStation(bucketSpawner, PopcornStationKind.Bucket);
        preparation.AddStation(cupSpawner, PopcornStationKind.Cup);
        preparation.AddStation(cheeseStation, PopcornStationKind.Scoop, PopcornFlavor.Cheese);
        preparation.AddStation(bbqStation, PopcornStationKind.Scoop, PopcornFlavor.BBQ);
        preparation.AddStation(paprikaStation, PopcornStationKind.Scoop, PopcornFlavor.Paprika);
        preparation.AddStation(ghostStation, PopcornStationKind.Ghost);
        if (ghostStation != null)
        {
            if (GetComponent<GhostFavorTrail>() == null) gameObject.AddComponent<GhostFavorTrail>();
            gameObject.AddComponent<GhostFavorRecovery>().Configure(ghostStation, ghostFavorRelocationPoints);
        }
        AddDrinkStations(preparation, waterDispensers, PopcornFlavor.Drink);
        AddDrinkStations(preparation, fantaDispensers, PopcornFlavor.Fanta);
        AddDrinkStations(preparation, orangeJuiceDispensers, PopcornFlavor.OrangeJuice);
        AddDrinkStations(preparation, pepsiDispensers, PopcornFlavor.Pepsi);
        // Machine bodies also accept placement; the existing flavor controls
        // remain independent ray targets and share the same physical bottle.
        foreach (Transform anchor in bottlePlacementAnchors)
            if (anchor != null && anchor.parent != null)
                preparation.AddStation(anchor.parent, PopcornStationKind.Water, PopcornFlavor.Drink, anchor);
        manager.Configure(holder, counterSlot, cashier, cashierUiAnchor,
            delayBetweenCustomers);

        if (GetComponent<PopcornUiCursorController>() == null)
            gameObject.AddComponent<PopcornUiCursorController>();
    }

    private void Start() => StartCoroutine(DisableAuthoringCameraAfterPlayerSpawns());

    private void AddDrinkStations(PopcornPreparation preparation, Transform[] dispensers, PopcornFlavor flavor)
    {
        for (int i = 0; i < dispensers.Length; i++)
            preparation.AddStation(dispensers[i], PopcornStationKind.Water, flavor,
                i < bottlePlacementAnchors.Length ? bottlePlacementAnchors[i] : null);
    }

    private bool HasAllAnchors() =>
        cashierUiAnchor != null &&
        customerSpawnPoint != null && customerWaitPoint != null && customerExitPoint != null;

    private void OnDrawGizmos()
    {
        foreach (Transform anchor in bottlePlacementAnchors)
        {
            if (anchor == null) continue;
            Gizmos.color = Color.cyan;
            Gizmos.matrix = Matrix4x4.TRS(anchor.position, anchor.rotation, Vector3.one);
            Gizmos.DrawWireCube(Vector3.up * 0.112f, Vector3.one * 0.224f);
            Gizmos.DrawRay(Vector3.zero, Vector3.forward * 0.3f);
            Gizmos.matrix = Matrix4x4.identity;
        }
        DrawUiAnchor(cashierUiAnchor, new Color(0.2f, 1f, 0.85f), new Vector3(0.72f, 0.52f, 0.03f));

        DrawRoutePoint(customerSpawnPoint, Color.cyan, 0.28f);
        DrawRoutePoint(customerWaitPoint, Color.yellow, 0.32f);
        DrawRoutePoint(customerExitPoint, new Color(1f, 0.35f, 0.2f), 0.28f);

        DrawCustomerPath(customerSpawnPoint, customerApproachPath, customerWaitPoint, Color.cyan);
        DrawCustomerPath(customerWaitPoint, customerDeparturePath, customerExitPoint, new Color(1f, 0.45f, 0.15f));
    }

    private static void DrawCustomerPath(Transform start, Transform[] path, Transform end, Color color)
    {
        Gizmos.color = color;
        Transform previous = start;
        foreach (Transform point in path)
        {
            if (point == null) continue;
            DrawRoutePoint(point, color, 0.2f);
            if (previous != null) Gizmos.DrawLine(previous.position, point.position);
            previous = point;
        }
        if (previous != null && end != null) Gizmos.DrawLine(previous.position, end.position);
    }

    private static void DrawUiAnchor(Transform anchor, Color color, Vector3 size)
    {
        if (anchor == null) return;
        Gizmos.color = color;
        if (anchor is RectTransform rect)
        {
            Gizmos.matrix = rect.localToWorldMatrix;
            Gizmos.DrawWireCube(rect.rect.center, rect.rect.size);
            Gizmos.matrix = Matrix4x4.identity;
            return;
        }
        Gizmos.matrix = Matrix4x4.TRS(anchor.position, anchor.rotation, Vector3.one);
        Gizmos.DrawWireCube(Vector3.zero, size);
        Gizmos.DrawRay(Vector3.zero, Vector3.back * 0.5f);
        Gizmos.matrix = Matrix4x4.identity;
    }

    private static void DrawRoutePoint(Transform point, Color color, float radius)
    {
        if (point == null) return;
        Gizmos.color = color;
        Gizmos.DrawWireSphere(point.position, radius);
    }

    private static void EnsureEventSystem()
    {
        EventSystem eventSystem = EventSystem.current;
        if (eventSystem == null)
        {
            GameObject eventSystemObject = new GameObject("EventSystem (Popcorn Gameplay)");
            eventSystem = eventSystemObject.AddComponent<EventSystem>();
        }

        // An EventSystem alone cannot turn mouse input into pointer events. This
        // scene builds its UI at runtime, so repair an existing incomplete
        // EventSystem as well as configuring one created above.
        InputSystemUIInputModule inputModule = eventSystem.GetComponent<InputSystemUIInputModule>();
        if (inputModule == null)
            inputModule = eventSystem.gameObject.AddComponent<InputSystemUIInputModule>();

        inputModule.enabled = true;
        if (inputModule.point == null || inputModule.point.action == null ||
            inputModule.leftClick == null || inputModule.leftClick.action == null)
            inputModule.AssignDefaultActions();

        // The FPS camera locks the cursor. The default OutsideScreen setting
        // moves UI pointer events to (-1, -1), making visible buttons unclickable.
        inputModule.cursorLockBehavior = InputSystemUIInputModule.CursorLockBehavior.ScreenCenter;
        foreach (BaseInputModule otherModule in eventSystem.GetComponents<BaseInputModule>())
            if (otherModule != inputModule) otherModule.enabled = false;
    }

    private static Transform FindSceneObject(string objectName)
    {
        foreach (Transform candidate in FindObjectsByType<Transform>(FindObjectsInactive.Include))
        {
            if (candidate.name == objectName) return candidate;
        }
        return null;
    }

    private static IEnumerator DisableAuthoringCameraAfterPlayerSpawns()
    {
        // Player creation may take more than one frame, especially on a client.
        while (PlayerHealth.LocalInstance == null) yield return null;
        PlayerHealth player = PlayerHealth.LocalInstance;

        foreach (Camera camera in FindObjectsByType<Camera>(FindObjectsInactive.Exclude))
        {
            if (!camera.transform.IsChildOf(player.transform) && camera.GetComponentInParent<PlayerHealth>() == null)
            {
                AudioListener listener = camera.GetComponent<AudioListener>();
                if (listener != null) listener.enabled = false;
                camera.enabled = false;
            }
        }
    }
}

/// <summary>A reusable occupancy point; add more instances later for queues/counters.</summary>
public sealed class CounterSlot : MonoBehaviour
{
    public bool IsOccupied => ActiveCustomer != null;
    public PopcornCustomer ActiveCustomer { get; private set; }

    private Vector3 spawnPosition;
    private Vector3 waitPosition;
    private Vector3 exitPosition;
    private Transform[] approachPath = new Transform[0];
    private Transform[] departurePath = new Transform[0];
    private Quaternion facing = Quaternion.identity;

    public void ConfigureRoute(Transform[] approach, Transform[] departure, Quaternion waitFacing)
    {
        approachPath = approach;
        departurePath = departure;
        facing = waitFacing;
    }

    public void Configure(Vector3 spawn, Vector3 wait, Vector3 exit)
    {
        spawnPosition = spawn;
        waitPosition = wait;
        exitPosition = exit;
    }

    public PopcornCustomer Occupy(PopcornGameManager manager, PopcornCustomerType type, PopcornFlavor order)
        => Occupy(manager, PopcornOrderState.Create(0, type, order));

    public PopcornCustomer Occupy(PopcornGameManager manager, PopcornOrderState order)
    {
        if (IsOccupied) return null;

        string customerName = $"{order.customerType}{(order.chooseAny ? " Choice" : "")} Customer";
        bool ghost = order.customerType == PopcornCustomerType.Ghost;
        // Humans and ghosts both use an NPC model (picked from the synced order id so every
        // client sees the same one, feet kept on the floor by CustomerModelVisual). Ghosts pick
        // from the GhostNPC list; with no model configured either falls back to a tinted capsule.
        // 4 Dec: a customer from the line starts AT the counter (it already walked up), with its own model.
        Vector3 start = order.atCounter ? waitPosition : spawnPosition;
        CustomerModelVisual model = CustomerModelVisual.TryCreate(customerName, start,
            Quaternion.identity, order.Seed, true, PopcornCustomer.PromptGapAboveHead, true, ghost);
        GameObject customerObject;
        if (model != null) customerObject = model.gameObject;
        else
        {
            customerObject = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            customerObject.name = customerName;
            customerObject.transform.position = start;
            customerObject.transform.localScale = new Vector3(0.75f, 1f, 0.75f);
            CustomerAppearance.Apply(customerObject.GetComponent<Renderer>(), ghost);
        }

        ActiveCustomer = customerObject.AddComponent<PopcornCustomer>();
        ActiveCustomer.Configure(manager, this, order, waitPosition, exitPosition);
        ActiveCustomer.ConfigureRoute(approachPath, departurePath, facing);
        if (order.atCounter) ActiveCustomer.StartAtCounter();
        return ActiveCustomer;
    }

    public void Vacate(PopcornCustomer customer)
    {
        if (ActiveCustomer == customer) ActiveCustomer = null;
    }
}

public sealed class PopcornCustomer : MonoBehaviour, IInteractable, IInteractionHighlight
{
    private enum CustomerState { WalkingIn, Waiting, WalkingOut }
    /// <summary>Gap between the top of an NPC model's head and the centre of its submit prompt.</summary>
    public const float PromptGapAboveHead = 0.25f;

    public PopcornOrderState OrderState { get; private set; }
    public PopcornCustomerType CustomerType => OrderState.customerType;
    public PopcornFlavor Order => OrderState.first;
    public void UpdateOrder(PopcornOrderState order) => OrderState = order;

    private PopcornGameManager manager;
    private CounterSlot slot;
    private Vector3 waitPosition;
    private Vector3 exitPosition;
    private CustomerState state;
    private Collider interactionCollider;
    private Canvas submitPrompt;
    private PopcornMinigameBootstrap movementSettings;
    private Transform[] approachPath = new Transform[0];
    private Transform[] departurePath = new Transform[0];
    private Quaternion waitFacing = Quaternion.identity;
    private int waypoint;
    private CustomerModelVisual model;

    public void ConfigureRoute(Transform[] approach, Transform[] departure, Quaternion facing)
    {
        approachPath = approach;
        departurePath = departure;
        waitFacing = facing;
    }

    public void Configure(PopcornGameManager owner, CounterSlot ownerSlot, PopcornOrderState order, Vector3 wait, Vector3 exit)
    {
        manager = owner;
        slot = ownerSlot;
        movementSettings = ownerSlot.GetComponent<PopcornMinigameBootstrap>();
        OrderState = order;
        waitPosition = wait;
        exitPosition = exit;
        state = CustomerState.WalkingIn;
        model = GetComponent<CustomerModelVisual>();
        interactionCollider = GetComponent<Collider>();
        interactionCollider.enabled = false;
        BuildSubmitPrompt();
    }

    private void BuildSubmitPrompt()
    {
        GameObject promptObject = new GameObject("Customer Submit Prompt", typeof(RectTransform), typeof(Canvas));
        // NPC model: the label anchor already sits just above the head. Capsule: 1.45 m above its centre.
        Transform anchor = model != null ? model.LabelAnchor : transform;
        promptObject.transform.SetParent(anchor, false);
        promptObject.transform.localPosition = model != null ? Vector3.zero : Vector3.up * 1.45f;
        // Compensate for the parent's scale so the label has the same world size on every customer.
        promptObject.transform.localScale = new Vector3(0.002f / anchor.lossyScale.x,
            0.002f / anchor.lossyScale.y, 0.002f / anchor.lossyScale.z);
        promptObject.GetComponent<RectTransform>().sizeDelta = new Vector2(300f, 80f);
        submitPrompt = promptObject.GetComponent<Canvas>();
        submitPrompt.renderMode = RenderMode.WorldSpace;
        GameObject panel = UiFactory.CreatePanel("Backdrop", promptObject.transform, new Color(0.025f, 0.04f, 0.05f, 0.95f));
        panel.GetComponent<Image>().raycastTarget = false;
        UiFactory.Stretch(panel.GetComponent<RectTransform>());
        TMP_Text text = UiFactory.CreateText("Submit Label", panel.transform, "[E] Submit order", 34f, Color.white);
        text.alignment = TextAlignmentOptions.Center;
        UiFactory.Stretch(text.rectTransform);
        submitPrompt.enabled = false;
    }

    private void LateUpdate()
    {
        if (submitPrompt == null || !submitPrompt.enabled) return;
        PlayerHealth player = PlayerHealth.LocalInstance;
        Camera camera = player != null ? player.GetComponentInChildren<Camera>() : null;
        if (camera != null) submitPrompt.transform.rotation = camera.transform.rotation;
    }

    public void SetHighlighted(bool highlighted)
    {
        if (submitPrompt != null) submitPrompt.enabled = highlighted && CanInteract();
    }

    private void Update()
    {
        if (state == CustomerState.Waiting) return;
        if (MatchDirector.WorldPaused) return; // 4 Dec: frozen while the VIP is here

        Vector3 target = state == CustomerState.WalkingIn ? waitPosition : exitPosition;
        Transform[] path = state == CustomerState.WalkingIn ? approachPath : departurePath;
        while (waypoint < path.Length && path[waypoint] == null) waypoint++;
        if (waypoint < path.Length) target = path[waypoint].position;
        float walkSpeed = movementSettings != null ? movementSettings.CustomerWalkSpeed : 2.2f;
        transform.position = Vector3.MoveTowards(transform.position, target, walkSpeed * Time.deltaTime);
        Vector3 flatDirection = target - transform.position;
        flatDirection.y = 0f;
        if (flatDirection.sqrMagnitude > 0.01f)
            transform.rotation = Quaternion.Slerp(transform.rotation, Quaternion.LookRotation(flatDirection), 8f * Time.deltaTime);

        if ((transform.position - target).sqrMagnitude > 0.01f) return;
        if (waypoint < path.Length) { waypoint++; return; }

        if (state == CustomerState.WalkingIn)
        {
            state = CustomerState.Waiting;
            if (model != null) model.SetWalking(false);
            interactionCollider.enabled = true;
            // The authored wait anchor determines which side of this map's counter to face.
            transform.rotation = waitFacing;
            manager.CustomerReady(this);
        }
        else
        {
            slot.Vacate(this);
            manager.CustomerFinishedLeaving(this);
            Destroy(gameObject);
        }
    }

    /// <summary>4 Dec: it came up from the line: it stands at the counter now, ready to order.</summary>
    public void StartAtCounter()
    {
        transform.SetPositionAndRotation(waitPosition, waitFacing);
        state = CustomerState.Waiting;
        if (model != null) model.SetWalking(false);
        interactionCollider.enabled = true;
        manager.CustomerReady(this);
    }

    /// <summary>4 Dec: a CustomerJourney walker took this customer over: gone at once (no walk out).</summary>
    public void HandOff()
    {
        SetHighlighted(false);
        slot.Vacate(this);
        manager.CustomerFinishedLeaving(this);
        Destroy(gameObject);
    }

    public void BeginLeaving()
    {
        if (state == CustomerState.WalkingOut) return;
        SetHighlighted(false);
        interactionCollider.enabled = false;
        state = CustomerState.WalkingOut;
        if (model != null) model.SetWalking(true);
        waypoint = 0;
    }

    // The customer owns its world prompt; avoid also showing a duplicate at the crosshair.
    public string GetInteractionPrompt() => string.Empty;
    public bool CanInteract() => state == CustomerState.Waiting;
    public void Interact(GameObject interactor)
    {
        if (CanInteract()) manager.TryServe(this, interactor);
    }
    public Transform GetTransform() => transform;

    private void OnDisable() => SetHighlighted(false);
}

public sealed class PopcornGameManager : MonoBehaviour
{
    private PopcornItemHoldingSystem holder;
    private CounterSlot counterSlot;
    private TMP_Text orderText;
    private TMP_Text feedbackText;
    private int score;
    private uint localOrderId;
    private readonly QuestOrderDirector localOrderDirector = new QuestOrderDirector();
    private float delayBetweenCustomers;
    private Coroutine feedbackRoutine;
    private Canvas cashierCanvas;
    private Transform cashierDisplayPlacement;
    private Transform cashierDisplayRoot;
    private PopcornNetSync boundSync;

    public void Configure(PopcornItemHoldingSystem itemHolder, CounterSlot slot, Transform cashier,
        Transform cashierPlacement, float nextDelay)
    {
        holder = itemHolder;
        counterSlot = slot;
        delayBetweenCustomers = nextDelay;
        BuildCashierScreen(cashier, cashierPlacement);
        PlayerHealth.LocalInstanceChanged += BindWorldUiCamera;
        BindWorldUiCamera(PlayerHealth.LocalInstance);
        StartCoroutine(SpawnNextCustomerAfter(0.8f));
    }

    private void BuildCashierScreen(Transform cashier, Transform placement)
    {
        cashierDisplayPlacement = placement;
        cashierDisplayRoot = new GameObject("Cashier Display Placement").transform;
        // 28 Nov (Atiroj): the cashier prop can be squashed (non-uniform scale) and tilted.
        // A child turned under it gets sheared, so hang the display on the nearest parent
        // that is not squashed.
        cashierDisplayRoot.SetParent(UnsquashedParent(cashier), false);
        // Start at unit world scale so the factory keeps its usual pixel size.
        // Scale the shared parent afterwards: UI Hub skins and replacement designs
        // then inherit the anchor size without overwriting their own transforms.
        cashierDisplayRoot.SetPositionAndRotation(placement.position, placement.rotation);
        Vector3 parentScale = cashierDisplayRoot.parent != null ? cashierDisplayRoot.parent.lossyScale : Vector3.one;
        cashierDisplayRoot.localScale = new Vector3(
            1f / Mathf.Max(0.0001f, Mathf.Abs(parentScale.x)),
            1f / Mathf.Max(0.0001f, Mathf.Abs(parentScale.y)),
            1f / Mathf.Max(0.0001f, Mathf.Abs(parentScale.z)));
        cashierCanvas = UiFactory.CreateWorldCanvas("Order Screen (World Space)", cashierDisplayRoot,
            placement, new Vector2(600f, 350f));
        UpdateCashierDisplayPlacement();

        GameObject panel = UiFactory.CreatePanel("Cashier Display", cashierCanvas.transform, new Color(0.025f, 0.08f, 0.085f, 0.97f));
        UiFactory.Stretch(panel.GetComponent<RectTransform>());

        orderText = UiFactory.CreateText("Order Text", panel.transform, "WAITING FOR CUSTOMER...", 36f, new Color(0.8f, 1f, 0.9f));
        orderText.alignment = TextAlignmentOptions.Center;
        orderText.enableAutoSizing = true;
        orderText.fontSizeMin = 24f;
        orderText.fontSizeMax = 36f;
        UiFactory.SetRect(orderText.rectTransform, new Vector2(0.04f, 0.24f), new Vector2(0.96f, 0.96f));

        feedbackText = UiFactory.CreateText("Feedback Text", panel.transform, string.Empty, 30f, Color.white);
        feedbackText.alignment = TextAlignmentOptions.Center;
        UiFactory.SetRect(feedbackText.rectTransform, new Vector2(0.05f, 0.03f), new Vector2(0.95f, 0.23f));
    }

    private void LateUpdate() => UpdateCashierDisplayPlacement();

    private void UpdateCashierDisplayPlacement()
    {
        if (cashierDisplayPlacement == null || cashierDisplayRoot == null) return;
        if (cashierDisplayPlacement is RectTransform placementRect)
        {
            Rect bounds = placementRect.rect;
            Vector3 center = placementRect.TransformPoint(bounds.center);
            Vector3 across = placementRect.TransformVector(Vector3.right * bounds.width);
            Vector3 upward = placementRect.TransformVector(Vector3.up * bounds.height);
            // 28 Nov (Atiroj): use the plane the anchor's gizmo really shows. Under a squashed,
            // tilted parent the gizmo is skewed and .rotation alone faces another way (the
            // second, white frame seen in Play mode).
            Vector3 facing = Vector3.Cross(across, upward);
            Quaternion rotation = facing.sqrMagnitude > 1e-12f && upward.sqrMagnitude > 1e-12f
                ? Quaternion.LookRotation(facing, upward) : placementRect.rotation;
            cashierDisplayRoot.SetPositionAndRotation(center, rotation);
            float width = across.magnitude;
            float height = upward.magnitude;
            var displayRect = (RectTransform)cashierCanvas.transform;
            Vector2 size = new Vector2(width, height) / UiFactory.WorldUnitsPerPixel;
            if (displayRect.sizeDelta != size) displayRect.sizeDelta = size;
            return;
        }

        cashierDisplayRoot.SetPositionAndRotation(cashierDisplayPlacement.position, cashierDisplayPlacement.rotation);
        Vector3 parentScale = cashierDisplayRoot.parent != null
            ? cashierDisplayRoot.parent.lossyScale : Vector3.one;
        Vector3 scale = cashierDisplayPlacement.localScale;
        cashierDisplayRoot.localScale = new Vector3(
            scale.x / Mathf.Max(0.0001f, Mathf.Abs(parentScale.x)),
            scale.y / Mathf.Max(0.0001f, Mathf.Abs(parentScale.y)),
            scale.z / Mathf.Max(0.0001f, Mathf.Abs(parentScale.z)));
    }

    /// <summary>28 Nov: the nearest of this transform and its parents with an even scale (or none).</summary>
    private static Transform UnsquashedParent(Transform from)
    {
        for (Transform t = from; t != null; t = t.parent)
        {
            Vector3 s = t.lossyScale;
            float min = Mathf.Min(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            float max = Mathf.Max(Mathf.Abs(s.x), Mathf.Abs(s.y), Mathf.Abs(s.z));
            if (min > 0.0001f && max / min < 1.001f) return t;
        }
        return null;
    }

    private void BindWorldUiCamera(PlayerHealth player)
    {
        Camera localCamera = player != null ? player.GetComponentInChildren<Camera>(true) : null;
        if (cashierCanvas != null) cashierCanvas.worldCamera = localCamera;
    }

    private void Update()
    {
        if (counterSlot == null) return;
        PopcornNetSync sync = PopcornNetSync.Instance;
        if (boundSync == sync)
        {
            if (sync != null && sync.CustomerWaiting) SeatCustomerFromSync();
            return;
        }
        UnbindSync();
        if (sync == null) return;
        boundSync = sync;
        sync.OrderChanged += OnSyncOrderChanged;
        sync.ScoreChanged += OnSyncScoreChanged;
        sync.LocalServeResult += OnSyncServeResult;
        OnSyncScoreChanged(sync.Score, sync.OrdersToComplete);
        OnSyncOrderChanged();
    }

    private void OnDisable() => UnbindSync();

    private void UnbindSync()
    {
        localOrderDirector.Reset();
        if (boundSync != null)
        {
            boundSync.OrderChanged -= OnSyncOrderChanged;
            boundSync.ScoreChanged -= OnSyncScoreChanged;
            boundSync.LocalServeResult -= OnSyncServeResult;
        }
        boundSync = null;
    }

    private void OnDestroy()
    {
        PlayerHealth.LocalInstanceChanged -= BindWorldUiCamera;
    }

    private IEnumerator SpawnNextCustomerAfter(float delay)
    {
        yield return new WaitForSeconds(delay);
        // 4 Dec: wait until the first customer in the line (CustomerJourney) has stepped up to the counter.
        // Each check also calls them up. Other PCs get Fresh at once and only show what the server sends.
        while (GhostCounterGate.PopcornHeld || MatchDirector.WorldPaused // 31 Oct ghost holds the counter / 4 Dec VIP is here
               || CustomerJourney.ServerPoll(CustomerJourney.Counter.Food) == CustomerJourney.Next.Hold)
            yield return null;
        if (counterSlot.IsOccupied) yield break;

        // MULTIPLAYER: the SERVER picks who walks in and what they want, so all
        // six machines show the same customer. Only the server runs this half;
        // clients build their local customer from the replicated order when
        // PopcornNetSync raises OrderChanged.
        if (PopcornNetSync.Instance != null && !NetworkMode.HasServerAuthority(PopcornNetSync.Instance))
            yield break;

        if (PopcornNetSync.Instance != null)
        {
            PopcornNetSync.Instance.ServerSeatCustomer();
            // 4 Dec: nobody came up after all (the line changed this frame): ask again soon.
            if (!PopcornNetSync.Instance.CustomerWaiting) { StartCoroutine(SpawnNextCustomerAfter(0.5f)); yield break; }
            SeatCustomerFromSync();
            yield break;
        }

        // No net sync in the scene: use the same guarantees locally.
        bool ghostOnly = MapRuleVip.HumansGone; // 4 Dec
        PopcornCustomerType type = ghostOnly || Random.value >= 0.5f ? PopcornCustomerType.Ghost : PopcornCustomerType.Human;
        PopcornOrderState order = localOrderDirector.NextFood(++localOrderId, type, 0.3f, ghostOnly);

        counterSlot.Occupy(this, order);
        TaskTimer.Begin(TimerKey);
        RefreshOrderDisplay(counterSlot.ActiveCustomer);
    }

    /// <summary>
    /// Key for the task stopwatch. Lives here rather than only on PopcornNetSync
    /// so the timer records whether or not the scene has the net-sync component
    /// — the first version only hooked the networked path and silently measured
    /// nothing in a plain test scene.
    /// </summary>
    private string TimerKey => PopcornNetSync.Instance != null ? PopcornNetSync.Instance.ZoneID : "popcorn_local";

    /// <summary>
    /// Builds this machine's copy of the customer from the replicated order.
    /// The visual is local on purpose: an NPC that walks to a counter and stands
    /// there does not need a NetworkIdentity, and spawning one per client keeps
    /// the customer prefab out of NetworkManager.spawnPrefabs.
    /// </summary>
    private void SeatCustomerFromSync()
    {
        PopcornNetSync sync = PopcornNetSync.Instance;
        if (sync == null || !sync.CustomerWaiting || sync.CurrentOrder == PopcornFlavor.None) return;
        if (counterSlot.IsOccupied)
        {
            if (counterSlot.ActiveCustomer.OrderState.id == sync.Order.id)
            {
                counterSlot.ActiveCustomer.UpdateOrder(sync.Order);
                RefreshOrderDisplay(counterSlot.ActiveCustomer);
            }
            else counterSlot.ActiveCustomer.BeginLeaving();
            return;
        }

        counterSlot.Occupy(this, sync.Order);
        TaskTimer.Begin(TimerKey);
        RefreshOrderDisplay(counterSlot.ActiveCustomer);
    }

    private void OnSyncOrderChanged()
    {
        PopcornNetSync sync = PopcornNetSync.Instance;
        if (sync == null) return;

        if (sync.CustomerWaiting) SeatCustomerFromSync();
        else if (counterSlot.ActiveCustomer != null)
        {
            orderText.text = sync.Order.Complete ? "ORDER COMPLETE" : "ORDER ENDED";
            // 4 Dec: the walker already stands where the customer was: remove this one now.
            if (sync.Order.handedOff && counterSlot.ActiveCustomer.OrderState.id == sync.Order.id) counterSlot.ActiveCustomer.HandOff();
            else counterSlot.ActiveCustomer.BeginLeaving();
        }
    }

    private void OnSyncScoreChanged(int newScore, int target)
    {
        score = newScore;
    }

    private void OnSyncServeResult(bool correct, string message)
    {
        ShowFeedback(message, correct ? new Color(0.22f, 1f, 0.35f) : new Color(1f, 0.2f, 0.18f));
    }

    public void PlayOrderResult(bool correct)
    {
        if (isActiveAndEnabled && cashierCanvas != null && !Application.isBatchMode)
            StartCoroutine(PlayOrderResultAfterFeedback(correct, cashierCanvas.transform.position));
    }

    private IEnumerator PlayOrderResultAfterFeedback(bool correct, Vector3 position)
    {
        // Let the green completion feedback render before starting the counter sound.
        yield return null;
        AudioManager.Instance?.Play(correct ? "CompleteOrder1" : "failorder2", position, gameObject.scene);
    }

    public void CustomerReady(PopcornCustomer customer)
    {
        if (customer == null || customer != counterSlot.ActiveCustomer) return;
        RefreshOrderDisplay(customer);
    }

    private void RefreshOrderDisplay(PopcornCustomer customer)
    {
        // A replicated order exists while its local customer is still walking in.
        // Reveal it only after that customer has reached the counter (Waiting).
        string text = customer != null && customer.CanInteract()
            ? customer.OrderState.Label() : "WAITING FOR CUSTOMER...";
        if (orderText.text != text) orderText.text = text;
    }

    public void TryServe(PopcornCustomer customer, GameObject interactor)
    {
        if (customer == null || customer != counterSlot.ActiveCustomer || !customer.CanInteract()) return;
        if (!holder.CanServe || holder.SubmissionPending)
        {
            ShowFeedback("Pick up and fill a bucket or cup first", new Color(1f, 0.78f, 0.15f));
            return;
        }

        PlayerHealth server = interactor != null ? interactor.GetComponentInParent<PlayerHealth>() : PlayerHealth.LocalInstance;

        // MULTIPLAYER: this machine no longer decides whether the order was
        // right. It reports what the player handed over and the SERVER answers
        // — scoring here would give six players six different scores, and would
        // let a modified client hand itself zone progress that now decides
        // whether the team survives the night.
        if (PopcornNetSync.Instance != null)
        {
            if (holder.BeginSubmission()) PopcornNetSync.Instance.RequestServe(customer.OrderState.id, holder.StateRevision);
            return;
        }

        // No net sync present (pure sandbox): original local behaviour.


        PopcornOrderState order = customer.OrderState;
        bool ghostMixed = holder.GhostMixed;
        PopcornFlavor served = holder.Consume();
        int entry = order.Match(served, ghostMixed);
        bool correct = entry >= 0;
        if (correct)
        {
            localOrderDirector.RecordSale(PopcornRecipe.IsDrink(served) ? ZoneTaskKind.Water : ZoneTaskKind.Popcorn,
                served, -1, order.customerType == PopcornCustomerType.Ghost);
            score++;
            order.Accept(entry);
            customer.UpdateOrder(order);
            ZoneTaskList.ServerReportSale(PopcornRecipe.IsDrink(served) ? ZoneTaskKind.Water : ZoneTaskKind.Popcorn,
                served, -1, order.customerType == PopcornCustomerType.Ghost);
            if (MatchDirector.Instance != null && server != null) MatchDirector.Instance.ServerReportTaskCompleted(server.netIdentity);
            orderText.text = order.Label();
            ShowFeedback(order.Complete ? "Order complete" : "Item delivered · More items needed", new Color(0.22f, 1f, 0.35f));
            if (!order.Complete) return;
        }
        else
        {
            ShowFeedback("Incorrect", new Color(1f, 0.2f, 0.18f));

            if (customer.CustomerType == PopcornCustomerType.Ghost)
            {
                PlayerHealth health = interactor != null ? interactor.GetComponentInParent<PlayerHealth>() : PlayerHealth.LocalInstance;
                if (health == null) health = PlayerHealth.LocalInstance;
                if (health != null) health.TakeDamage(10f);
            }
        }

        localOrderDirector.ResolveCustomer(correct);
        TaskTimer.Complete(TimerKey, TimerKey, server != null ? server.name : "player", correct);
        orderText.text = correct ? "ORDER COMPLETE" : "ORDER ENDED";
        PlayOrderResult(correct);
        customer.BeginLeaving();
    }

    public void CustomerFinishedLeaving(PopcornCustomer customer)
    {
        orderText.text = "WAITING FOR CUSTOMER...";
        StartCoroutine(SpawnNextCustomerAfter(delayBetweenCustomers));
    }

    private void ShowFeedback(string message, Color color)
    {
        if (feedbackRoutine != null) StopCoroutine(feedbackRoutine);
        feedbackRoutine = StartCoroutine(ShowFeedbackForFiveSeconds(message, color));
    }

    private IEnumerator ShowFeedbackForFiveSeconds(string message, Color color)
    {
        feedbackText.text = message;
        feedbackText.color = color;
        yield return new WaitForSeconds(5f);
        feedbackText.text = string.Empty;
        feedbackRoutine = null;
    }
}

/// <summary>Lets the same world-space UI Button respond to mouse clicks or the existing E interaction ray.</summary>
public sealed class WorldButtonInteractable : MonoBehaviour, IInteractable, IInteractionHighlight,
    IPointerEnterHandler, IPointerExitHandler, ICanvasRaycastFilter
{
    private Button button;
    private string prompt;
    private Outline hoverOutline;
    private bool gazeHighlighted;
    private bool pointerHighlighted;
    private bool selected;
    private BoxCollider interactionCollider;

    public static WorldButtonInteractable Attach(Button target, string interactionPrompt)
    {
        BoxCollider collider = target.gameObject.AddComponent<BoxCollider>();
        RectTransform rect = target.GetComponent<RectTransform>();
        collider.size = new Vector3(rect.rect.width, rect.rect.height, 10f);

        WorldButtonInteractable interactable = target.gameObject.AddComponent<WorldButtonInteractable>();
        interactable.button = target;
        interactable.prompt = interactionPrompt;
        interactable.interactionCollider = collider;
        interactable.ResizeCollider();

        Outline outline = target.gameObject.AddComponent<Outline>();
        outline.effectColor = new Color(1f, 0.94f, 0.45f, 1f);
        outline.effectDistance = new Vector2(6f, -6f);
        outline.useGraphicAlpha = true;
        outline.enabled = false;
        interactable.hoverOutline = outline;
        return interactable;
    }

    private void OnRectTransformDimensionsChange() => ResizeCollider();

    private void ResizeCollider()
    {
        if (interactionCollider == null) return;
        Rect rect = ((RectTransform)transform).rect;
        interactionCollider.size = new Vector3(rect.width, rect.height, 10f);
        interactionCollider.center = new Vector3(rect.center.x, rect.center.y, 0f);
    }

    public string DisplayName
    {
        get
        {
            TMP_Text label = button != null ? button.GetComponentInChildren<TMP_Text>() : null;
            return label != null ? label.text : name;
        }
    }
    public string GetInteractionPrompt() => prompt;
    public bool CanInteract() => isActiveAndEnabled && button != null && button.IsActive() && button.IsInteractable();
    public bool IsRaycastLocationValid(Vector2 screenPoint, Camera eventCamera)
    {
        PlayerHealth player = PlayerHealth.LocalInstance;
        if (player == null || player.IsDead || player.IsDowned || eventCamera == null || !CanInteract()) return false;
        PlayerInteractor interactor = player.GetComponent<PlayerInteractor>();
        if (interactor == null) return false;
        Ray ray = eventCamera.ScreenPointToRay(screenPoint);
        ray.origin = eventCamera.transform.position;
        return ReferenceEquals(interactor.GetInteractableAlongRay(ray), this);
    }
    public void Interact(GameObject interactor)
    {
        if (CanInteract()) button.onClick.Invoke();
    }
    public Transform GetTransform() => transform;

    public void SetHighlighted(bool highlighted)
    {
        gazeHighlighted = highlighted;
        RefreshHighlight();
    }

    public void SetSelected(bool isSelected)
    {
        selected = isSelected;
        RefreshHighlight();
    }

    public void OnPointerEnter(PointerEventData eventData)
    {
        pointerHighlighted = true;
        RefreshHighlight();
    }

    public void OnPointerExit(PointerEventData eventData)
    {
        pointerHighlighted = false;
        RefreshHighlight();
    }

    private void OnDisable()
    {
        gazeHighlighted = false;
        pointerHighlighted = false;
        RefreshHighlight();
    }

    private void RefreshHighlight()
    {
        if (hoverOutline != null)
        {
            hoverOutline.enabled = selected || gazeHighlighted || pointerHighlighted;
            hoverOutline.effectColor = selected ? new Color(1f, 0.85f, 0.1f) : Color.white;
            hoverOutline.effectDistance = selected ? new Vector2(8f, -8f) : new Vector2(3f, -3f);
        }
    }
}

/// <summary>
/// Toggles between FPS look and a visible cursor for direct world-UI clicking.
/// 20 Oct (Mr.k): was Tab; Tab is now the player list. The key is "Free / lock mouse"
/// in Settings > Controls and has NO key by default (world buttons work with E).
/// </summary>
public sealed class PopcornUiCursorController : MonoBehaviour
{
    private void Update()
    {
        // The Esc menu owns the cursor while it is open. Lobby panels / shop too,
        // including the frame one closes (else this re-frees the mouse right after).
        if (GameplayInput.Blocked || OverlayPanels.BlocksEscape) return;

        if (!Keybinds.WasPressed(GameAction.FreeMouse)) return;

        bool unlock = Cursor.lockState == CursorLockMode.Locked;
        Cursor.lockState = unlock ? CursorLockMode.None : CursorLockMode.Locked;
        Cursor.visible = unlock;
    }
}

internal static class UiFactory
{
    public const float WorldUnitsPerPixel = 0.001f;

    public static Canvas CreateWorldCanvas(string name, Transform physicalParent, Transform placement, Vector2 size)
    {
        GameObject canvasObject = new GameObject(name, typeof(RectTransform), typeof(Canvas), typeof(GraphicRaycaster));
        canvasObject.transform.SetParent(physicalParent, true);
        canvasObject.transform.SetPositionAndRotation(placement.position, placement.rotation);
        // Authored ProBuilder props often have non-uniform scale. Keep UI pixels
        // at a consistent world size instead of stretching them with the mesh.
        canvasObject.transform.localScale = Vector3.one;
        Vector3 inheritedScale = canvasObject.transform.lossyScale;
        canvasObject.transform.localScale = new Vector3(
            WorldUnitsPerPixel / Mathf.Max(0.0001f, Mathf.Abs(inheritedScale.x)),
            WorldUnitsPerPixel / Mathf.Max(0.0001f, Mathf.Abs(inheritedScale.y)),
            WorldUnitsPerPixel / Mathf.Max(0.0001f, Mathf.Abs(inheritedScale.z)));

        RectTransform rect = canvasObject.GetComponent<RectTransform>();
        rect.sizeDelta = size;
        Canvas canvas = canvasObject.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.WorldSpace;
        canvas.sortingOrder = 20;
        // The authored anchors may be rotated to fit either side of a prop.
        // If the controls are visible, they should be clickable from that side.
        canvasObject.GetComponent<GraphicRaycaster>().ignoreReversedGraphics = false;
        return canvas;
    }

    public static GameObject CreatePanel(string name, Transform parent, Color color)
    {
        GameObject panel = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
        panel.transform.SetParent(parent, false);
        panel.GetComponent<Image>().color = color;
        panel.GetComponent<Image>().raycastTarget = false;
        return panel;
    }

    public static TMP_Text CreateText(string name, Transform parent, string value, float size, Color color)
    {
        GameObject textObject = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
        textObject.transform.SetParent(parent, false);
        TextMeshProUGUI text = textObject.GetComponent<TextMeshProUGUI>();
        text.isRightToLeftText = false;
        text.text = value;
        text.fontSize = size;
        text.color = color;
        text.enableAutoSizing = true;
        text.fontSizeMin = Mathf.Max(12f, size * 0.55f);
        text.fontSizeMax = size;
        text.raycastTarget = false;
        return text;
    }

    public static Button CreateButton(string name, Transform parent, string label, Color color)
    {
        GameObject buttonObject = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(Button));
        buttonObject.transform.SetParent(parent, false);
        Image image = buttonObject.GetComponent<Image>();
        image.color = Color.white;
        Button button = buttonObject.GetComponent<Button>();
        button.targetGraphic = image;
        ColorBlock colors = button.colors;
        colors.normalColor = color;
        colors.highlightedColor = Color.Lerp(color, Color.white, 0.25f);
        colors.pressedColor = Color.Lerp(color, Color.black, 0.25f);
        colors.selectedColor = colors.normalColor;
        button.colors = colors;
        // Flavor selection is explicit state, independent of EventSystem keyboard focus.
        button.navigation = new Navigation { mode = Navigation.Mode.None };

        TMP_Text text = CreateText("Label", buttonObject.transform, label, 38f, Color.white);
        text.fontStyle = FontStyles.Bold;
        text.alignment = TextAlignmentOptions.Center;
        Stretch(text.rectTransform);
        return button;
    }

    public static string ItemName(PopcornFlavor flavor) => PopcornRecipe.IsDrink(flavor) ? FlavorName(flavor).ToUpperInvariant() : FlavorName(flavor).ToUpperInvariant() + " POPCORN";

    public static string FlavorName(PopcornFlavor flavor) => flavor == PopcornFlavor.Drink ? "Water" : flavor == PopcornFlavor.OrangeJuice ? "Orange Juice" : flavor == PopcornFlavor.Ghost ? "Ghost Flavor" : flavor.ToString();

    public static void SetRect(RectTransform rect, Vector2 min, Vector2 max)
    {
        rect.anchorMin = min;
        rect.anchorMax = max;
        rect.offsetMin = Vector2.zero;
        rect.offsetMax = Vector2.zero;
    }

    public static void Stretch(RectTransform rect) => SetRect(rect, Vector2.zero, Vector2.one);
}
