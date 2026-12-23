using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// After VRCFury has built the controllers: whatever the menus do to a wearer portal body (wardrobe on/off, parent toggles
// like hair styles, renderer on/off, material property animations like tattoos/decals/glow) is mirrored onto its copy,
// so the copy that comes out of B matches what's going into A. Blendshapes are handled by VRCFury BlendShape Link and
// material swaps by PortalSwaps (install) and PortalSwapBuild (build, 90). Properties owned by the cut are never mirrored.
public static partial class PortalMirror
{
    public static string Apply(GameObject avatar)
    {
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return "no rig";
        var copyRoots = PortalExits.Copies(rig);   // exit 1 + extra exits (phase 4a)
        if (copyRoots.Count == 0) throw new Exception("portal rig has no PortalB/Copy");
        // copies are paired by name (PortalBuilder.CopyPairs: "Back (Hair B)" next to "Back"); unlinked: see Blend
        var byPath = Pairs(root, rig, copyRoots, out var copiesOf, out var exitCopiesOf, out var unlinked);
        var blends = new Dictionary<EditorCurveBinding, AnimationCurve>(); int blendCurves = 0;
        IEnumerable<string> CopyPaths(SkinnedMeshRenderer s) => Paths(copiesOf[s], root);

        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var clips = PortalBuildClips.Clips(d);
        var privateCurve = PortalShaders.PrivateCurves(clips);
        var map = PortalBuildClips.MapFor(avatar);
        // Every Outfit (99650) also mirrors Full's hide switch. A puppet wears
        // the cut shader too, but has no orange twin to take over when hidden.
        var puppetPaths = PortalFull.Installed(rig)
            ? new HashSet<string>(root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => PortalBuilder.EchoPuppet(s.transform, root))
                .Select(s => AnimationUtility.CalculateTransformPath(s.transform, root)))
            : null;
        var moved = new Dictionary<string, string>();
        // Echo Easy's swap layer (above all toggles) switches every renderer: on while nobody is swapped (unless a toggle drove it
        // when that layer was made), off while swapped, and back. It took the copies along, but they only get their toggles
        // here. So its curves on the copies go, the mirror below makes them again from the wearer's, and while nobody is
        // swapped the copies belong to their toggles.
        var swap = EchoEasySwap(d);
        void FreeCopies(IEnumerable<UnityEditor.Animations.AnimatorState> states)
        {
            foreach (var clip in states.Select(s => s ? s.motion : null).OfType<AnimationClip>().Distinct())
            {
                var target = PortalBuildClips.Writable(clip, map);
                foreach (var cp in copiesOf.Keys.SelectMany(CopyPaths).Distinct())
                    AnimationUtility.SetEditorCurve(target, EditorCurveBinding.FloatCurve(cp, typeof(SkinnedMeshRenderer), "m_Enabled"), null);
            }
        }
        if (swap) FreeCopies(PortalBuildClips.AllStates(swap));
        var parents = ParentTargets(d, copiesOf, clips, moved, PortalCheck.Always(d)).ToLookup(x => x.source, x => x.target);
        int added = 0, clipsTouched = 0;
        foreach (var clip in clips)
        {
            if (moved.Count > 0) Retarget(clip, moved, map);
            var adds = new Dictionary<EditorCurveBinding, AnimationCurve>(); blends.Clear();
            void Add(EditorCurveBinding b, AnimationCurve c)
            {
                if (adds.TryGetValue(b, out var prev)) c = Min(prev, c);
                adds[b] = c;
            }
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
            {
                if (puppetPaths != null && b.propertyName == "material." + PortalShaderPatch.HideProp && puppetPaths.Contains(b.path))
                {
                    AnimationUtility.SetEditorCurve(PortalBuildClips.Writable(clip, map), b, null);
                    continue;
                }
                if (byPath.TryGetValue(b.path, out var s))
                {
                    if (PortalSps.BendGate(clip, b)) continue;
                    bool mat = b.propertyName.StartsWith("material.", StringComparison.Ordinal) && !privateCurve(s, b);
                    bool onOff = b.propertyName == "m_IsActive" || b.propertyName == "m_Enabled" && (!PortalRigid.Wearer(s) || b.type == typeof(SkinnedMeshRenderer));
                    if (!mat && !onOff) { blendCurves += Blend(clip, b, s, unlinked, copiesOf, root, blends); continue; }
                    var curve = AnimationUtility.GetEditorCurve(clip, b);
                    // full portaling's hide switch: only the orange exits' copies go with your normal set (they show what
                    // went into blue); the clone, the reverse copy and the orange-cut twin have their own switching
                    var targets = b.propertyName == "material." + PortalShaderPatch.HideProp
                        ? Paths(exitCopiesOf[s], root)
                        : CopyPaths(s);
                    foreach (var cp in targets) Add(EditorCurveBinding.FloatCurve(cp, b.type, b.propertyName), curve);
                }
                // A portal body can itself be the parent of another body.
                if (Active(b))
                    foreach (var dest in parents[b.path]) Add(dest, AnimationUtility.GetEditorCurve(clip, b));
            }
            if (adds.Count == 0 && blends.Count == 0) continue;
            var target = PortalBuildClips.Writable(clip, map);   // never edit the user's own clip assets: build clone instead
            foreach (var kv in adds)
            {
                var existing = AnimationUtility.GetEditorCurve(target, kv.Key);
                AnimationUtility.SetEditorCurve(target, kv.Key, existing != null ? Min(existing, kv.Value) : kv.Value);
                added++;
            }
            foreach (var kv in blends) AnimationUtility.SetEditorCurve(target, kv.Key, kv.Value); clipsTouched++;
        }
        if (swap) FreeCopies(new[] { swap.defaultState });   // "nobody is swapped"
        string sps = SpsBodies(byPath.Values.ToList(), copiesOf, copyRoots[0], root, rig, clips, map);
        int rewired = PortalBuildClips.Rewire(d, map);
        AssetDatabase.SaveAssets();
        return $"[Portal] mirror: {added} curves onto the copy in {clipsTouched} clips ({map.Count} build clones of the avatar's own clips, {rewired} motions rewired)" + Unlinked(unlinked, blendCurves, root) + sps;
    }

    internal static UnityEditor.Animations.AnimatorStateMachine EchoEasySwap(VRCAvatarDescriptor d) =>
        (d.baseAnimationLayers.FirstOrDefault(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as UnityEditor.Animations.AnimatorController)?.layers
            .FirstOrDefault(l => l.name != null && l.name.EndsWith(PortalBuildBounds.EchoEasyLast, StringComparison.Ordinal))?.stateMachine;

    internal static bool Active(EditorCurveBinding b) => b.type == typeof(GameObject) && b.propertyName == "m_IsActive";
    internal static bool Enabled(EditorCurveBinding b) => (b.type == typeof(SkinnedMeshRenderer) || b.type == typeof(Renderer)) && b.propertyName == "m_Enabled";

    // A pair of switches written together with identical values is already safe on one
    // flat binding. Compare all clips (including defaults), not just the current layer.
    internal static IEnumerable<(SkinnedMeshRenderer wearer, List<Transform> parents, bool gated, bool blocked, bool hidden)> Layout(
        Transform root, IEnumerable<SkinnedMeshRenderer> bodies, ILookup<(string, bool), (AnimationClip clip, EditorCurveBinding binding)> writers)
    {
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);
        bool Together(Transform t, Transform other, bool active)
        {
            var a = writers[(P(t), true)];
            var b = writers[(P(other), active)];
            return a.Any() && a.Count() == b.Count() && a.Zip(b, (x, y) => x.clip == y.clip &&
                AnimationUtility.GetEditorCurve(x.clip, x.binding).keys.SequenceEqual(AnimationUtility.GetEditorCurve(y.clip, y.binding).keys)).All(match => match);
        }
        foreach (var w in bodies)
        {
            var rigid = PortalRigid.GateParents(w);
            if (rigid != null) { yield return (w, rigid.ToList(), true, false, false); continue; }
            var parents = new List<Transform>();
            bool animatedRenderer = writers.Contains((P(w.transform), false));
            bool hidden = !w.gameObject.activeSelf && !writers.Contains((P(w.transform), true));
            bool blocked = !animatedRenderer && !w.enabled;
            for (var t = w.transform.parent; t && t != root; t = t.parent)
            {
                bool on = t.gameObject.activeSelf;
                if (!writers.Contains((P(t), true)))
                {
                    if (on) continue;
                    hidden = true;
                    if (!animatedRenderer) blocked = true;
                }
                else if (animatedRenderer && on == w.enabled && Together(t, w.transform, false) ||
                         parents.Any(p => on == p.gameObject.activeSelf && Together(t, p, true))) continue;
                parents.Add(t);
            }
            if (blocked) parents.Clear();
            bool gated = parents.Count > 1 || parents.Count == 1 && animatedRenderer;
            if (gated) parents.Reverse();
            yield return (w, parents, gated, blocked, blocked || hidden);
        }
    }

    internal static string Ambiguities(Transform root, Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> copies,
        out HashSet<SkinnedMeshRenderer> ambiguous)
    {
        // A literal "A/B" can also collide with the ordinary two-level path "A" then "B".
        var unsafePaths = new HashSet<SkinnedMeshRenderer>();
        foreach (var group in copies.Keys.Concat(copies.Values.SelectMany(cs => cs))
                     .GroupBy(s => AnimationUtility.CalculateTransformPath(s.transform, root)))
            if (group.Count() > 1 || !PortalRigid.Unique(group.First().transform, root)) unsafePaths.UnionWith(group);
        ambiguous = unsafePaths;
        var lines = new List<string>();
        foreach (var pair in copies)
        {
            var bad = pair.Value.Prepend(pair.Key).FirstOrDefault(unsafePaths.Contains);
            if (!bad) continue;
            var path = AnimationUtility.CalculateTransformPath(pair.Key.transform, root);
            string fix = "Give the objects different names and remove any '/' from their names";
            for (var t = bad.transform; t && t != root; t = t.parent)
            {
                if (t.name.Contains("/")) { fix = $"Remove '/' from '{t.name}'"; break; }
                if (string.IsNullOrEmpty(t.name)) { fix = "Give the unnamed object a name"; break; }
                if (t.parent.Cast<Transform>().Any(x => x != t && x.name == t.name))
                { fix = $"Rename one of the objects called '{t.name}' so their names differ"; break; }
            }
            lines.Add($"[Portal] The copy of '{path}' may stay on or off when you switch it. {fix}, then build again."
                .Replace('\r', ' ').Replace('\n', ' '));
        }
        if (lines.Count == 0) return "";
        return string.Join("\n", lines.Take(8)) + (lines.Count > 8 ? $"\n[Portal] {lines.Count - 8} more parts affected." : "");
    }

    static VRCAvatarDescriptor failedPreview;

    internal static void PrepareGates(VRCAvatarDescriptor d, Transform rig)
    {
        failedPreview = null;
        try
        {
            var root = d.transform;
            var copies = PortalBuilder.CopiesByWearer(PortalExits.Copies(rig), PortalBuilder.Wearers(root, rig), root);
            ParentTargets(d, copies, PortalBuildClips.Clips(d), null, null);
        }
        catch (Exception e)
        {
            failedPreview = d;
            Debug.LogWarning($"[Portal] Kept portal copies flat because visibility preview failed: {e.Message}");
        }
    }

    static List<(string source, EditorCurveBinding target)> ParentTargets(VRCAvatarDescriptor d,
        Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> copies, AnimationClip[] clips, Dictionary<string, string> moved, HashSet<AnimationClip> always)
    {
        var root = d.transform;
        bool preview = moved == null;
        var targets = new List<(string, EditorCurveBinding)>();
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);
        void Record(Transform source, Transform gate) => targets.Add((P(source), EditorCurveBinding.FloatCurve(P(gate), typeof(GameObject), "m_IsActive")));
        var skins = copies.Keys.Where(w => !PortalRigid.Wearer(w)).ToList();
        var skinPaths = new HashSet<string>(skins.Where(w => copies[w].Count > 0).Select(w => P(w.transform)));
        if (!preview && failedPreview == d)
        {
            foreach (var w in skins)
                for (var t = w.transform.parent; t && t != root; t = t.parent)
                    if (!skinPaths.Contains(P(t)) && root.Find(P(t)) == t)
                        foreach (var c in copies[w])
                            targets.Add((P(t), EditorCurveBinding.FloatCurve(P(c.transform), typeof(SkinnedMeshRenderer), "m_Enabled")));
            return targets;
        }
        var switches = from clip in clips from binding in AnimationUtility.GetCurveBindings(clip)
                       where Active(binding) || Enabled(binding) select (clip, binding);
        var writers = switches.ToLookup(x => (x.binding.path, Active(x.binding)));
        var warning = Ambiguities(root, copies, out var ambiguous);
        if (!preview && warning.Length > 0) Debug.LogWarning(warning);
        var restricted = new Lazy<ILookup<string, (bool active, string reason)>>(() =>
            (from kv in PortalBuildClips.RigidBlocks(d)
             from b in AnimationUtility.GetCurveBindings(kv.Key).Concat(AnimationUtility.GetObjectReferenceCurveBindings(kv.Key))
             select (b.path, active: Active(b), reason: $"clip '{kv.Key.name}' is restricted ({kv.Value})"))
            .ToLookup(x => x.path, x => (x.active, x.reason)));
        string GateProblem(string old, string wp, List<Transform> parents)
        {
            try
            {
                var index = restricted.Value;
                var reason = index[old].Concat(index[wp]).Concat(parents.SelectMany(t => index[P(t)].Where(x => x.active)))
                    .FirstOrDefault().reason;
                if (reason != null) return reason;
                if (!PortalBuildClips.IsolateGates(d.gameObject)) return "the shared clip cache is already in use";
                return null;
            }
            catch (Exception e) when (!preview) { return "couldn't check the clips: " + e.Message; }
        }
        foreach (var (w, parents, gated, blocked, hidden) in Layout(root, skins, writers))
        {
            if (preview && !gated) continue;
            bool unique = !ambiguous.Contains(w);
            string wp = P(w.transform);
            // The old loop handled a body path directly, otherwise only the first Find match.
            var flat = new List<string>();
            for (var t = w.transform.parent; t && t != root; t = t.parent)
            {
                string path = P(t);
                if (writers.Contains((path, true)) && !skinPaths.Contains(path) && (unique || root.Find(path) == t)) flat.Add(path);
            }
            foreach (var c in copies[w])
            {
                var leaf = c.transform;
                var old = P(leaf);
                void Flat(string path) => targets.Add((path, EditorCurveBinding.FloatCurve(old, typeof(SkinnedMeshRenderer), "m_Enabled")));
                bool StaysOff(bool active, bool value) => !value && !writers.Contains((wp, active)) && !writers.Contains((old, active));
                bool Independent(bool active) => writers[(old, active)].Any(x => !writers[(wp, active)].Any(y =>
                    x.clip == y.clip && x.binding.type == y.binding.type &&
                    AnimationUtility.GetEditorCurve(x.clip, x.binding).keys.SequenceEqual(AnimationUtility.GetEditorCurve(y.clip, y.binding).keys)));
                if (!hidden && parents.Count == 0 && !writers.Contains((wp, true)) && !writers.Contains((wp, false)) &&
                    !writers.Contains((old, true)) && !writers.Contains((old, false))) continue;
                if (Independent(true) || Independent(false))
                {
                    if (!preview) Debug.LogWarning($"[Portal] Kept '{old}' flat because it has its own visibility animation.");
                    foreach (var path in flat) Flat(path);
                    continue;
                }
                // new gates live under "<name>/": a sibling with that literal name would share their paths
                bool taken = gated && leaf.parent.Cast<Transform>().Any(x => x.name.StartsWith(c.name + "/", StringComparison.Ordinal));
                bool fallback = !unique || taken || ambiguous.Contains(c);
                if (fallback || hidden && (StaysOff(true, c.gameObject.activeSelf) || flat.Count == 0 && StaysOff(false, c.enabled)))
                {
                    if (preview) continue;
                    if (hidden && fallback && !clips.Any(clip => AnimationUtility.GetCurveBindings(clip)
                        .Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)).Any(b => b.path == old)))
                    { c.gameObject.SetActive(false); c.enabled = false; }
                    else foreach (var path in flat) Flat(path);
                    continue;
                }
                if (gated && GateProblem(old, wp, parents) is string reason)
                {
                    if (!preview) Debug.LogWarning($"[Portal] Kept '{old}' flat because {reason}.");
                    foreach (var path in flat) Flat(path);
                    continue;
                }
                if (preview) return targets;
                if (blocked)
                {
                    c.enabled = false;
                    continue;
                }
                // Installation can predate a wardrobe change. A new parent writer must
                // never expose a child that was switched off on the final avatar.
                bool Overridden(bool active) => writers[(wp, active)].Any(x => always.Contains(x.clip));
                if (c.gameObject.activeSelf != w.gameObject.activeSelf && (parents.Count > 0 || !Overridden(true)))
                    c.gameObject.SetActive(w.gameObject.activeSelf);
                if (!gated)
                {
                    bool enabled = w.enabled && PortalBuilder.ActiveUnder(w.transform.parent, root);
                    if (c.enabled != enabled && !Overridden(false)) c.enabled = enabled;
                    if (parents.Count > 0) Flat(P(parents[0]));
                    continue;
                }
                leaf.SetParent(PortalBuilder.ParentGates(leaf.parent, c.name, parents, Record, leaf.GetSiblingIndex()), false);
                c.enabled = w.enabled;
                moved.Add(old, P(leaf));
            }
        }
        return targets;
    }

    // Swaps, face links and other build tools already wrote the flat paths. Move those curves
    // on the writable build clip. Visibility is rebuilt solely from the wearer's writers below.
    static void Retarget(AnimationClip clip, Dictionary<string, string> moved, Dictionary<AnimationClip, AnimationClip> map)
    {
        foreach (var b in AnimationUtility.GetCurveBindings(clip).Concat(AnimationUtility.GetObjectReferenceCurveBindings(clip)))
        {
            if (!moved.TryGetValue(b.path, out var path)) continue;
            var dest = b; dest.path = path;
            var target = PortalBuildClips.Writable(clip, map);
            if (b.isPPtrCurve)
            {
                AnimationUtility.SetObjectReferenceCurve(target, dest, AnimationUtility.GetObjectReferenceCurve(target, b));
                AnimationUtility.SetObjectReferenceCurve(target, b, null);
            }
            else
            {
                if (!Active(b) && !Enabled(b)) AnimationUtility.SetEditorCurve(target, dest, AnimationUtility.GetEditorCurve(target, b));
                AnimationUtility.SetEditorCurve(target, b, null);
            }
        }
    }

    // pointwise minimum at the union of key times (on/off and most property curves are constants)
    static AnimationCurve Min(AnimationCurve a, AnimationCurve b)
    {
        var times = a.keys.Select(k => k.time).Concat(b.keys.Select(k => k.time)).Distinct().OrderBy(t => t).ToArray();
        var c = new AnimationCurve(times.Select(t => new Keyframe(t, Mathf.Min(a.Evaluate(t), b.Evaluate(t)))).ToArray());
        for (int i = 0; i < c.length; i++) { AnimationUtility.SetKeyLeftTangentMode(c, i, AnimationUtility.TangentMode.Constant); AnimationUtility.SetKeyRightTangentMode(c, i, AnimationUtility.TangentMode.Constant); }
        return c;
    }
}

public sealed class PortalMirrorBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99800;   // after VRCFury / NDMF / Thry lock; before the shader patch (99850)
    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        try { Debug.Log(PortalMirror.Apply(avatar)); return true; }
        catch (Exception e)
        {
            // never upload a portal avatar whose copy doesn't follow the menus
            PortalLog.Failed("mirror", e);
            return false;
        }
    }
}

// Pairing and the blendshape fallback (kept here so the steps above keep their line numbers in build-log stack traces).
public static partial class PortalMirror
{
    // wearer portal bodies that have a copy, every copy of each (all exits, clone, twin, reverse copy), the
    // exits' copies alone, and per wearer its copies without a working face link (decided before VRCFury ran,
    // PortalRootBones.DecideLinks; outside a build: the wearers whose link PortalGuides.LinkFace skips). Those copies get
    // their wearer's resting blendshape weights here, and its blendshape animations in Blend.
    static Dictionary<string, SkinnedMeshRenderer> Pairs(Transform root, Transform rig, List<Transform> copyRoots,
        out Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> copiesOf, out Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> exitCopiesOf,
        out Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> unlinked)
    {
        var bodies = PortalBuilder.Wearers(root, rig);
        copiesOf = PortalBuilder.CopiesByWearer(copyRoots, bodies, root);
        var wearer = copiesOf.Where(kv => kv.Value.Count > 0).Select(kv => kv.Key).ToList();
        var byPath = PortalBuilder.ByPath(root, wearer);
        var exits = PortalExits.All(rig).Select(e => e.Find("Copy")).Where(c => c).ToList();
        exitCopiesOf = copiesOf.ToDictionary(kv => kv.Key, kv => kv.Value.Where(c => exits.Any(e => c.transform.IsChildOf(e))).ToList());
        var linked = PortalRootBones.LinkedCopies(root);
        var all = copiesOf;
        unlinked = wearer.Where(s => s.sharedMesh && s.sharedMesh.blendShapeCount > 0)
            .Select(s => (s, cs: linked != null ? all[s].Where(c => !linked.Contains(c)).ToList()
                                : PortalBuilder.LinkFindsOtherSkin(s, root, rig) ? all[s] : new List<SkinnedMeshRenderer>()))
            .Where(x => x.cs.Count > 0).ToDictionary(x => x.s, x => x.cs);
        sharedMeshes = 0;
        foreach (var kv in unlinked)
        {
            var s = kv.Key;
            foreach (var c in kv.Value.Where(c => c.sharedMesh))
            {
                // a blendshape optimizer (VRCFury's) baked the copy's blendshapes away before this step, because nothing
                // animated them yet. The installer gave the copy its wearer's mesh: give it the wearer's build mesh again,
                // which keeps the shapes the wearer's animations use. Only when the copy lacks one of the wearer's shapes
                // and nothing else changed: same bones by name and the same UVs (a UV atlas on the wearer alone would
                // scramble the copy's textures). Bindposes may differ: VRCFury's Armature Link rewrites them, and the
                // copy's bones are copies of the avatar's bones, so the wearer's bindposes fit them.
                if (c.sharedMesh != s.sharedMesh && PortalRootBones.SameRecordedMesh(root, s, c) && LacksShape(s, c) && SameLayout(s, c)) { c.sharedMesh = s.sharedMesh; sharedMeshes++; }
                // by blendshape NAME: wearer and copy can still have different meshes here
                for (int i = 0; i < s.sharedMesh.blendShapeCount; i++)
                {
                    int ci = c.sharedMesh.GetBlendShapeIndex(s.sharedMesh.GetBlendShapeName(i));
                    if (ci >= 0) c.SetBlendShapeWeight(ci, s.GetBlendShapeWeight(i));
                }
            }
        }
        return byPath;
    }

    static int sharedMeshes;

    // the copy's mesh is missing a blendshape the wearer's mesh has (what an optimizer does to an unanimated copy)
    static bool LacksShape(SkinnedMeshRenderer s, SkinnedMeshRenderer c)
    {
        for (int i = 0; i < s.sharedMesh.blendShapeCount; i++)
            if (c.sharedMesh.GetBlendShapeIndex(s.sharedMesh.GetBlendShapeName(i)) < 0) return true;
        return false;
    }

    // the wearer's mesh fits the copy's skinning and textures: same vertices, sub-meshes, bone names (per index) and UVs
    static bool SameLayout(SkinnedMeshRenderer s, SkinnedMeshRenderer c)
    {
        Mesh a = s.sharedMesh, b = c.sharedMesh;
        Transform[] sb = s.bones, cb = c.bones;   // each .bones call copies the array
        if (a.vertexCount != b.vertexCount || a.subMeshCount != b.subMeshCount || sb.Length != cb.Length ||
            a.bindposes.Length != b.bindposes.Length) return false;
        for (int i = 0; i < sb.Length; i++)
            if ((sb[i] ? sb[i].name : null) != (cb[i] ? cb[i].name : null)) return false;
        // In play mode Unity can't read the UVs of a mesh without Read/Write (it logs an error and returns none, so two
        // unreadable meshes would compare equal). There the UVs are left out, so the play-mode preview matches the common
        // optimizer case; the upload build runs in edit mode, where the UVs are always compared.
        if (Application.isPlaying && (!a.isReadable || !b.isReadable)) return true;
        var ua = new List<Vector2>(); var ub = new List<Vector2>();
        a.GetUVs(0, ua); b.GetUVs(0, ub);
        return ua.SequenceEqual(ub);
    }

    // A lilToon portal body that is also an SPS plug: VRCFury patched its material (PortalSwapBuild gave the copies a patched
    // copy variant), which keeps its plug's id and reads the bend its plug's resolver (BakedSpsPlug) works out for that id
    // and the SPS player id. PortalSps gave exit 1 a copy of that resolver as player + 7, in the one clip that sets the SPS
    // ids; the copy body on exit 1 must read that one, so it gets player + 7 in the same clip (the mirror above gave it the
    // wearer's player id). Written after the mirror, whose minimum would undo it. Other copies (extra exits, twin, clone,
    // reverse copy) have no resolver of their own and keep the wearer's player id: they bend like the wearer.
    const string SpsIdLow = "material._SPS_IdLow", SpsIdHigh = "material._SPS_IdHigh", SpsPlayerHigh = "material._SPS_PlayerIdHigh";
    const float SpsPlayerOffset = 7f;
    static string SpsBodies(List<SkinnedMeshRenderer> wearer, Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> copiesOf, Transform exit1,
        Transform root, Transform rig, AnimationClip[] clips, Dictionary<AnimationClip, AnimationClip> map)
    {
        // SPS 2 unlocks the Poiyomi copy back to stock. SPS 3 keeps the patch on both shader families.
        var poi = wearer.Where(s => s.sharedMaterials.Any(m => m && m.HasProperty("_SPS_Bake") && PortalShaders.For(m) == PortalShaders.Poiyomi)).ToList();
        bool sps3 = PortalSps.IsSps3(root.gameObject) || poi.Any(s => s.sharedMaterials.Any(PortalPoiyomi.BinarySps));
        if (poi.Count > 0 && !sps3)
            Debug.LogWarning($"[Portal] SPS plug on a Poiyomi portal body ({string.Join(", ", Paths(poi, root))}): it goes through the portal cut like the " +
                             "rest of you, but the copy's plug stays straight (it doesn't bend toward sockets). lilToon plug meshes bend on the copy too.");
        var plugs = wearer.Where(s => s.sharedMaterials.Any(m => m && m.HasProperty("_SPS_Bake") && PortalShaders.LilToon.Recognizes(m))).ToList();
        if (sps3)
        {
            var targets = PortalSps.SpsTargets(new[] { root });   // includes bodies that get the plug material in a swap
            var straight = wearer.Where(s => targets.Contains(s) || plugs.Contains(s) || poi.Contains(s))
                .SelectMany(s => copiesOf[s]).Where(c => !targets.Contains(c)).ToList();
            if (straight.Count > 0)
                Debug.LogWarning($"[Portal] These SPS 3 plug copies stay straight because they have no receivers: {string.Join(", ", Paths(straight, root))}.");
        }
        if (plugs.Count == 0) return "";
        var plugPaths = new HashSet<string>(Paths(plugs, root));
        string rigPath = AnimationUtility.CalculateTransformPath(rig, root) + "/";
        var built = clips.Select(c => map.TryGetValue(c, out var m) ? m : c).Distinct().ToArray();
        var idClips = built.Where(c => AnimationUtility.GetCurveBindings(c).Any(b => (b.propertyName == SpsIdLow || b.propertyName == SpsIdHigh)
            && AnimationUtility.GetEditorCurve(c, b).keys.Any(k => k.value != 0f))).ToArray();
        bool hasPlayer = built.Any(c => AnimationUtility.GetCurveBindings(c).Any(b => plugPaths.Contains(b.path) && b.propertyName == SpsPlayerHigh));
        // PortalSps's copy resolvers: player + 7 on a rig path in that clip
        bool resolverCopied = idClips.Length == 1 && AnimationUtility.GetCurveBindings(idClips[0]).Any(b => b.propertyName == SpsPlayerHigh
            && b.path.StartsWith(rigPath, StringComparison.Ordinal) && AnimationUtility.GetEditorCurve(idClips[0], b).Evaluate(0) == SpsPlayerOffset);
        string what = $"; SPS plug on {plugs.Count} portal bodies: ";
        if (sps3 && (!hasPlayer || !resolverCopied)) return what + "SPS 3 material contacts";
        if (!hasPlayer) return what + "no SPS player curves (older VRCFury), the copy bends like you";
        if (!resolverCopied) return what + $"WARNING the plug's resolver wasn't copied to the exit ({idClips.Length} clips set SPS ids), the copy bends like you";
        var target = PortalBuildClips.Writable(idClips[0], map);
        int n = 0;
        foreach (var s in plugs)
            foreach (var c in copiesOf[s].Where(c => c.transform.IsChildOf(exit1)))
            {
                AnimationUtility.SetEditorCurve(target, EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(c.transform, root), typeof(SkinnedMeshRenderer), SpsPlayerHigh),
                    new AnimationCurve(new Keyframe(0f, SpsPlayerOffset)));
                n++;
            }
        return what + $"copy = SPS player +{SpsPlayerOffset} on {n} copies (reads the exit's resolver)";
    }

    static IEnumerable<string> Paths(IEnumerable<SkinnedMeshRenderer> rs, Transform root) => rs.Select(r => AnimationUtility.CalculateTransformPath(r.transform, root));

    // a blendshape curve of an unlinked wearer: the same curve on each of its copies that has a blendshape of that name
    // (what BlendShape Link would have done); returns how many copy curves it set
    static int Blend(AnimationClip clip, EditorCurveBinding b, SkinnedMeshRenderer s, Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> unlinked,
        Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> copiesOf, Transform root, Dictionary<EditorCurveBinding, AnimationCurve> blends)
    {
        if (!unlinked.TryGetValue(s, out var copies) || b.type != typeof(SkinnedMeshRenderer) || !b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal)) return 0;
        var curve = AnimationUtility.GetEditorCurve(clip, b);
        int n = 0;
        var shape = b.propertyName.Substring("blendShape.".Length);
        foreach (var c in copies.Where(c => c.sharedMesh && c.sharedMesh.GetBlendShapeIndex(shape) >= 0))
        { blends[EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(c.transform, root), b.type, b.propertyName)] = curve; n++; }
        return n;
    }

    static string Unlinked(Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> unlinked, int blendCurves, Transform root) => unlinked.Count == 0 ? "" :
        $"; {blendCurves} blendshape curves onto {unlinked.Values.Sum(v => v.Count)} copies of {string.Join(", ", unlinked.Keys.Select(s => AnimationUtility.CalculateTransformPath(s.transform, root)))} " +
        "(no working BlendShape Link: VRCFury would find another mesh of that name or the copy itself)" +
        (sharedMeshes > 0 ? $"; {sharedMeshes} of them given their wearer's build mesh (a blendshape optimizer had removed their blendshapes)" : "");
}
