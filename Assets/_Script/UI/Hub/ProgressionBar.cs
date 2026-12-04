using System.Collections.Generic;
using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// 4 Dec 2026 (Mr.k, asked by Nonnapat): ONE object for every "what is happening now" popup.
///
/// GAME HUD > "Progression Bar" holds:
///   - Status  : one line per running event, top of the screen
///               (VIP timer, security guard, hidden things). The game adds / removes the lines.
///   - Message : the short coloured messages (a rule broken, the VIP arrived, lights out, ...).
///               It fades out by itself. Before 4 Dec this was the code-made "Rule Toast".
///
/// FOR DESIGNERS (open the GAME HUD prefab, or the UI Hub > "GAME HUD > Progression Bar")
///   - Move, resize, restyle, change the font of Status and Message freely. Only the slots on
///     this component must stay filled.
///   - Both texts wrap and shrink to fit their box, so long lines never leave the screen.
///   - Not in the GAME HUD yet? Run Tools > Pre-Thesis > UI > GAME HUD: Add Missing Parts.
///     Until then the game makes the same "Progression Bar" by code (Hierarchy: DontDestroyOnLoad).
///
/// FOR PROGRAMMERS
///   ProgressionBar.SetLine(key, text)  : show / change one status line ("" = remove it).
///   ProgressionBar.Message(text, secs) : one short message (RuleFx.Toast calls this).
/// LOCAL ONLY (UI): nothing here is networked. Every PC fills its own bar from synced game state.
/// </summary>
[AddComponentMenu("Pre-Thesis/Progression Bar (status + messages)")]
[DisallowMultipleComponent]
public sealed class ProgressionBar : MonoBehaviour
{
    public const string ObjectName = "Progression Bar";

    // Status line keys, top to bottom.
    public const string VipLine = "vip";
    public const string GuardLine = "guard";
    public const string HiddenLine = "hidden";
    private static readonly string[] LineOrder = { VipLine, GuardLine, HiddenLine };

    [Header("Texts (restyle freely)")]
    [Tooltip("What is happening now: one line per event (VIP, security guard, hidden things).")]
    [SerializeField] private TMP_Text status;
    [Tooltip("Short messages (rule broken, VIP arrived, lights out ...). Fades out by itself.")]
    [SerializeField] private TMP_Text message;
    [Tooltip("Optional. Fades the message. Empty = the message text fades itself.")]
    [SerializeField] private CanvasGroup messageFade;

    [Header("How it works")]
    [Tooltip("Draw order. The sanity dark edges are 44, the Esc menu is 50.")]
    [SerializeField] private int sortingOrder = 52;
    [Tooltip("Seconds the message fades out at its end.")]
    [SerializeField, Min(0.05f)] private float fadeSeconds = 0.6f;

    // Shared by every bar (the GAME HUD one or the code-made one): the game's state, not the look.
    private static readonly List<KeyValuePair<string, string>> lines = new List<KeyValuePair<string, string>>();
    private static readonly StringBuilder builder = new StringBuilder();
    private static string messageText = "";
    private static float messageUntil = -1f;
    private static int version;

    private static ProgressionBar hudBar;
    private static PersistentHUD hudBarFrom;
    private static ProgressionBar codeBar;

    private int shownVersion = -1;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        lines.Clear();
        messageText = "";
        messageUntil = -1f;
        version = 0;
        hudBar = null;
        hudBarFrom = null;
        codeBar = null;
    }

    // ---- API ---------------------------------------------------------------------------------

    /// <summary>LOCAL. Show or change one status line. Empty text removes it.</summary>
    public static void SetLine(string key, string text)
    {
        if (string.IsNullOrEmpty(key)) return;
        text ??= "";
        int at = -1;
        for (int i = 0; i < lines.Count; i++) if (lines[i].Key == key) { at = i; break; }
        if (at >= 0)
        {
            if (lines[at].Value == text) return;
            if (text.Length == 0) lines.RemoveAt(at);
            else lines[at] = new KeyValuePair<string, string>(key, text);
        }
        else
        {
            if (text.Length == 0) return;
            lines.Add(new KeyValuePair<string, string>(key, text));
            lines.Sort((a, b) => Rank(a.Key).CompareTo(Rank(b.Key)));
        }
        version++;
        if (text.Length > 0) Live(); // removing a line never builds a bar (also safe while a scene closes)
    }

    /// <summary>LOCAL. One short message for a few seconds (replaces the one before).</summary>
    public static void Message(string text, float seconds = 3f)
    {
        if (string.IsNullOrEmpty(text)) return;
        messageText = text;
        messageUntil = Time.unscaledTime + Mathf.Max(0.5f, seconds);
        version++;
        Live();
    }

    private static int Rank(string key)
    {
        int i = System.Array.IndexOf(LineOrder, key);
        return i >= 0 ? i : LineOrder.Length;
    }

    /// <summary>The bar in the live GAME HUD, else the code-made one (made on first use).</summary>
    private static ProgressionBar Live()
    {
        PersistentHUD hud = PersistentHUD.Instance;
        if (hud != null && (hudBar == null || hudBarFrom != hud))
        {
            hudBarFrom = hud;
            hudBar = hud.GetComponentInChildren<ProgressionBar>(true);
            if (hudBar != null && codeBar != null) { Destroy(codeBar.gameObject); codeBar = null; }
        }
        ProgressionBar bar = hudBar != null ? hudBar : codeBar != null ? codeBar : (codeBar = BuildByCode());
        if (!bar.gameObject.activeSelf) bar.gameObject.SetActive(true);
        return bar;
    }

    // ---- Every frame ---------------------------------------------------------------------------

    private void Awake()
    {
        // Same trick as HudBar: a nested canvas above the sanity dark edges, and it stays on screen
        // while a full-screen panel hides the rest of the GAME HUD.
        if (!TryGetComponent(out Canvas canvas)) canvas = gameObject.AddComponent<Canvas>();
        canvas.overrideSorting = true;
        canvas.sortingOrder = sortingOrder;
        if (!TryGetComponent(out CanvasGroup group)) group = gameObject.AddComponent<CanvasGroup>();
        group.ignoreParentGroups = true;
        group.blocksRaycasts = false;
        group.interactable = false;
        if (status != null) status.text = "";
        if (message != null) message.text = "";
        SetMessageAlpha(0f);
    }

    private void Update()
    {
        // Two bars (the GAME HUD one appeared after the code-made one): only the one Live() picks draws.
        if (hudBar != null && hudBar != this) { ClearTexts(); return; }

        if (shownVersion != version)
        {
            shownVersion = version;
            if (status != null)
            {
                builder.Clear();
                for (int i = 0; i < lines.Count; i++)
                {
                    if (i > 0) builder.Append('\n');
                    builder.Append(lines[i].Value);
                }
                status.text = builder.ToString();
            }
            if (message != null && message.text != messageText) message.text = messageText;
        }

        float left = messageUntil - Time.unscaledTime;
        SetMessageAlpha(left <= 0f ? 0f : Mathf.Clamp01(left / fadeSeconds));
    }

    private void ClearTexts()
    {
        shownVersion = -1;
        if (status != null && status.text.Length > 0) status.text = "";
        SetMessageAlpha(0f);
    }

    private void SetMessageAlpha(float alpha)
    {
        if (messageFade != null) { if (!Mathf.Approximately(messageFade.alpha, alpha)) messageFade.alpha = alpha; }
        else if (message != null && !Mathf.Approximately(message.alpha, alpha)) message.alpha = alpha;
    }

    private void OnDestroy()
    {
        if (hudBar == this) hudBar = null;
        if (codeBar == this) codeBar = null;
    }

    // ---- The code-made bar (no part in the GAME HUD yet) ----------------------------------------

    public static readonly Color StatusColour = new Color(1f, 0.82f, 0.35f);
    public static readonly Color MessageColour = new Color(0.95f, 0.35f, 0.3f);

    private static ProgressionBar BuildByCode()
    {
        var root = new GameObject(ObjectName, typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
        DontDestroyOnLoad(root);
        Canvas canvas = root.GetComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        CanvasScaler scaler = root.GetComponent<CanvasScaler>();
        scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
        scaler.referenceResolution = new Vector2(1920f, 1080f);
        scaler.matchWidthOrHeight = 0.5f;
        root.SetActive(false); // Awake after the slots are filled
        ProgressionBar bar = root.AddComponent<ProgressionBar>();
        bar.status = MakeStatus(root.transform);
        bar.message = MakeMessage(root.transform, out bar.messageFade);
        root.SetActive(true);
        return bar;
    }

    /// <summary>The Status text: top of the screen, full width minus a margin, wraps and shrinks.</summary>
    public static TMP_Text MakeStatus(Transform parent)
    {
        TMP_Text t = MakeText(parent, "Status", 40f, 22f, StatusColour, TextAlignmentOptions.Top, 120f, 150f, 150f);
        return t;
    }

    /// <summary>The Message text (under the Status): wraps and shrinks, never leaves the screen.</summary>
    public static TMP_Text MakeMessage(Transform parent, out CanvasGroup fade)
    {
        TMP_Text t = MakeText(parent, "Message", 30f, 18f, MessageColour, TextAlignmentOptions.Top, 160f, 310f, 120f);
        fade = t.gameObject.AddComponent<CanvasGroup>();
        fade.alpha = 0f;
        fade.blocksRaycasts = false;
        fade.interactable = false;
        return t;
    }

    private static TMP_Text MakeText(Transform parent, string name, float size, float minSize, Color colour,
        TextAlignmentOptions align, float sideMargin, float fromTop, float height)
    {
        var go = new GameObject(name, typeof(RectTransform));
        go.layer = parent.gameObject.layer;
        go.transform.SetParent(parent, false);
        RectTransform rt = (RectTransform)go.transform;
        rt.anchorMin = new Vector2(0f, 1f);
        rt.anchorMax = new Vector2(1f, 1f);
        rt.pivot = new Vector2(0.5f, 1f);
        rt.offsetMin = new Vector2(sideMargin, -fromTop - height);
        rt.offsetMax = new Vector2(-sideMargin, -fromTop);
        TextMeshProUGUI text = go.AddComponent<TextMeshProUGUI>();
        text.text = "";
        text.fontSize = size;
        text.enableAutoSizing = true;
        text.fontSizeMin = minSize;
        text.fontSizeMax = size;
        text.color = colour;
        text.alignment = align;
        text.textWrappingMode = TextWrappingModes.Normal;
        text.richText = true;
        text.raycastTarget = false;
        return text;
    }

#if UNITY_EDITOR
    /// <summary>Editor tool (GameHudSetup): fill the slots of a new bar.</summary>
    public void EditorSetup(TMP_Text statusText, TMP_Text messageText, CanvasGroup fade, int order)
    {
        status = statusText;
        message = messageText;
        messageFade = fade;
        sortingOrder = order;
    }
#endif
}
