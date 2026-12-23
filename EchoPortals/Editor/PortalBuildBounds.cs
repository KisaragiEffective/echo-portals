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
        try { PortalRootBones.Verify(avatar, "during Echo's build steps", keepPuppetFrames: true); }
        catch (System.Exception e) { Debug.LogWarning("[Portal] WARNING: couldn't check the portal renderers: " + e.Message); }
        AnimationClip resting = null;   // before Follow, which puts the portal-off follow in this clip too
        try { var said = Rest(avatar, rig, out resting); if (said.Contains("WARNING")) Debug.LogWarning(said); else Debug.Log(said); }
        catch (Exception e) { Debug.LogWarning($"[Portal] WARNING: couldn't check the write defaults{(resting ? "" : ", nothing changed")}. If Echo's toggles stay on after you switch them off: {FixDefaults} ({e})"); }
        try { PortalRigid.Rest(avatar, resting); }
        catch (Exception e) { PortalLog.Failed("rigid Size defaults", e); return false; }
        Quaternion followTurn;
        try { Debug.Log(Follow(avatar, rig, resting, out followTurn)); }
        catch (Exception e) { PortalLog.Failed("portal-off follow", e); return false; }   // never upload a portal that hides you from others
        var bodies = new List<string>();
        foreach (var r in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            bool onRig = r.rootBone && (r.rootBone.name == "FrameA" || r.rootBone.name == "FrameB") && r.rootBone.IsChildOf(rig);
            var puppet = PortalBuilder.EchoPuppet(r.transform, avatar.transform);
            if (puppet && (onRig || r.sharedMaterials.Any(m => PortalShaders.Cut(m) != null)))
            {
                PuppetFrame(r, puppet, followTurn);
                if (onRig || PortalRootBones.RecordedCopies(avatar.transform)?.ContainsKey(r) == true)
                    bodies.Add(AnimationUtility.CalculateTransformPath(r.transform, avatar.transform));
                continue;
            }
            if (!onRig) continue;
            r.updateWhenOffscreen = true;
            r.localBounds = PortalBuilder.Bounds();
            bodies.Add(AnimationUtility.CalculateTransformPath(r.transform, avatar.transform));
        }
        try { PortalRigid.Verify(avatar, building: true); }
        catch (Exception e) { PortalLog.Failed("rigid parts", e); return false; }
        try { PortalSize.ScaleCut(avatar.GetComponent<VRCAvatarDescriptor>(), bodies); }
        catch (Exception e) { PortalLog.Failed("avatar scale", e); return false; }
        Debug.Log($"[Portal] bounds and avatar scale set on {bodies.Count} portal renderers");
        // last Echo Portals step: VRChat's hard caps, counted after the bone trim (every exit / clone adds a body copy)
        int cons = avatar.GetComponentsInChildren<VRC.Dynamics.VRCConstraintBase>(true).Length;
        var spaces = PortalRigid.Get(avatar)?.spaces;
        int skipped = spaces?.skipped ?? 0;
        int optional = spaces?.automatic ?? PortalBoneParents.Outside(avatar, rig, cons, out skipped);
        if (spaces == null) cons += optional;
        try { PortalBoneParents.WarnLoose(avatar.transform, rig); }
        catch (Exception e) { Debug.LogWarning("[Portal] Couldn't check the copy's bones: " + e.Message); }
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
                PortalLog.Failed("full portaling", new Exception($"Echo can't hide these materials on your avatar because their shaders weren't patched: " +
                    $"{string.Join(", ", unhidden)}. Unlock and re-lock them, or turn full portaling off in Tools > Echo Portals > Planner."));
                return false;
            }
        }
        // for the planner: what this avatar really came to (SPS adds contacts only at build)
        var receivers = PortalSps.CopyWriters(rig);
        int dropped = PortalSps.DropIfOver(contacts, receivers);
        if (dropped > 0) contacts = avatar.GetComponentsInChildren<VRC.Dynamics.ContactBase>(true).Length;
        int writers = receivers.Length - dropped;
        UnityEditor.EditorPrefs.SetString(PortalPlanner.BuildKey(avatar), $"{cons}|{contacts}|{PortalExits.BodyCopies(rig)}|{PortalRigid.AddedConstraints(avatar)}|{(PortalFull.Installed(rig) ? avatar.GetComponentsInChildren<VRC.Dynamics.ContactBase>(true).Count(k => k.name == "PortalBodyProbe" || k.name == "FullSense") : 0)}|{System.DateTime.Now:yyyy-MM-dd HH:mm}" +
            (optional + skipped + writers > 0 ? $"|{optional}|{skipped}" : "") + (writers > 0 ? $"|{writers}" : ""));
        if (cons > 2000 || contacts > 256)
        {
            PortalLog.Failed("VRChat limits", new Exception($"Your avatar has {cons} constraints (VRChat allows 2,000) and {contacts} contacts (allows 256). " +
                (cons > 2000 ? "Remove extra exits or the clone in Tools > Echo Portals > Planner. " : "") +
                (contacts > 256 ? "Turn full portaling off in the Planner if you use it, or remove contacts (SPS sockets, touch toys) from the avatar." : "")));
            return false;
        }
        return true;
    }

    // After Echo Easy rebuilds outfits, the UV4 bake and the shader patch. Keep the
    // puppet origin 100 local units behind the cut, even if FrameA was parked elsewhere.
    static void PuppetFrame(SkinnedMeshRenderer skin, Transform puppet, Quaternion followTurn)
    {
        // The clone wears your materials: their face shadows (SDF) are made for the turn your own frame has while the portal is off.
        // A frame Echo Easy copied into the Puppet can have the ring's turn instead.
        int i = puppet.childCount;
        while (puppet.Find("EchoPortalFrame" + i)) i++;
        var frame = new GameObject("EchoPortalFrame" + i).transform;
        frame.SetParent(puppet, false);
        var center = new Vector3(0, 0, -100);
        frame.SetLocalPositionAndRotation(followTurn * -center, followTurn);
        skin.rootBone = frame;
        skin.updateWhenOffscreen = true;
        skin.localBounds = new Bounds(center, Vector3.one * 100);
    }

    // Echo's toggles only have an on clip. Write defaults bring the values back, or with write defaults off VRCFury's
    // "Defaults" clip does. On a mix (VRCFury built its layers with write defaults on, another layer has them off) neither
    // happens: every on/off toggle stuck on, so Portal Off left the rings and a placed ring stayed on the hand. Then Echo adds
    // one layer of its own, right below the lowest one its toggles play in, that holds their resting values. No mix = no change.
    // Only Echo's own objects: what is inside a body copy or a copied SPS piece is mirrored from your own animations
    // and stays in step with them.
    // It never stops a build: what it can't do safely it leaves as it was, with a warning that names the toggles.
    public const string RestLayer = "Echo Portals resting values";
    const string FixDefaults = "add VRCFury's Fix Write Defaults to the avatar (Force Off if your own animations have write defaults off), then build again.";
    public static string Rest(GameObject avatar, Transform rig, out AnimationClip resting)
    {
        resting = null;
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var own = d.baseAnimationLayers.FirstOrDefault(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController;
        if (!(own is AnimatorController fx))
            return own ? $"[Portal] WARNING: couldn't check the write defaults, the FX controller '{own.name}' is a {own.GetType().Name}. If Echo's toggles stay on after you switch them off: {FixDefaults}"
                       : "[Portal] write defaults: no FX controller to check";
        bool Direct(Motion m) => Trees(m).Any(t => t.blendType == BlendTreeType.Direct);   // always on: says nothing about the avatar
        var layers = fx.layers;
        var states = layers.SelectMany((l, i) => (l.stateMachine ? PortalBuildClips.AllStates(l.stateMachine) : Enumerable.Empty<AnimatorState>()).Select(st => (i, l, st))).ToList();
        var normal = states.Where(x => x.l.blendingMode != AnimatorLayerBlendingMode.Additive && !Direct(x.st.motion)).ToList();
        int on = normal.Count(x => x.st.writeDefaultValues), off = normal.Count - on;
        string head = $"{on} on / {off} off in the built FX";
        if (off == 0) return $"[Portal] write defaults: {head}, not mixed, nothing added";

        string rigPath = AnimationUtility.CalculateTransformPath(rig, avatar.transform) + "/";
        var mirrored = PortalExits.Copies(rig).Concat(rig.GetComponentsInChildren<Transform>(true).Where(t => t.name.StartsWith("PortalSps ", StringComparison.Ordinal)))
            .Select(t => AnimationUtility.CalculateTransformPath(t, avatar.transform) + "/").ToList();
        // every clip that writes one of Echo's own values, and which toggle it belongs to: in any of the avatar's controllers, a
        // layer is one toggle (it can have several clips), and so is each part of a one-state direct blend tree.
        // layer = its number in the FX if it plays there with write defaults on, else -1
        var writers = new Dictionary<EditorCurveBinding, List<(string id, string toggle, int layer, AnimationClip clip)>>();
        void Note(string id, string toggle, int layer, IEnumerable<AnimationClip> clips)
        {
            foreach (var clip in clips.Where(c => c).Distinct())
                foreach (var b in AnimationUtility.GetCurveBindings(clip))
                {
                    if (!b.path.StartsWith(rigPath, StringComparison.Ordinal) || mirrored.Any(p => b.path.StartsWith(p, StringComparison.Ordinal))) continue;
                    if (!writers.TryGetValue(b, out var w)) writers[b] = w = new List<(string, string, int, AnimationClip)>();
                    w.Add((id, toggle, layer, clip));
                }
        }
        foreach (var rc in PortalBuildClips.Controllers(d))
        {
            if (!(rc is AnimatorController ctrl)) { Note(rc.name, rc.name, -1, rc.animationClips); continue; }
            var ls = ctrl == fx ? layers : ctrl.layers;
            for (int i = 0; i < ls.Length; i++)
            {
                if (!ls[i].stateMachine) continue;
                var sts = PortalBuildClips.AllStates(ls[i].stateMachine).ToList();
                int At(AnimatorState st) => ctrl == fx && st.writeDefaultValues ? i : -1;
                if (sts.Count == 1 && sts[0].motion is BlendTree t && t.blendType == BlendTreeType.Direct)
                {
                    var ch = t.children;
                    for (int c = 0; c < ch.Length; c++) Note($"{ctrl.GetInstanceID()} {i} {c}", ToggleName(ch[c], ls[i].name), At(sts[0]), Clips(ch[c].motion));
                }
                else foreach (var st in sts) Note($"{ctrl.GetInstanceID()} {i}", Plain(ls[i].name), At(st), Clips(st.motion));
            }
        }
        // a layer with one state and one clip always plays (VRCFury's "Defaults" is one): what it writes comes back by itself
        var always = new HashSet<EditorCurveBinding>(states.GroupBy(x => x.i).Where(g => g.Count() == 1).Select(g => g.First().st.motion).OfType<AnimationClip>().SelectMany(AnimationUtility.GetCurveBindings));
        var rest = new AnimationClip { name = RestLayer };
        var covered = new SortedSet<string>(StringComparer.Ordinal);
        var left = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);   // toggle: what stays as it is, and why
        int at = layers.Length, count = 0;
        foreach (var kv in writers)
        {
            var b = kv.Key; var w = kv.Value;
            if (always.Contains(b) || w.All(x => x.layer < 0)) continue;
            var toggles = w.Select(x => x.toggle).Distinct().ToList();
            string why = null; float v = 0;
            if (w.Select(x => x.id).Distinct().Count() > 1) why = $"animated in several places: {string.Join(", ", toggles)}";
            else if (!PortalGuard.TryRead(avatar, b, out v)) why = "its resting value can't be read";
            if (why != null)
            {
                foreach (var t in toggles) (left.TryGetValue(t, out var l) ? l : left[t] = new List<string>()).Add($"{b.path} {b.propertyName}, {why}");
                continue;
            }
            if (w.Any(x => AnimationUtility.GetEditorCurve(x.clip, b).keys.All(k => Mathf.Abs(k.value - v) < 1e-4f))) continue;   // the toggle brings it back itself
            AnimationUtility.SetEditorCurve(rest, b, AnimationCurve.Constant(0, 1f / 60f, v));
            covered.UnionWith(toggles); count++;
            at = Mathf.Min(at, w.Where(x => x.layer >= 0).Min(x => x.layer));
        }
        string open = left.Count == 0 ? "" : $" These may stay on after you switch them off: {string.Join("; ", left.Select(x => $"'{x.Key}' ({x.Value[0]}{(x.Value.Count > 1 ? $", +{x.Value.Count - 1} more" : "")})"))}. If they do, {FixDefaults}";
        if (count == 0) return left.Count == 0 ? $"[Portal] write defaults: {head}, Echo's toggles already have their resting values, nothing added" : $"[Portal] WARNING: write defaults: {head}, nothing added.{open}";

        // the layers from there on get the next number: whatever names one of them by number has to follow
        var controls = LayerControls(d, fx, at, out var blocked);
        if (blocked != null) return $"[Portal] WARNING: write defaults: {head}, mixed, nothing added: {blocked}. These of Echo's toggles may stay on after you switch them off: {string.Join(", ", covered.Union(left.Keys).Select(t => $"'{t}'"))}. If they do, {FixDefaults}";

        // nothing on the avatar has changed up to here
        var sm = new AnimatorStateMachine { name = RestLayer, hideFlags = HideFlags.HideInHierarchy };
        if (EditorUtility.IsPersistent(fx)) { AssetDatabase.AddObjectToAsset(rest, fx); AssetDatabase.AddObjectToAsset(sm, fx); }
        var state = sm.AddState("Resting"); state.motion = rest; state.writeDefaultValues = false;
        sm.defaultState = state;
        foreach (var l in layers) if (l.syncedLayerIndex >= at) l.syncedLayerIndex++;
        var all = layers.ToList();
        all.Insert(at, new AnimatorControllerLayer { name = RestLayer, stateMachine = sm, defaultWeight = 1, avatarMask = PortalRigid.Active(avatar) ? null : layers[at].avatarMask });
        if (at == 0) all[1].defaultWeight = 1;   // Unity plays the first layer in full whatever its weight says; now it has to say so
        fx.layers = all.ToArray();
        resting = rest;
        foreach (var c in controls) { c.layer++; EditorUtility.SetDirty(c); }
        EditorUtility.SetDirty(fx);
        return $"[Portal] {(left.Count > 0 ? "WARNING: " : "")}write defaults: {head}, mixed: {count} resting value(s) of Echo's toggles added as a layer of their own (layer {at} of {all.Count}).{open}";
    }

    // whatever controls an FX layer from number `at` on; blocked = why those numbers can't be changed
    static List<VRC.SDKBase.VRC_AnimatorLayerControl> LayerControls(VRCAvatarDescriptor d, AnimatorController fx, int at, out string blocked)
    {
        var controls = new List<VRC.SDKBase.VRC_AnimatorLayerControl>(); blocked = null;
        if (!PortalBuildClips.Generated(fx)) blocked = $"the FX controller '{fx.name}' isn't a build copy, so Echo doesn't edit it";
        foreach (var rc in PortalBuildClips.Controllers(d))
        {
            var ctrl = BaseController(rc);
            bool mayEdit = ctrl && ctrl == rc && PortalBuildClips.Generated(ctrl);
            if (!ctrl) continue;
            var hits = Behaviours(ctrl).OfType<VRC.SDKBase.VRC_AnimatorLayerControl>().Distinct().Where(c => c.playable == VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX && c.layer >= at).ToList();
            if (hits.Count > 0 && !mayEdit) blocked = blocked ?? $"'{ctrl.name}' isn't a build copy and controls FX layers by number, and those would shift";
            controls.AddRange(hits);
        }
        return controls.Distinct().ToList();
    }

    // Adds a layer at the end of the FX. Echo Easy's swap layer hides your body while you are swapped with a clone and has to
    // stay last (Echo Easy stops the build otherwise): then the new layer goes right below it. Only for a layer that writes
    // nothing the swap layer writes. PortalSps' layers do (your sockets and plugs on / off), and below it they would lose.
    // (With a ticked rigid part they are made before the swap layer. That is fine: Echo Easy then leaves those values to them.)
    internal const string EchoEasyLast = "OCEcho Swap Body";
    internal static void AddLayer(VRCAvatarDescriptor d, AnimatorController fx, AnimatorControllerLayer layer)
    {
        var layers = fx.layers;
        int at = Array.FindIndex(layers, l => l.name != null && l.name.EndsWith(EchoEasyLast, StringComparison.Ordinal));
        if (at <= 0) { fx.AddLayer(layer); return; }
        var controls = LayerControls(d, fx, at, out var blocked);
        if (blocked != null)
        {
            Debug.LogWarning($"[Portal] WARNING: the layer '{layer.name}' couldn't go below Echo Easy's swap layer: {blocked}. Echo Easy may stop the build. If it does, untick swapping for the clones in Tools > Echo Easy.");
            fx.AddLayer(layer); return;
        }
        foreach (var l in layers) if (l.syncedLayerIndex >= at) l.syncedLayerIndex++;
        var all = layers.ToList();
        all.Insert(at, layer);
        fx.layers = all.ToArray();
        foreach (var c in controls) { c.layer++; EditorUtility.SetDirty(c); }
        EditorUtility.SetDirty(fx);
    }

    // "[VF12] Portal/Place A" / "VF12_Portal/Place A" = the toggle's menu path
    static string Plain(string s) => System.Text.RegularExpressions.Regex.Replace(s ?? "", @"^(\[VF\d+\] |VF\d+_)", "");
    static string ToggleName(ChildMotion part, string layer)
    {
        bool One(string p) => string.IsNullOrEmpty(p) || System.Text.RegularExpressions.Regex.IsMatch(p, @"^VF_?\d*_One$");   // VRCFury's always-on weight
        var name = new[] { part.directBlendParameter }.Concat(Trees(part.motion).Select(t => t.blendParameter)).FirstOrDefault(p => !One(p)) ?? Clips(part.motion).FirstOrDefault(c => c)?.name;
        return Plain(name ?? layer);
    }

    static AnimatorController BaseController(RuntimeAnimatorController rc)
    {
        while (rc is AnimatorOverrideController o) rc = o.runtimeAnimatorController;
        return rc as AnimatorController;
    }

    internal static IEnumerable<StateMachineBehaviour> Behaviours(VRCAvatarDescriptor d) =>
        PortalBuildClips.Controllers(d).Select(BaseController).Where(c => c).Distinct().SelectMany(Behaviours);

    // every state machine behaviour of a controller, synced layers' own ones included
    static IEnumerable<StateMachineBehaviour> Behaviours(AnimatorController ctrl)
    {
        var ls = ctrl.layers;
        IEnumerable<StateMachineBehaviour> In(AnimatorStateMachine sm) => sm.behaviours.Concat(sm.states.SelectMany(s => s.state.behaviours)).Concat(sm.stateMachines.SelectMany(s => In(s.stateMachine)));
        var found = ls.Where(l => l.stateMachine).SelectMany(l => In(l.stateMachine));
        foreach (var l in ls.Where(l => l.syncedLayerIndex >= 0 && l.syncedLayerIndex < ls.Length && ls[l.syncedLayerIndex].stateMachine))
            found = found.Concat(PortalBuildClips.AllStates(ls[l.syncedLayerIndex].stateMachine).SelectMany(st => l.GetOverrideBehaviours(st) ?? new StateMachineBehaviour[0]));
        return found.Where(b => b).ToList();
    }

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

    public static string Follow(GameObject avatar, Transform rig, AnimationClip resting = null) =>
        Follow(avatar, rig, resting, out _);

    static string Follow(GameObject avatar, Transform rig, AnimationClip resting, out Quaternion followTurn)
    {
        var root = avatar.transform;
        var pA = rig.Find("PortalA");
        var frame = pA ? PortalBuilder.Frame(pA) : null;
        if (!frame) throw new Exception("The blue portal's frame (FrameA) is missing. If you use AAO Trace And Optimize, " +
            "untick \"Remove unused Objects Automatically\" and build again. Otherwise check whether another tool removed the frame.");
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
        followTurn = Quaternion.Inverse(root.rotation) * point.rotation;
        follow.Sources[0] = new VRC.Dynamics.VRCConstraintSource(point, 1f, Vector3.zero, Vector3.zero);
        // a PhysBone chain that holds the head must not move it
        foreach (var pb in avatar.GetComponentsInChildren<VRC.Dynamics.VRCPhysBoneBase>(true))
            if (point.IsChildOf(pb.rootTransform ? pb.rootTransform : pb.transform) && !pb.ignoreTransforms.Contains(point)) pb.ignoreTransforms.Add(point);
        // only the blue frame rides the head; every other frame sits straight on its portal (a clone's frames are copies of
        // the blue one, which the follow may have moved and turned in the scene: 0.2.4 builds before this fix kept that turn)
        int stray = 0, straightened = 0;
        // Copied bones can have the same names as frames. Resolve frames only on the portals themselves.
        var clones = rig.Cast<Transform>().Where(t => System.Text.RegularExpressions.Regex.IsMatch(t.name, @"^Clone[AB]\d+$"));
        foreach (var portal in PortalExits.All(rig).Concat(clones))
        {
            var f = PortalBuilder.Frame(portal);
            if (!f) continue;
            foreach (var c in f.GetComponents<VRC.Dynamics.VRCConstraintBase>()) { UnityEngine.Object.DestroyImmediate(c); stray++; }
            bool clone = portal.name.StartsWith("Clone", StringComparison.Ordinal);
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
                    if (!st.writeDefaultValues && Clips(st.motion).Any(c => c != resting && AnimationUtility.GetEditorCurve(c, zb) is AnimationCurve z && z.length > 0 && Mathf.Abs(z.Evaluate(0) + PortalBuilder.D) < 1e-3f)) wdOff = true;
        foreach (var clip in PortalBuildClips.Clips(d))
        {
            var z = AnimationUtility.GetEditorCurve(clip, zb);
            if (z == null || z.length == 0) continue;
            bool portalOn = clip != resting && Mathf.Abs(z.Evaluate(0) + PortalBuilder.D) < 1e-3f;   // off = the scene's value (100, or wherever the follow left it)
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

    internal static IEnumerable<AnimationClip> Clips(Motion m)
    {
        if (m is AnimationClip c) yield return c;
        else if (m is UnityEditor.Animations.BlendTree t) foreach (var ch in t.children) foreach (var x in Clips(ch.motion)) yield return x;
    }
}
