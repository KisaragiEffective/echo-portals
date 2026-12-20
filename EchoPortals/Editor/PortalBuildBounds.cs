using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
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
        try { Debug.Log(Rest(avatar, rig)); }   // before Follow, which treats its clip like any other off clip
        catch (Exception e) { PortalLog.Failed("resting values", e); return false; }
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

    // Echo's toggles only have an on clip. Write defaults bring the values back, or with write defaults off VRCFury's
    // "Defaults" clip does. On a mix (VRCFury built its layers with write defaults on, another layer has them off) neither
    // happens: every on/off toggle stuck on, so Portal Off left the rings and a placed ring stayed on the hand. Then Echo adds
    // one layer of its own, right below the lowest one its toggles play in, that holds their resting values. No mix = no change.
    // Only Echo's own objects: what is inside a body copy or a copied SPS piece is mirrored from your own animations
    // and stays in step with them.
    public const string RestLayer = "Echo Portals resting values";
    public static string Rest(GameObject avatar, Transform rig)
    {
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var fx = d.baseAnimationLayers.FirstOrDefault(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as AnimatorController;
        if (!fx) return "[Portal] write defaults: no FX controller to check";
        bool Direct(Motion m) => Trees(m).Any(t => t.blendType == BlendTreeType.Direct);   // always on: says nothing about the avatar
        var layers = fx.layers;
        var states = layers.SelectMany((l, i) => (l.stateMachine ? PortalBuildClips.AllStates(l.stateMachine) : Enumerable.Empty<AnimatorState>()).Select(st => (i, l, st))).ToList();
        var normal = states.Where(x => x.l.blendingMode != AnimatorLayerBlendingMode.Additive && !Direct(x.st.motion)).ToList();
        int on = normal.Count(x => x.st.writeDefaultValues), off = normal.Count - on;
        string head = $"[Portal] write defaults: {on} on / {off} off in the built FX";
        if (off == 0) return head + ", not mixed, nothing added";

        string rigPath = AnimationUtility.CalculateTransformPath(rig, avatar.transform) + "/";
        var mirrored = PortalExits.Copies(rig).Concat(rig.GetComponentsInChildren<Transform>(true).Where(t => t.name.StartsWith("PortalSps ", StringComparison.Ordinal)))
            .Select(t => AnimationUtility.CalculateTransformPath(t, avatar.transform) + "/").ToList();
        // every clip that writes one of Echo's own values, and which toggle it belongs to: in any of the avatar's controllers, a
        // layer is one toggle (it can have several clips), and so is each part of a one-state direct blend tree
        var writers = new Dictionary<EditorCurveBinding, List<(string toggle, AnimationClip clip)>>();
        void Note(string toggle, IEnumerable<AnimationClip> clips)
        {
            foreach (var clip in clips.Where(c => c).Distinct())
                foreach (var b in AnimationUtility.GetCurveBindings(clip))
                {
                    if (!b.path.StartsWith(rigPath, StringComparison.Ordinal) || mirrored.Any(p => b.path.StartsWith(p, StringComparison.Ordinal))) continue;
                    if (!writers.TryGetValue(b, out var w)) writers[b] = w = new List<(string, AnimationClip)>();
                    w.Add((toggle, clip));
                }
        }
        foreach (var rc in PortalBuildClips.Controllers(d))
        {
            if (!(rc is AnimatorController ctrl)) { Note(rc.name, rc.animationClips); continue; }
            foreach (var l in ctrl.layers.Where(l => l.stateMachine))
            {
                var motions = PortalBuildClips.AllStates(l.stateMachine).Select(st => st.motion).ToList();
                if (motions.Count == 1 && motions[0] is BlendTree t && t.blendType == BlendTreeType.Direct)
                    for (int c = 0; c < t.children.Length; c++) Note($"{ctrl.name} > {l.name} > {t.children[c].directBlendParameter} ({c})", Clips(t.children[c].motion));
                else Note($"{ctrl.name} > {l.name}", motions.SelectMany(Clips));
            }
        }
        // a layer with one state and one clip always plays (VRCFury's "Defaults" is one): what it writes comes back by itself
        var always = new HashSet<EditorCurveBinding>(states.GroupBy(x => x.i).Where(g => g.Count() == 1).Select(g => g.First().st.motion).OfType<AnimationClip>().SelectMany(AnimationUtility.GetCurveBindings));
        var rest = new AnimationClip { name = RestLayer };
        var added = new HashSet<EditorCurveBinding>();
        var left = new SortedSet<string>(StringComparer.Ordinal);
        int at = layers.Length;
        foreach (var (i, _, st) in states.Where(x => x.st.writeDefaultValues))
            foreach (var clip in Clips(st.motion).Where(c => c).Distinct())
                foreach (var b in AnimationUtility.GetCurveBindings(clip))
                {
                    if (always.Contains(b) || !writers.TryGetValue(b, out var w)) continue;
                    if (!AnimationUtility.GetFloatValue(avatar, b, out float v)) { left.Add($"{b.path} {b.propertyName}: no resting value found"); continue; }
                    var toggles = w.Select(x => x.toggle).Distinct().ToList();
                    if (toggles.Count > 1) { left.Add($"{b.path} {b.propertyName}: animated in {toggles.Count} places ({string.Join(", ", toggles)})"); continue; }
                    if (w.Any(x => AnimationUtility.GetEditorCurve(x.clip, b).keys.All(k => Mathf.Abs(k.value - v) < 1e-4f))) continue;   // the toggle brings it back itself
                    AnimationUtility.SetEditorCurve(rest, b, AnimationCurve.Constant(0, 1f / 60f, v));
                    added.Add(b); at = Mathf.Min(at, i);
                }
        string tail = left.Count == 0 ? "" : $"; {left.Count} value(s) left as they are: {string.Join("; ", left.Take(6))}";
        if (added.Count == 0) return head + ", Echo's toggles already have their resting values, nothing added" + tail;
        if (!PortalBuildClips.Generated(fx)) throw new Exception($"this avatar mixes write defaults, so {added.Count} value(s) of Echo's toggles would stay on, and its FX controller isn't a build copy that Echo may edit: {AssetDatabase.GetAssetPath(fx)}");

        var sm = new AnimatorStateMachine { name = RestLayer, hideFlags = HideFlags.HideInHierarchy };
        if (EditorUtility.IsPersistent(fx)) { AssetDatabase.AddObjectToAsset(rest, fx); AssetDatabase.AddObjectToAsset(sm, fx); }
        var resting = sm.AddState("Resting"); resting.motion = rest; resting.writeDefaultValues = false;
        sm.defaultState = resting;
        // the layers from there on get the next number: whatever names one of them by number follows
        foreach (var l in layers) if (l.syncedLayerIndex >= at) l.syncedLayerIndex++;
        foreach (var ctrl in PortalBuildClips.Controllers(d).OfType<AnimatorController>().Where(PortalBuildClips.Generated))
            foreach (var c in ctrl.layers.Where(l => l.stateMachine).SelectMany(l => Behaviours(l.stateMachine)).OfType<VRC.SDKBase.VRC_AnimatorLayerControl>().Distinct())
                if (c.playable == VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX && c.layer >= at) { c.layer++; EditorUtility.SetDirty(c); }
        var all = layers.ToList();
        all.Insert(at, new AnimatorControllerLayer { name = RestLayer, stateMachine = sm, defaultWeight = 1, avatarMask = layers[at].avatarMask });
        if (at == 0) all[1].defaultWeight = 1;   // Unity plays the first layer in full whatever its weight says; now it has to say so
        fx.layers = all.ToArray();
        EditorUtility.SetDirty(fx);
        return $"{head}, mixed: {added.Count} resting value(s) of Echo's toggles added as a layer of their own (layer {at} of {all.Count}){tail}";
    }

    static IEnumerable<StateMachineBehaviour> Behaviours(AnimatorStateMachine sm) =>
        sm.behaviours.Concat(sm.states.SelectMany(s => s.state.behaviours)).Concat(sm.stateMachines.SelectMany(s => Behaviours(s.stateMachine))).Where(b => b);

    // Portal off = the blue frame rides your head (PortalMenu.Follow; avatars installed before 0.2.4 get it here, so a new
    // build alone fixes them). Every built clip that moves the blue frame (Portal On; with write defaults off also VRCFury's
    // off / defaults clip) switches the constraint with it: on pose (frame z = -D) = constraint off and the frame's whole
    // local pose back at its portal (the head's pose would otherwise stay on x, y and rotation); off pose = constraint on.
    public const string FollowPoint = "EchoPortalFollow";
    // The blue frame's own turn while the portal is off: in the shipped avatar and in every off clip. The follow sets the
    // frame's pose then, so it doesn't show, but it has to differ from the on pose (straight): Unity can skip writing an
    // animated value that is the same everywhere, and Portal On then left the frame turned with your head, so the blue ring
    // didn't cut you.
    public static readonly Quaternion OffTurn = Quaternion.Euler(0, 1, 0);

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
        // every axis, no lag: a follow changed by hand could let the frame's own off turn show
        follow.AffectsPositionX = follow.AffectsPositionY = follow.AffectsPositionZ = true;
        follow.AffectsRotationX = follow.AffectsRotationY = follow.AffectsRotationZ = true;
        var so = new SerializedObject(follow);
        if (so.FindProperty("SmoothingFactor") is SerializedProperty lag) { lag.floatValue = 0; so.ApplyModifiedPropertiesWithoutUndo(); }   // newer SDKs only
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
        frame.localRotation = OffTurn;
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        string path = AnimationUtility.CalculateTransformPath(frame, root);
        var zb = EditorCurveBinding.FloatCurve(path, typeof(Transform), "m_LocalPosition.z");
        var map = PortalBuildClips.MapFor(avatar);
        int on = 0, off = 0;
        bool full = PortalFull.Installed(rig);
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
            var turn = portalOn ? Quaternion.identity : OffTurn;
            Put(typeof(Transform), "m_LocalRotation.x", turn.x); Put(typeof(Transform), "m_LocalRotation.y", turn.y);
            Put(typeof(Transform), "m_LocalRotation.z", turn.z); Put(typeof(Transform), "m_LocalRotation.w", turn.w);
            if (full) AnimationUtility.SetEditorCurve(target, EditorCurveBinding.FloatCurve("", typeof(Animator), LiveParam), AnimationCurve.Constant(0, end, portalOn ? 1 : 0));
            EditorUtility.SetDirty(target);
            if (portalOn) on++; else off++;
        }
        if (on == 0) throw new Exception($"no built clip moves the blue frame to its portal ({path}): is the Portal On toggle still on the avatar?");
        if (wdOff && off == 0) throw new Exception("Portal On plays with write defaults off, but no built clip puts the blue frame back when it's off, so the " +
            "portal-off follow could never switch on again and others would stop seeing you after the first use. Please report this with your build log (VRCFury version).");
        string gateWarning = null;
        int gates = full ? GateOnLive(d, out gateWarning) : 0;
        if (gateWarning != null) Debug.LogWarning("[Portal] " + gateWarning + ": Portal Off while something of yours is in orange may leave you hidden from others until you switch Portal On and step out of orange.");
        PortalBuildClips.Rewire(d, map);
        return $"[Portal] portal-off follow: blue frame rides {head.name} ({(point.position - head.position).magnitude:0.##} m above it)" +
               $"{(added ? " (added: installed before 0.2.4)" : "")}, switched in {on} on / {off} off clip(s){(wdOff ? ", write defaults off" : "")}" +
               (full ? $"; full portaling's orange mode needs Portal On ({gates} gate transition(s))" : "") +
               (stray > 0 ? $"; {stray} constraint(s) removed from other frames" : "") + (straightened > 0 ? $"; {straightened} other frame(s) put straight on their portal" : "");
    }

    // Full portaling: the orange sensor's parameter (PortalFull.Param) can stay 1 after Portal Off switches the ring and its
    // receiver off with something of yours in orange (VRChat doesn't document a reset on disable). The gate would stay in
    // orange mode: your meshes hidden, the twin shown on the parked orange frame, so others would see none of you. The
    // clips that switch the follow (above) also set LiveParam (1 = portal on), an animated parameter: not synced, no
    // memory, and every client gets the same value from the synced Portal On. The gate goes to orange only while it is 1
    // and comes back as soon as it drops. Done here at build, so the install's Portal On toggle and its checks don't change.
    public const string LiveParam = "EchoPortals/InBLive";
    // The gate as built: a state machine (orange on InB > 0.5, back on InB < 0.5), or VRCFury's conversion of it into a
    // 1D blend tree on InB (normal clip below 0.5, orange clip from 0.5). Returns the gates changed; a gate Echo can't find
    // or may not edit is a warning (the old behaviour), not a stopped build.
    static int GateOnLive(VRCAvatarDescriptor d, out string warning)
    {
        warning = null;
        var transitions = new List<(AnimatorController ctrl, AnimatorState from, AnimatorStateTransition t)>();
        var trees = new List<(AnimatorController ctrl, BlendTree tree)>();
        foreach (var ctrl in PortalBuildClips.Controllers(d).OfType<AnimatorController>())
            foreach (var layer in ctrl.layers.Where(l => l.stateMachine))
                foreach (var st in PortalBuildClips.AllStates(layer.stateMachine))
                {
                    foreach (var t in st.transitions)
                        if (t.destinationState && t.conditions.Any(c => c.parameter == PortalFull.Param && c.mode == AnimatorConditionMode.Greater))
                            transitions.Add((ctrl, st, t));
                    foreach (var tree in Trees(st.motion))
                        if (tree.blendType == BlendTreeType.Simple1D && tree.blendParameter == PortalFull.Param && tree.children.Length == 2) trees.Add((ctrl, tree));
                }
        var ctrls = transitions.Select(x => x.ctrl).Concat(trees.Select(x => x.ctrl)).Distinct().ToList();
        if (ctrls.Count == 0) { warning = $"full portaling's gate (on {PortalFull.Param}) wasn't found in the built controllers"; return 0; }
        var notBuilt = ctrls.FirstOrDefault(c => !PortalBuildClips.Generated(c));
        if (notBuilt) { warning = "full portaling's gate is in a controller that isn't a build copy, so Echo Portals won't edit it: " + AssetDatabase.GetAssetPath(notBuilt); return 0; }
        foreach (var ctrl in ctrls)
        {
            if (!ctrl.parameters.Any(p => p.name == LiveParam)) ctrl.AddParameter(LiveParam, AnimatorControllerParameterType.Float);
            EditorUtility.SetDirty(ctrl);
        }
        foreach (var (ctrl, from, t) in transitions)
        {
            if (!t.conditions.Any(c => c.parameter == LiveParam)) t.AddCondition(AnimatorConditionMode.Greater, 0.5f, LiveParam);
            var orange = t.destinationState;
            if (!orange.transitions.Any(x => x.destinationState == from && x.conditions.Any(c => c.parameter == LiveParam)))
            {
                var back = orange.AddTransition(from); back.hasExitTime = false; back.duration = 0;
                back.AddCondition(AnimatorConditionMode.Less, 0.5f, LiveParam);
            }
        }
        foreach (var (ctrl, tree) in trees)
        {
            // the orange child becomes "LiveParam > 0.5 ? orange : normal", the same switch VRCFury built on InB
            var ch = tree.children;
            int lo = ch[0].threshold <= ch[1].threshold ? 0 : 1, hi = 1 - lo;
            if (ch[hi].motion is BlendTree done && done.blendParameter == LiveParam) continue;
            var live = new BlendTree
            {
                name = LiveParam + " > 0.5", hideFlags = HideFlags.HideInHierarchy, blendType = BlendTreeType.Simple1D,
                blendParameter = LiveParam, useAutomaticThresholds = false
            };
            if (EditorUtility.IsPersistent(ctrl)) AssetDatabase.AddObjectToAsset(live, ctrl);
            live.children = new[]
            {
                new ChildMotion { motion = ch[lo].motion, threshold = ch[lo].threshold, timeScale = 1 },
                new ChildMotion { motion = ch[hi].motion, threshold = ch[hi].threshold, timeScale = 1 }
            };
            ch[hi].motion = live;
            tree.children = ch;
            EditorUtility.SetDirty(tree);
        }
        return transitions.Count + trees.Count;
    }

    static IEnumerable<BlendTree> Trees(Motion m)
    {
        if (!(m is BlendTree t)) yield break;
        yield return t;
        foreach (var ch in t.children) foreach (var x in Trees(ch.motion)) yield return x;
    }

    static IEnumerable<AnimationClip> Clips(Motion m)
    {
        if (m is AnimationClip c) yield return c;
        else if (m is UnityEditor.Animations.BlendTree t) foreach (var ch in t.children) foreach (var x in Clips(ch.motion)) yield return x;
    }
}
