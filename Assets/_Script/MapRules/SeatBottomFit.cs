using UnityEngine;

/// <summary>
/// 5 Dec 2026 (Mr.k): sitting = the BOTTOM sits on the seat cushion (players and NPCs, every room).
///   Seat height  : CinemaSeat.SurfaceY = the real top of the cushion once it has folded open
///                  (before that: worked out from the cushion's open pose).
///   Bottom       : hips bone minus "hips -> bottom", measured ONCE per sit, after the sitting pose is on
///                  (thighs level). From the model mesh when Unity can read it, else from the leg bones
///                  (underside of the thighs).
///   Before (bug) : the bottom was measured before the legs were bent, so the hanging legs counted as
///                  the bottom and the body was lifted (floating). NPCs used "hips + 0.08 m", which
///                  floats on models whose hips sit low in the body (the ghosts).
/// </summary>
public static class SitFit
{
    private static Mesh baked;

    /// <summary>The sitting pose is on: the knees are about level with the hips (standing: ~0.45 m lower).</summary>
    public static bool PoseReady(Animator animator, Transform hips)
    {
        Transform left = animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
        Transform right = animator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
        if (left == null || right == null) return true;
        return hips.position.y - Mathf.Min(left.position.y, right.position.y) < 0.3f;
    }

    /// <summary>Hips bone -> lowest point of the bottom, in the sitting pose (metres, 0.02 - 0.3).</summary>
    public static float HipsToBottom(Animator animator, Transform hips, Vector3 forward, out string how)
    {
        Vector3 h = hips.position;
        forward.y = 0f;
        forward = forward.sqrMagnitude > 0.0001f ? forward.normalized : Vector3.forward;
        Vector3 right = Vector3.Cross(Vector3.up, forward);

        // 1) The mesh (only when Unity keeps it readable).
        float lowest = float.PositiveInfinity;
        foreach (SkinnedMeshRenderer skin in animator.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (skin == null || skin.sharedMesh == null || !skin.sharedMesh.isReadable) continue;
            if (baked == null) baked = new Mesh();
            skin.BakeMesh(baked, true);
            Matrix4x4 toWorld = Matrix4x4.TRS(skin.transform.position, skin.transform.rotation, Vector3.one);
            Vector3[] vertices = baked.vertices;
            for (int i = 0; i < vertices.Length; i++)
            {
                Vector3 d = toWorld.MultiplyPoint3x4(vertices[i]) - h;
                if (d.y > 0f || d.y < -0.3f) continue;                       // under the hips, not the feet
                if (Mathf.Abs(Vector3.Dot(d, right)) > 0.15f) continue;      // not the hands at the sides
                float ahead = Vector3.Dot(d, forward);
                if (ahead < -0.2f || ahead > 0.15f) continue;                // not the knees / lower legs
                if (d.y + h.y < lowest) lowest = d.y + h.y;
            }
        }
        if (!float.IsPositiveInfinity(lowest))
        {
            how = "mesh";
            return Mathf.Clamp(h.y - lowest, 0.02f, 0.3f);
        }

        // 2) The bones: the underside of the thighs next to the hips (thigh thickness ~ 0.2 x thigh length).
        Transform lu = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
        Transform ru = animator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
        Transform ll = animator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
        Transform rl = animator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
        float joint = h.y, thigh = 0.45f;
        if (lu != null && ru != null)
        {
            joint = Mathf.Min(h.y, Mathf.Min(lu.position.y, ru.position.y));
            if (ll != null && rl != null)
                thigh = 0.5f * (Vector3.Distance(lu.position, ll.position) + Vector3.Distance(ru.position, rl.position));
        }
        how = "bones";
        return Mathf.Clamp(h.y - (joint - 0.2f * thigh), 0.02f, 0.3f);
    }
}

/// <summary>
/// 5 Dec 2026 (Mr.k): the LOCAL player's bottom sits on the seat cushion, 0.01 m above it
/// (MapRuleTuning > Player Sit Bottom Above Seat). Every frame while seated the whole body is moved up/down
/// so the bottom is exactly there (the camera moves with it). Runs after SitPose (legs bent) and
/// PlayerMovement (no feet-to-floor push while seated). Other players see it (position synced as usual).
/// </summary>
[DefaultExecutionOrder(150)]
[DisallowMultipleComponent]
public sealed class SeatBottomFit : MonoBehaviour
{
    private PlayerHealth player;
    private Rigidbody body;
    private CinemaSeat seat;
    private Animator animator;
    private Transform hips;
    private float hipsToBottom = -1f;
    private int tries;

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
        fit.animator = animator;
        fit.hips = hips;
        fit.hipsToBottom = -1f;
        fit.tries = 0;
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
        if (hipsToBottom < 0f)
        {
            // Wait until the legs are bent (at most ~1 s, then measure anyway).
            if (!SitFit.PoseReady(animator, hips) && ++tries < 60) return;
            hipsToBottom = SitFit.HipsToBottom(animator, hips, seat.Facing * Vector3.forward, out string how);
            Debug.Log($"[Seat] You sit on seat {seat.Index}: cushion top {seat.SurfaceY:F3}, hips -> bottom {hipsToBottom:F3} m ({how}).", this);
        }

        float bottom = hips.position.y - hipsToBottom;
        float delta = seat.SurfaceY + MapRuleTuning.Current.playerSitBottomAboveSeat - bottom;
        Transform root = player.transform;
        if (Mathf.Abs(delta) > 0.0005f)
        {
            Vector3 p = root.position + Vector3.up * delta;
            root.position = p;
            if (body != null) body.position = p;
        }
        seats.LocalSetRootY(root.position.y);
    }
}
