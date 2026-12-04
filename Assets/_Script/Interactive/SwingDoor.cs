using Mirror;
using UnityEngine;

/// <summary>
/// 4 Dec 2026 (Mr.k): a SWING door on a hinge, like a real restroom stall door.
///   - It always opens INTO the stall: from outside you PUSH it, from inside you PULL it.
///     (This object's blue Z arrow points OUT of the stall.)
///   - Look at it and press E: it swings open. Press E again: it swings shut.
///   - Server decides (SyncVar), every PC plays the same swing. Late joiners see the right state.
///   - Locked (tick "Locked" or ServerSetLocked): E only rattles it, it never opens.
/// Made by Tools > Pre-Thesis > One Step > Toilet Stall Doors. The tool puts the door model
/// (the Staff room door, CinemaScreenRoomDoor) under "Hinge" and sizes it to the old stall door.
/// Designers: change Open Degrees (minus = the other way), Swing Seconds and the prompts freely.
/// </summary>
[DisallowMultipleComponent]
public sealed class SwingDoor : InteractableBase
{
    [Tooltip("The part that turns (around its own up axis). Set by the setup tool.")]
    [SerializeField] private Transform hinge;
    [Tooltip("How far it opens. Plus = into the stall (away from the blue Z arrow). Minus = the other way.")]
    [SerializeField, Range(-170f, 170f)] private float openDegrees = 90f;
    [SerializeField, Min(0.05f)] private float swingSeconds = 0.55f;
    [SerializeField] private string pushPrompt = "Press E: push";
    [SerializeField] private string pullPrompt = "Press E: pull";
    [SerializeField] private string closePrompt = "Press E: close";
    [Tooltip("Seconds between two presses (stops double toggles).")]
    [SerializeField, Min(0f)] private float pressCooldown = 0.35f;

    [Header("Locked")]
    [Tooltip("On = it never opens. E plays a rattle (tries to open, cannot).")]
    [SyncVar, SerializeField] private bool locked;
    [SerializeField] private string lockedLine = "It's locked.";
    [Tooltip("How far it tugs open before it stops (degrees).")]
    [SerializeField, Min(0f)] private float rattleDegrees = 4f;
    [SerializeField, Min(0.1f)] private float rattleSeconds = 0.55f;

    [Header("Info (set by the setup tool)")]
    [Tooltip("The old stall door this one replaced (switched off).")]
    [SerializeField] private GameObject replaced;

    [SyncVar(hook = nameof(OnOpenChanged))] private bool isOpen;

    private float open01;      // 0 = shut, 1 = open (local, animated)
    private float target01;
    private float rattleUntil = -1f;
    private double nextPress;
    private Quaternion closedRotation;
    private bool cached;

    public bool IsOpen => isOpen;
    public bool Locked => locked;
    public GameObject Replaced => replaced;

    protected override void Awake()
    {
        base.Awake();
        Cache();
        Apply(0f, 0f);
    }

    public override void OnStartClient()
    {
        base.OnStartClient();
        // Joined late: jump straight to the real state.
        target01 = open01 = isOpen ? 1f : 0f;
        Apply(open01, 0f);
    }

    private void Cache()
    {
        if (cached || hinge == null) return;
        cached = true;
        closedRotation = hinge.localRotation; // SHUT = how the hinge stands in the scene
    }

    // ---- Prompt (local) -----------------------------------------------------------------------

    public override string GetInteractionPrompt()
    {
        if (isOpen && !locked) return closePrompt;
        return LocalOutside() ? pushPrompt : pullPrompt;
    }

    /// <summary>LOCAL. The local player stands outside the stall (in front of the blue Z arrow).</summary>
    private bool LocalOutside()
    {
        PlayerHealth me = PlayerHealth.LocalInstance;
        if (me == null) return true;
        return Vector3.Dot(me.transform.position - transform.position, transform.forward) >= 0f;
    }

    // ---- Server -------------------------------------------------------------------------------

    /// <summary>SERVER (InteractableBase.Interact).</summary>
    protected override void OnInteracted(GameObject interactor)
    {
        double now = NetworkMode.IsOffline ? Time.timeAsDouble : NetworkTime.time;
        if (now < nextPress) return;
        nextPress = now + pressCooldown;
        if (locked)
        {
            // Everyone sees the rattle, only the one who pressed reads the line.
            if (NetworkMode.IsOffline) { PlayRattle(); RuleFx.Toast(lockedLine, 1.5f); return; }
            RpcRattle();
            if (interactor != null && interactor.TryGetComponent(out NetworkIdentity who) && who.connectionToClient != null)
                TargetLocked(who.connectionToClient);
            return;
        }
        isOpen = !isOpen;
        target01 = isOpen ? 1f : 0f; // Mirror runs no hook on the machine that set the SyncVar
    }

    /// <summary>SERVER. Open or shut from code (a rule, an NPC...).</summary>
    public void ServerSetOpen(bool open)
    {
        if (!NetworkMode.HasServerAuthority(this) || isOpen == open) return;
        isOpen = open;
        target01 = open ? 1f : 0f;
    }

    /// <summary>SERVER. Lock or unlock from code. Locking also shuts it. Unlocking does not open it.</summary>
    public void ServerSetLocked(bool value)
    {
        if (!NetworkMode.HasServerAuthority(this)) return;
        locked = value;
        if (value && isOpen) ServerSetOpen(false);
    }

    [ClientRpc]
    private void RpcRattle() => PlayRattle();

    [TargetRpc]
    private void TargetLocked(NetworkConnectionToClient target) => RuleFx.Toast(lockedLine, 1.5f);

    private void PlayRattle() => rattleUntil = Time.time + rattleSeconds;

    private void OnOpenChanged(bool oldValue, bool newValue) => target01 = newValue ? 1f : 0f;

    // ---- Every frame (local look) -------------------------------------------------------------

    private void Update()
    {
        if (rattleUntil > 0f)
        {
            float left = rattleUntil - Time.time;
            float tug = 0f;
            if (left <= 0f) rattleUntil = -1f;
            else
            {
                float t = 1f - left / rattleSeconds;                 // 0 -> 1: three quick tugs, each smaller
                tug = Mathf.Abs(Mathf.Sin(t * Mathf.PI * 3f)) * (1f - t * 0.6f) * rattleDegrees;
            }
            Apply(open01, tug);
            return;
        }
        if (Mathf.Approximately(open01, target01)) return;
        open01 = Mathf.MoveTowards(open01, target01, Time.deltaTime / swingSeconds);
        Apply(open01, 0f);
    }

    private void Apply(float t, float extraDegrees)
    {
        if (hinge == null) return;
        Cache();
        float eased = t * t * (3f - 2f * t); // smooth start and stop
        float angle = openDegrees * eased + Mathf.Sign(openDegrees) * extraDegrees;
        hinge.localRotation = closedRotation * Quaternion.Euler(0f, angle, 0f);
    }

#if UNITY_EDITOR
    /// <summary>Editor tool.</summary>
    public void EditorSetup(Transform hingePart, float degrees, GameObject oldDoor)
    {
        hinge = hingePart;
        openDegrees = degrees;
        replaced = oldDoor;
    }
#endif
}
