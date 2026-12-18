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
        var wearer = Pairs(root, rig, copyRoots, out var copiesOf, out var exitCopiesOf, out var unlinked);
        var blends = new Dictionary<EditorCurveBinding, AnimationCurve>(); int blendCurves = 0;
        var byPath = wearer.ToDictionary(s => AnimationUtility.CalculateTransformPath(s.transform, root));
        IEnumerable<string> CopyPaths(SkinnedMeshRenderer s) => Paths(copiesOf[s], root);

        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var clips = PortalBuildClips.Clips(d);
        var privateCurve = PortalShaders.PrivateCurves(clips);
        var map = PortalBuildClips.MapFor(avatar);
        int added = 0, clipsTouched = 0;
        foreach (var clip in clips)
        {
            var adds = new Dictionary<EditorCurveBinding, AnimationCurve>(); blends.Clear();
            void Add(EditorCurveBinding b, AnimationCurve c)
            {
                // two sources for one copy object (its own toggle + a parent toggle): visible only if both say so
                if (adds.TryGetValue(b, out var prev)) c = Min(prev, c);
                adds[b] = c;
            }
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
            {
                if (byPath.TryGetValue(b.path, out var s))
                {
                    bool mat = b.propertyName.StartsWith("material.", StringComparison.Ordinal) && !privateCurve(s, b);
                    bool onOff = b.propertyName == "m_IsActive" || b.propertyName == "m_Enabled";
                    if (!mat && !onOff) { blendCurves += Blend(clip, b, s, unlinked, copiesOf, root, blends); continue; }
                    var curve = AnimationUtility.GetEditorCurve(clip, b);
                    // full portaling's hide switch: only the orange exits' copies go with your normal set (they show what
                    // went into blue); the clone, the reverse copy and the orange-cut twin have their own switching
                    var targets = b.propertyName == "material." + PortalShaderPatch.HideProp
                        ? Paths(exitCopiesOf[s], root)
                        : CopyPaths(s);
                    foreach (var cp in targets) Add(EditorCurveBinding.FloatCurve(cp, b.type, b.propertyName), curve);
                }
                else if (b.type == typeof(GameObject) && b.propertyName == "m_IsActive")
                {
                    var t = root.Find(b.path);
                    if (!t || t.IsChildOf(rig)) continue;
                    // a parent toggle drives the copy's RENDERER on/off and its own toggle drives the GameObject: two
                    // properties, so a parent toggle and an own toggle in different layers can't overwrite each other
                    foreach (var w in wearer.Where(w => w.transform != t && w.transform.IsChildOf(t)))
                        foreach (var cp in CopyPaths(w))
                            Add(EditorCurveBinding.FloatCurve(cp, typeof(SkinnedMeshRenderer), "m_Enabled"), AnimationUtility.GetEditorCurve(clip, b));
                }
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
        string sps = SpsBodies(wearer, copiesOf, copyRoots[0], root, rig, clips, map);
        int rewired = PortalBuildClips.Rewire(d, map);
        AssetDatabase.SaveAssets();
        return $"[Portal] mirror: {added} curves onto the copy in {clipsTouched} clips ({map.Count} build clones of the avatar's own clips, {rewired} motions rewired)" + Unlinked(unlinked, blendCurves, root) + sps;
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
    // wearer portal bodies that have a copy on exit 1, every copy of each (all exits, clone, twin, reverse copy), the
    // exits' copies alone, and per wearer its copies without a working face link (decided before VRCFury ran,
    // PortalRootBones.DecideLinks; outside a build: the wearers whose link PortalGuides.LinkFace skips). Those copies get
    // their wearer's resting blendshape weights here, and its blendshape animations in Blend.
    static List<SkinnedMeshRenderer> Pairs(Transform root, Transform rig, List<Transform> copyRoots,
        out Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> copiesOf, out Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> exitCopiesOf,
        out Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> unlinked)
    {
        var bodies = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();
        var exit1 = PortalBuilder.CopyPairs(copyRoots[0], bodies, root);
        var wearer = bodies.Where(exit1.ContainsKey).ToList();
        copiesOf = PortalBuilder.CopiesByWearer(copyRoots, wearer, root);
        exitCopiesOf = PortalBuilder.CopiesByWearer(PortalExits.All(rig).Select(e => e.Find("Copy")).Where(c => c), wearer, root);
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
        return wearer;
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
        // Poiyomi: the copy keeps an unpatched copy of the material (a locked SPS material is unlocked back to stock for it)
        var poi = wearer.Where(s => s.sharedMaterials.Any(m => m && m.HasProperty("_SPS_Bake") && PortalShaders.For(m) == PortalShaders.Poiyomi)).ToList();
        if (poi.Count > 0)
            Debug.LogWarning($"[Portal] SPS plug on a Poiyomi portal body ({string.Join(", ", Paths(poi, root))}): it goes through the portal cut like the " +
                             "rest of you, but the copy's plug stays straight (it doesn't bend toward sockets). lilToon plug meshes bend on the copy too.");
        var plugs = wearer.Where(s => s.sharedMaterials.Any(m => m && m.HasProperty("_SPS_Bake") && PortalShaders.LilToon.Recognizes(m))).ToList();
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
