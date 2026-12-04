using UnityEngine;

/// <summary>
/// 5 Dec 2026 (Mr.k): the LOCAL player's bottom sits on the seat cushion, 0.01 m above it
/// (MapRuleTuning > Player Sit Bottom Above Seat).
///   - Once, after the sitting pose is on: the model is baked and the lowest point of the body near the
///     hips (the bottom) is found. Gives "hips -> bottom" distance.
///   - Every frame while seated: bottom = hips - that distance. The whole body is moved up/down so the
///     bottom is exactly on the cushion top (the OPEN cushion: CinemaSeat.SeatTopY).
///   - Runs after SitPose (legs bent) and PlayerMovement (which no longer pushes the feet to the floor
///     while seated), so nothing fights it. The camera moves with the body.
///   Other players see it too (the body position is synced as usual). LOCAL player only.
/// </summary>
[DefaultExecutionOrder(150)]
[DisallowMultipleComponent]
public sealed class SeatBottomFit : MonoBehaviour
{
    private const float FallbackHipsToBottom = 0.12f;

    private PlayerHealth player;
    private Rigidbody body;
    private CinemaSeat seat;
    private Transform hips;
    private float hipsToBottom = -1f;
    private int startFrame;

    /// <summary>LOCAL. The local player just sat on <paramref name="onSeat"/>.</summary>
    public static void Begin(PlayerHealth me, CinemaSeat onSeat)
    {
        if (me == null || onSeat == null) return;
        SitPose pose = SitPose.For(me.gameObject);
        Animator animator = pose != null ? pose.GetComponent<Animator>() : null;
        if (animator == null || !animator.isHuman) return;
        Transform hips = animator.GetBoneTransform(HumanBodyBones.Hips);
        if (hips == null) return;
        SeatBottomFit fit = me.GetComponent<SeatBottomFit>();
        if (fit == null) fit = me.gameObject.AddComponent<SeatBottomFit>();
        fit.player = me;
        fit.body = me.GetComponent<Rigidbody>();
        fit.seat = onSeat;
        fit.hips = hips;
        fit.hipsToBottom = -1f;
        fit.startFrame = Time.frameCount;
        fit.enabled = true;
    }

    private void LateUpdate()
    {
        SeatSystem seats = SeatSystem.Instance;
        if (seats == null || player == null || seat == null || hips == null || seats.LocalSeat != seat.Index)
        {
            enabled = false;
            return;
        }
        if (Time.frameCount <= startFrame + 1) return; // the sitting pose is put on in the next frames
        if (hipsToBottom < 0f) hipsToBottom = MeasureHipsToBottom();

        float bottom = hips.position.y - hipsToBottom;
        float wanted = seat.SeatTopY + MapRuleTuning.Current.playerSitBottomAboveSeat;
        float delta = wanted - bottom;
        Transform root = player.transform;
        if (Mathf.Abs(delta) > 0.0005f)
        {
            Vector3 p = root.position + Vector3.up * delta;
            root.position = p;
            if (body != null) body.position = p;
        }
        seats.LocalSetRootY(root.position.y);
    }

    private static Mesh baked;

    /// <summary>Hips bone to the lowest point of the body around the hips (the bottom), in the sitting pose.</summary>
    private float MeasureHipsToBottom()
    {
        if (baked == null) baked = new Mesh();
        float lowest = float.PositiveInfinity;
        Vector3 h = hips.position;
        Vector3 right = player.transform.right, forward = player.transform.forward;
        foreach (SkinnedMeshRenderer skin in player.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (skin == null || skin.sharedMesh == null) continue;
            skin.BakeMesh(baked, true);
            Matrix4x4 toWorld = Matrix4x4.TRS(skin.transform.position, skin.transform.rotation, Vector3.one);
            Vector3[] vertices = baked.vertices;
            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3 v = toWorld.MultiplyPoint3x4(vertices[i]);
                if (v.y >= h.y) continue;
                Vector3 d = v - h;
                // only the seat area under the hips: not the hands at the sides, not the knees / feet
                if (Mathf.Abs(Vector3.Dot(d, right)) > 0.14f) continue;
                float ahead = Vector3.Dot(d, forward);
                if (ahead < -0.2f || ahead > 0.2f) continue;
                if (v.y < lowest) lowest = v.y;
            }
        }
        float result = float.IsPositiveInfinity(lowest) ? FallbackHipsToBottom : h.y - lowest;
        return Mathf.Clamp(result, 0.02f, 0.35f);
    }
}
