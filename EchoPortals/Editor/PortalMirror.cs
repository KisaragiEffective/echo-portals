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
public static class PortalMirror
{
    public static string Apply(GameObject avatar)
    {
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return "no rig";
        var copyRoots = PortalExits.Copies(rig);   // exit 1 + extra exits (phase 4a)
        if (copyRoots.Count == 0) throw new Exception("portal rig has no PortalB/Copy");
        var bodies = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();
        // copies are paired by name (PortalBuilder.CopyPairs: "Back (Lovely Long Hair)" next to "Back")
        var exit1 = PortalBuilder.CopyPairs(copyRoots[0], bodies, root);
        var wearer = bodies.Where(exit1.ContainsKey).ToList();
        var byPath = wearer.ToDictionary(s => AnimationUtility.CalculateTransformPath(s.transform, root));
        var copiesOf = PortalBuilder.CopiesByWearer(copyRoots, wearer, root);
        var exitCopiesOf = PortalBuilder.CopiesByWearer(PortalExits.All(rig).Select(e => e.Find("Copy")).Where(c => c), wearer, root);
        IEnumerable<string> Paths(IEnumerable<SkinnedMeshRenderer> rs) => rs.Select(r => AnimationUtility.CalculateTransformPath(r.transform, root));
        IEnumerable<string> CopyPaths(SkinnedMeshRenderer s) => Paths(copiesOf[s]);
        // wearers whose face link was skipped (VRCFury would find another skin by that name): blendshapes mirrored here
        var unlinked = new HashSet<SkinnedMeshRenderer>(wearer.Where(s => s.sharedMesh && s.sharedMesh.blendShapeCount > 0 && PortalBuilder.LinkFindsOtherSkin(s, root, rig)));
        foreach (var s in unlinked)
            foreach (var c in copiesOf[s].Where(c => c.sharedMesh == s.sharedMesh))
                for (int i = 0; i < s.sharedMesh.blendShapeCount; i++) c.SetBlendShapeWeight(i, s.GetBlendShapeWeight(i));
        int blendCurves = 0;

        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var clips = PortalBuildClips.Clips(d);
        var privateCurve = PortalShaders.PrivateCurves(clips);
        var map = PortalBuildClips.MapFor(avatar);
        int added = 0, clipsTouched = 0;
        foreach (var clip in clips)
        {
            var adds = new Dictionary<EditorCurveBinding, AnimationCurve>();
            var blends = new Dictionary<EditorCurveBinding, AnimationCurve>();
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
                    if (!mat && !onOff && unlinked.Contains(s) && b.type == typeof(SkinnedMeshRenderer) && b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal))
                    {
                        // the same blendshape on every copy that shares the mesh (what BlendShape Link would have done)
                        var bc = AnimationUtility.GetEditorCurve(clip, b);
                        foreach (var c in copiesOf[s].Where(c => c.sharedMesh == s.sharedMesh))
                        { blends[EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(c.transform, root), b.type, b.propertyName)] = bc; blendCurves++; }
                        continue;
                    }
                    if (!mat && !onOff) continue;
                    var curve = AnimationUtility.GetEditorCurve(clip, b);
                    // full portaling's hide switch: only the orange exits' copies go with your normal set (they show what
                    // went into blue); the clone, the reverse copy and the orange-cut twin have their own switching
                    var targets = b.propertyName == "material." + PortalShaderPatch.HideProp
                        ? Paths(exitCopiesOf[s])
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
            foreach (var kv in blends) AnimationUtility.SetEditorCurve(target, kv.Key, kv.Value);
            clipsTouched++;
        }
        int rewired = PortalBuildClips.Rewire(d, map);
        AssetDatabase.SaveAssets();
        return $"[Portal] mirror: {added} curves onto the copy in {clipsTouched} clips ({map.Count} build clones of the avatar's own clips, {rewired} motions rewired)" +
               (unlinked.Count > 0 ? $"; {blendCurves} blendshape curves of {string.Join(", ", unlinked.Select(s => AnimationUtility.CalculateTransformPath(s.transform, root)))} (another skin has its name, so it has no BlendShape Link)" : "");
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
