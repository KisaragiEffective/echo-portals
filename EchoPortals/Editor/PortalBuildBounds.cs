using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// VRCFury / NDMF reset a skinned renderer's bounds to its mesh around the root bone. A portal body's root bone is a frame
// behind its portal, metres from the body, so after them: bounds follow the bones every frame and cover the whole reach.
// VRChat turns Update When Offscreen off for remote players, who cull by these bounds alone: portal off, the blue frame
// rides your head (Follow, below), so they hold you; portal on, they reach BoundsSize / 2 from each ring.
public sealed class PortalBuildBounds : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99900;   // after VRCFury (-10000), NDMF (-1025) and Echo's steps (99400-99800)

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        var rig = avatar.transform.Find(PortalBuilder.RigName);
        if (!rig) return true;
        try { PortalRootBones.Verify(avatar, "during Echo's build steps"); }
        catch (System.Exception e) { Debug.LogWarning("[Portal] WARNING: couldn't check the portal renderers: " + e.Message); }
        try { Debug.Log(Follow(avatar, rig)); }
        catch (Exception e) { PortalLog.Failed("portal-off follow", e); return false; }   // never upload a portal that hides you from others
        int fixedCount = 0;
        foreach (var r in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (!r.rootBone || (r.rootBone.name != "FrameA" && r.rootBone.name != "FrameB") || !r.rootBone.IsChildOf(rig)) continue;
            r.updateWhenOffscreen = true;
            r.localBounds = PortalBuilder.Bounds();
            fixedCount++;
        }
        Debug.Log($"[Portal] bounds set on {fixedCount} portal renderers");
        // last Echo Portals step: VRChat's hard caps, counted after the bone trim (every exit / clone adds a body copy)
        int cons = avatar.GetComponentsInChildren<VRC.Dynamics.VRCConstraintBase>(true).Length;
        int contacts = avatar.GetComponentsInChildren<VRC.Dynamics.ContactBase>(true).Length;
        // full portaling hides your own meshes with _PortalHide: a shader the patcher skipped would leave you visible
        // next to the twin
        if (PortalFull.Installed(rig))
        {
            var unhidden = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
                .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA" && s.rootBone.IsChildOf(rig))
                .SelectMany(s => s.sharedMaterials).Where(m => PortalShaders.Named(m) != null && !m.HasProperty(PortalShaderPatch.HideProp))
                .Select(m => m.name).Distinct().ToList();
            if (unhidden.Count > 0)
            {
                Debug.LogError($"[Portal] build stopped: full portaling can't hide these materials ({string.Join(", ", unhidden)}): their shader wasn't patched. Unlock and re-lock them, or turn full portaling off in Tools > Echo Portals > Planner.");
                PortalLog.End("BUILD STOPPED: materials without the hide switch");
                return false;
            }
        }
        // for the planner: what this avatar really came to (SPS adds contacts only at build)
        UnityEditor.EditorPrefs.SetString(PortalPlanner.BuildKey(avatar), $"{cons}|{contacts}|{PortalExits.BodyCopies(rig)}|0|{(PortalFull.Installed(rig) ? avatar.GetComponentsInChildren<VRC.Dynamics.ContactBase>(true).Count(k => k.name == "PortalBodyProbe" || k.name == "FullSense") : 0)}|{System.DateTime.Now:yyyy-MM-dd HH:mm}");
        if (cons > 2000 || contacts > 256)
        {
            Debug.LogError($"[Portal] build stopped: {cons} constraints (VRChat allows 2,000) and {contacts} contacts (allows 256). " +
                           "Use fewer bodies in Tools > Echo Portals > Planner.");
            PortalLog.End("BUILD STOPPED: over VRChat's limits");
            return false;
        }
        return true;
    }

    // Portal off = the blue frame rides your head (PortalMenu.Follow; avatars installed before 0.2.4 get it here, so a new
    // build alone fixes them). Every built clip that moves the blue frame (Portal On; with write defaults off also VRCFury's
    // off / defaults clip) switches the constraint with it: on pose (frame z = -D) = constraint off and the frame's whole
    // local pose back at its portal (the head's pose would otherwise stay on x, y and rotation); off pose = constraint on.
    public const string FollowPoint = "EchoPortalFollow";

    public static string Follow(GameObject avatar, Transform rig)
    {
        var root = avatar.transform;
        var pA = rig.Find("PortalA");
        var frame = pA ? PortalBuilder.Frame(pA) : null;
        if (!frame) throw new Exception("the blue portal's frame (Portal/PortalA/.../FrameA) wasn't found");
        bool added = !frame.GetComponent<VRCParentConstraint>();
        // set in full every build (active, weight 1, not frozen, head source, lift): a follow switched off or frozen in the
        // scene would hide you again; an install's own keeps the turn it got at install (its SDF faces match it)
        var follow = PortalMenu.Follow(root, frame, keepTurn: true);
        // VRChat applies a constraint's position offset without the source's scale, so on an avatar scaled up in game the
        // lift wouldn't grow with it. The build copy follows a point under the head instead (it scales with the avatar):
        // same place and turn at the build pose, zero offsets.
        var head = follow.Sources[0].SourceTransform;
        var point = head.Find(FollowPoint) ?? new GameObject(FollowPoint).transform;
        point.SetParent(head, false);
        point.SetLocalPositionAndRotation(follow.Sources[0].ParentPositionOffset, Quaternion.Euler(follow.Sources[0].ParentRotationOffset));
        point.localScale = Vector3.one;
        follow.Sources[0] = new VRC.Dynamics.VRCConstraintSource(point, 1f, Vector3.zero, Vector3.zero);
        // a PhysBone chain that holds the head must not move it
        foreach (var pb in avatar.GetComponentsInChildren<VRC.Dynamics.VRCPhysBoneBase>(true))
            if (point.IsChildOf(pb.rootTransform ? pb.rootTransform : pb.transform) && !pb.ignoreTransforms.Contains(point)) pb.ignoreTransforms.Add(point);
        // only the blue frame rides the head; every other frame sits straight on its portal (a clone's frames are copies of
        // the blue one, which the follow may have moved and turned in the scene: 0.2.4 builds before this fix kept that turn)
        int stray = 0, straightened = 0;
        foreach (var f in rig.GetComponentsInChildren<Transform>(true).Where(t => t != frame && (t.name == "FrameA" || t.name == "FrameB")))
        {
            foreach (var c in f.GetComponents<VRC.Dynamics.VRCConstraintBase>()) { UnityEngine.Object.DestroyImmediate(c); stray++; }
            var portal = f.parent && f.parent.name == "Size" ? f.parent.parent : f.parent;
            bool clone = portal && System.Text.RegularExpressions.Regex.IsMatch(portal.name, @"^Clone[AB]\d+$");
            var pos = new Vector3(0, 0, clone ? -PortalBuilder.D : f.localPosition.z);   // exits keep their animated z
            if (f.localRotation != Quaternion.identity || f.localPosition != pos) { f.SetLocalPositionAndRotation(pos, Quaternion.identity); straightened++; }
        }
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        string path = AnimationUtility.CalculateTransformPath(frame, root);
        var zb = EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalPosition.z");
        var map = PortalBuildClips.MapFor(avatar);
        int on = 0, off = 0;
        // write defaults off where Portal On plays: only an explicit off clip (VRCFury's off state or defaults layer) can
        // switch the follow back on, so one must be there (checked below)
        bool wdOff = false;
        foreach (var ctrl in PortalBuildClips.Controllers(d).OfType<UnityEditor.Animations.AnimatorController>())
            foreach (var layer in ctrl.layers.Where(l => l.stateMachine))
                foreach (var st in PortalBuildClips.AllStates(layer.stateMachine))
                    if (!st.writeDefaultValues && Clips(st.motion).Any(c => AnimationUtility.GetEditorCurve(c, zb) is AnimationCurve z && z.length > 0 && Mathf.Abs(z.Evaluate(0) + PortalBuilder.D) < 1e-3f)) wdOff = true;
        foreach (var clip in PortalBuildClips.Clips(d))
        {
            var z = AnimationUtility.GetEditorCurve(clip, zb);
            if (z == null || z.length == 0) continue;
            bool portalOn = Mathf.Abs(z.Evaluate(0) + PortalBuilder.D) < 1e-3f;   // off = the scene's value (100, or wherever the follow left it)
            var target = PortalBuildClips.Writable(clip, map);
            float end = Mathf.Max(z.keys[z.length - 1].time, 1f / 60f);
            void Put(Type type, string prop, float v) =>
                AnimationUtility.SetEditorCurve(target, EditorCurveBinding.FloatCurve(path, type, prop), AnimationCurve.Constant(0, end, v));
            Put(typeof(VRCParentConstraint), "IsActive", portalOn ? 0 : 1);
            Put(typeof(Transform), "m_LocalPosition.x", 0); Put(typeof(Transform), "m_LocalPosition.y", 0);
            Put(typeof(Transform), "m_LocalRotation.x", 0); Put(typeof(Transform), "m_LocalRotation.y", 0);
            Put(typeof(Transform), "m_LocalRotation.z", 0); Put(typeof(Transform), "m_LocalRotation.w", 1);
            EditorUtility.SetDirty(target);
            if (portalOn) on++; else off++;
        }
        if (on == 0) throw new Exception($"no built clip moves the blue frame to its portal ({path}): is the Portal On toggle still on the avatar?");
        if (wdOff && off == 0) throw new Exception("Portal On plays with write defaults off, but no built clip puts the blue frame back when it's off, so the " +
            "portal-off follow could never switch on again and others would stop seeing you after the first use. Please report this with your build log (VRCFury version).");
        PortalBuildClips.Rewire(d, map);
        return $"[Portal] portal-off follow: blue frame rides {head.name} ({(point.position - head.position).magnitude:0.##} m above it)" +
               $"{(added ? " (added: installed before 0.2.4)" : "")}, switched in {on} on / {off} off clip(s){(wdOff ? ", write defaults off" : "")}" +
               (stray > 0 ? $"; {stray} constraint(s) removed from other frames" : "") + (straightened > 0 ? $"; {straightened} other frame(s) put straight on their portal" : "");
    }

    static IEnumerable<AnimationClip> Clips(Motion m)
    {
        if (m is AnimationClip c) yield return c;
        else if (m is UnityEditor.Animations.BlendTree t) foreach (var ch in t.children) foreach (var x in Clips(ch.motion)) yield return x;
    }
}
