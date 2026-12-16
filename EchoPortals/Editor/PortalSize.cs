using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Portal size slider. The patched shader multiplies its baked ring radius by
// lerp(Min, Max, _PortalRingSize) (PortalShaderPatch v3); the slider animates that property on every portal body and scales
// each Ring (contacts and window quads under the ring scale along). Each portal also gets a "Size" wrapper above its frame
// (kept at scale 1: scaling the frame does NOT scale a skinned mesh's local space, tried and dropped 12-16).
public static class PortalSize
{
    public const float Min = 0.5f, Max = 4f;   // ring radius 0.15 .. 1.2 m (the built ring is 0.3 m = 1)
    public static float DefaultSlider => (1f - Min) / (Max - Min);

    static IEnumerable<Transform> Portals(Transform rig) => new[] { rig.Find("PortalA") }.Concat(PortalExits.All(rig))
        .Concat(rig.Cast<Transform>().Where(t => t.name.StartsWith("CloneA", StringComparison.Ordinal) || t.name.StartsWith("CloneB", StringComparison.Ordinal)))
        .Where(t => t);

    public static string Apply(GameObject root, string clipFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);
        var moved = new Dictionary<string, string>();
        foreach (var portal in Portals(rig))
        {
            if (portal.Find("Size")) continue;
            var frame = PortalBuilder.Frame(portal);
            if (!frame) continue;
            var size = new GameObject("Size").transform;
            size.SetParent(portal, false);
            var old = P(frame);
            frame.SetParent(size, false);   // Size is identity at this point: same local values
            moved[old] = P(frame);
        }
        // clips that animate the frames (Portal On) follow the new path
        int rewired = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:AnimationClip", new[] { clipFolder }))
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(AssetDatabase.GUIDToAssetPath(guid));
            foreach (var b in AnimationUtility.GetCurveBindings(clip).Where(b => moved.ContainsKey(b.path)).ToArray())
            {
                var curve = AnimationUtility.GetEditorCurve(clip, b);
                AnimationUtility.SetEditorCurve(clip, b, null);
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(moved[b.path], b.type, b.propertyName), curve);
                rewired++;
            }
            EditorUtility.SetDirty(clip);
        }
        var cover = Cover(root, clipFolder, true);
        var clipAsset = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/Size.anim");
        if (!PortalMenu.HasToggle(rig.gameObject, $"{menu}/Size"))
            PortalMenu.AddToggle(rig.gameObject, $"{menu}/Size", clipAsset, saved: true, slider: true, defaultSlider: DefaultSlider);
        AssetDatabase.SaveAssets();
        return $"size: {moved.Count} frames wrapped, {rewired} clip curves re-pathed; {cover}; slider '{menu}/Size' (0 = {0.3f * Min:0.##} m, default {DefaultSlider:0.###} = 0.3 m, 1 = {0.3f * Max:0.##} m)";
    }

    // Size clip covers every portal (also exits / clone portals added later). create = make the clip if it isn't there.
    public static string Cover(GameObject root, string clipFolder, bool create = false)
    {
        var rig = root.transform.Find(PortalBuilder.RigName);
        var path = $"{clipFolder}/Size.anim";
        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        if (!clip && !create) return "no size slider yet";
        if (!clip) { clip = new AnimationClip { name = "Size" }; AssetDatabase.CreateAsset(clip, path); }
        clip.ClearCurves();
        int n = 0, m = 0;
        foreach (var portal in Portals(rig))
        {
            // the Size wrapper stays at 1: a skinned mesh's local space ignores its root bone's scale, so the cut can't be
            // scaled through the frame (tried 12-16: the copies showed far outside the ring). Only the ring is scaled.
            var size = portal.Find("Size");
            if (size && size.localScale != Vector3.one) { size.localScale = Vector3.one; EditorUtility.SetDirty(size); }
            var ring = portal.Find("Ring");
            if (!ring) continue;
            ring.localScale = Vector3.one * Min;   // rest = smallest; the slider's default puts it back at 1
            EditorUtility.SetDirty(ring);
            foreach (var ax in new[] { "x", "y", "z" })
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(ring, root.transform), typeof(Transform), "m_LocalScale." + ax), AnimationCurve.Constant(0, 1f / 60f, Max));
            n++;
        }
        // the cut radius: the patched shader's size property on every wearer portal body (PortalMirror copies the curve to
        // every exit copy, clone body and clone exit at build)
        foreach (var s in root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA"))
        {
            AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(s.transform, root.transform), typeof(SkinnedMeshRenderer), "material." + PortalShaderPatch.SizeProp), AnimationCurve.Constant(0, 1f / 60f, 1));
            m++;
        }
        EditorUtility.SetDirty(clip);
        return $"size clip: {n} rings + cut size on {m} portal bodies";
    }
}
