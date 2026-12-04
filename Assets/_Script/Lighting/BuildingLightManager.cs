using System.Collections.Generic;
using Mirror;
using UnityEngine;

/// <summary>Owns building power independently of any ghost or switch.</summary>
[DisallowMultipleComponent]
[RequireComponent(typeof(NetworkIdentity))]
public sealed class BuildingLightManager : NetworkBehaviour
{
    [System.Serializable]
    public sealed class LightZone
    {
        [Tooltip("Unique ID. Use the same ID on each switch controlling this zone.")]
        public string zoneId;
        [Tooltip("All eligible lights below these scene objects belong to this zone.")]
        public Transform[] lightRoots = new Transform[0];
        [Tooltip("Optional individual lights outside the roots.")]
        public Light[] additionalLights = new Light[0];
        public bool initiallyOn = true;
        [Header("Detection area (world metres)")]
        [Tooltip("Centre of the room used by ghost vision. This does not move the lights.")]
        public Vector3 areaCenter;
        [Tooltip("Room width, height and depth. Zero disables this area's position lookup.")]
        public Vector3 areaSize;

        public bool ContainsPosition(Vector3 position) => areaSize.x > 0 && areaSize.y > 0 && areaSize.z > 0
            && new Bounds(areaCenter, areaSize).Contains(position);

        public bool Contains(Light lamp)
        {
            if (additionalLights != null)
                foreach (Light extra in additionalLights) if (extra == lamp) return true;
            if (lightRoots != null)
                foreach (Transform root in lightRoots)
                    if (root != null && lamp.transform.IsChildOf(root)) return true;
            return false;
        }
    }

    [Header("Zone lighting")]
    [Tooltip("Add zones here, then assign their ID to the corresponding world switches. Ungrouped lights only follow building power.")]
    [SerializeField] private LightZone[] zones = new LightZone[0];
    public IReadOnlyList<LightZone> Zones => zones;
    public readonly SyncDictionary<string, bool> zoneStates = new SyncDictionary<string, bool>();
    // Mirror's SyncObjects reject writes without an active server/client.
    // Keep solo scene previews separate from the server-owned replicated state.
    private readonly Dictionary<string, bool> offlineZoneStates = new Dictionary<string, bool>();

    public static BuildingLightManager Instance { get; private set; }
    /// <summary>Building power is on (not switched off, not cut by a Map Rule).</summary>
    public static bool LightsOn => Instance == null || (Instance.lightsOn && !Instance.powerCut);

    [SyncVar(hook = nameof(OnLightsChanged))]
    [SerializeField] private bool lightsOn = true;

    // 4 Dec 2026 (Mr.k): two Map Rule switches on top of the normal power.
    //   powerCut : the security guard roams = EVERY light is out. Flickers of other systems
    //              (GhostManager, GhostFavorTimer) can no longer switch the lights back on.
    //   blackout : from 03:00 (VIP arrives) = only the HALLWAYS go dark (4 Dec, Mr.k): every room
    //              (a light zone above) keeps its light, so players can still see if a room's switch
    //              is on or off. Lights in no zone = hallways = off.
    [Header("03:00 blackout (4 Dec)")]
    [Tooltip("ON = every light zone (every room + the Ticket zone) keeps its light; only lamps in no zone (hallways) go dark. OFF = only the zones listed below keep their light.")]
    [SerializeField] private bool blackoutKeepsAllRooms = true;
    [Tooltip("Used only when 'Blackout Keeps All Rooms' is OFF: zone IDs that keep their light.")]
    [SerializeField] private string[] blackoutKeepZones = { "StaffRoom", "TicketAndPopcorn" };
    [SyncVar(hook = nameof(OnLightsChanged))] private bool powerCut;
    [SyncVar(hook = nameof(OnLightsChanged))] private bool blackout;

    /// <summary>The 03:00 blackout is on (only the kept zones have light).</summary>
    public bool Blackout => blackout;
    /// <summary>A Map Rule holds all power off (security guard).</summary>
    public bool PowerCut => powerCut;

    private readonly Dictionary<Light, bool> lamps = new Dictionary<Light, bool>();
    private readonly List<Light> found = new List<Light>();
    private readonly List<Light> removed = new List<Light>();
    private float nextScan;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Debug.LogError("Only one BuildingLightManager may be active in a gameplay scene.", this);
            enabled = false;
            return;
        }
        Instance = this;
        zoneStates.OnChange += OnZoneChanged;
    }

    private void OnZoneChanged(SyncDictionary<string, bool>.Operation operation, string key, bool value) => RefreshLights();

    public bool HasZone(string zoneId)
    {
        if (string.IsNullOrWhiteSpace(zoneId) || zones == null) return false;
        foreach (LightZone zone in zones)
            if (zone != null && zone.zoneId == zoneId) return true;
        return false;
    }

    public bool ZoneLightsOn(string zoneId)
    {
        if (string.IsNullOrWhiteSpace(zoneId) || zones == null) return true;
        if (NetworkMode.IsOffline)
        {
            if (offlineZoneStates.TryGetValue(zoneId, out bool offlineOn)) return offlineOn;
        }
        else if (zoneStates.TryGetValue(zoneId, out bool on)) return on;
        foreach (LightZone zone in zones)
            if (zone != null && zone.zoneId == zoneId) return zone.initiallyOn;
        return true;
    }

    public bool SetZoneLights(string zoneId, bool on)
    {
        if (!NetworkMode.HasServerAuthority(this) || !HasZone(zoneId) || ZoneLightsOn(zoneId) == on) return false;
        if (NetworkMode.IsOffline) offlineZoneStates[zoneId] = on;
        else zoneStates[zoneId] = on;
        RefreshLights();
        return true;
    }

    /// <summary>This zone keeps its light in the 03:00 blackout.</summary>
    public bool KeepsLightInBlackout(string zoneId)
    {
        if (string.IsNullOrWhiteSpace(zoneId)) return false;
        if (blackoutKeepsAllRooms) return HasZone(zoneId); // 4 Dec: every room keeps its light
        if (blackoutKeepZones == null) return false;
        foreach (string keep in blackoutKeepZones)
            if (keep == zoneId) return true;
        return false;
    }

    /// <summary>Power reaches this zone: building on, no Map Rule cut, not dark in the blackout.</summary>
    public bool ZonePowered(string zoneId) => LightsOn && (!blackout || KeepsLightInBlackout(zoneId));

    /// <summary>In the blackout only lamps of a kept zone have power.</summary>
    private bool BlackoutAllows(Light lamp)
    {
        if (!blackout) return true;
        if (zones == null) return false;
        foreach (LightZone zone in zones)
            if (zone != null && KeepsLightInBlackout(zone.zoneId) && zone.Contains(lamp)) return true;
        return false;
    }

    /// <summary>SERVER. 4 Dec: the security guard cuts (true) / gives back (false) all power.</summary>
    public bool SetPowerCut(bool on)
    {
        if (!NetworkMode.HasServerAuthority(this) || powerCut == on) return false;
        powerCut = on;
        RefreshLights();
        return true;
    }

    /// <summary>SERVER. 4 Dec: the 03:00 blackout on / off.</summary>
    public bool SetBlackout(bool on)
    {
        if (!NetworkMode.HasServerAuthority(this) || blackout == on) return false;
        blackout = on;
        RefreshLights();
        return true;
    }

    private bool ZoneAllows(Light lamp)
    {
        if (zones == null) return true;
        // Overlapping groups are allowed: any zone that is off cuts power to the shared lamp.
        foreach (LightZone zone in zones)
            if (zone != null && !string.IsNullOrWhiteSpace(zone.zoneId) && zone.Contains(lamp) && !ZoneLightsOn(zone.zoneId)) return false;
        return true;
    }

    /// <summary>Effective power at a player's position. Smaller rooms take precedence in overlaps.</summary>
    public bool LightsOnAt(Vector3 position)
    {
        if (!lightsOn || powerCut) return false;
        LightZone selected = null;
        float smallest = float.PositiveInfinity;
        if (zones != null)
            foreach (LightZone zone in zones)
            {
                if (zone == null || string.IsNullOrWhiteSpace(zone.zoneId) || !zone.ContainsPosition(position)) continue;
                float volume = zone.areaSize.x * zone.areaSize.y * zone.areaSize.z;
                if (volume >= smallest) continue;
                selected = zone;
                smallest = volume;
            }
        if (blackout && (selected == null || !KeepsLightInBlackout(selected.zoneId))) return false; // 4 Dec
        return selected == null || ZoneLightsOn(selected.zoneId);
    }

    private void OnDrawGizmosSelected()
    {
        if (zones == null) return;
        Gizmos.color = new Color(0.3f, 0.8f, 1f, 0.8f);
        foreach (LightZone zone in zones)
            if (zone != null && zone.areaSize.x > 0 && zone.areaSize.y > 0 && zone.areaSize.z > 0)
                Gizmos.DrawWireCube(zone.areaCenter, zone.areaSize);
    }

    private void Start() => RefreshLights();
    public override void OnStartServer()
    {
        base.OnStartServer();
        offlineZoneStates.Clear();
        RefreshLights();
    }

    public override void OnStartClient()
    {
        base.OnStartClient();
        offlineZoneStates.Clear();
        RefreshLights();
    }

    private void Update()
    {
        if (Time.unscaledTime < nextScan) return;
        nextScan = Time.unscaledTime + 0.5f;
        RefreshLights();
    }

    /// <summary>Server/offline only. Returns true only when power changed.</summary>
    public bool SetLights(bool on)
    {
        if (!NetworkMode.HasServerAuthority(this) || lightsOn == on) return false;
        lightsOn = on;
        RefreshLights();
        return true;
    }

    private void OnLightsChanged(bool previous, bool current) => RefreshLights();

    /// <summary>Also discovers disabled lamps and lamps added after scene load.</summary>
    public void RefreshLights()
    {
        if (Instance != this) return;
        removed.Clear();
        foreach (var entry in lamps)
        {
            if (IsBuildingLight(entry.Key)) continue;
            if (entry.Key != null) entry.Key.enabled = entry.Value;
            removed.Add(entry.Key);
        }
        foreach (Light lamp in removed) lamps.Remove(lamp);

        foreach (GameObject root in gameObject.scene.GetRootGameObjects())
        {
            found.Clear();
            root.GetComponentsInChildren(true, found);
            foreach (Light lamp in found)
            {
                if (!IsBuildingLight(lamp)) continue;
                if (!lamps.ContainsKey(lamp)) lamps.Add(lamp, lamp.enabled);
                lamp.enabled = lightsOn && !powerCut && BlackoutAllows(lamp) && ZoneAllows(lamp) && lamps[lamp];
            }
        }
    }

    private bool IsBuildingLight(Light lamp)
    {
        return lamp != null && lamp.gameObject.scene == gameObject.scene
            && lamp.GetComponentInParent<IndependentLight>(true) == null
            && lamp.GetComponentInParent<Camera>(true) == null
            && lamp.GetComponentInParent<PlayerInteractor>(true) == null
            && lamp.GetComponentInParent<FlashlightController>(true) == null
            && lamp.GetComponentInParent<FlashlightVisual>(true) == null;
    }

    private void OnDestroy()
    {
        zoneStates.OnChange -= OnZoneChanged;
        foreach (var entry in lamps)
            if (entry.Key != null) entry.Key.enabled = entry.Value;
        if (Instance == this) Instance = null;
    }
}
