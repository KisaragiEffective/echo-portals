using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

// Portal size slider. The patched shader multiplies its baked ring radius by
// lerp(Min, Max, _PortalRingSize) and the avatar scale; the slider animates that property on every portal body and scales
// each Ring (contacts and window quads under the ring scale along). Each portal also gets a "Size" wrapper above its frame
// (kept at scale 1: scaling the frame does NOT scale a skinned mesh's local space, tried and dropped 12-16).
public static class PortalSize
{
    public const float Min = 0.5f, Max = 4f;   // ring radius 0.15 .. 1.2 m (the built ring is 0.3 m = 1)
    public static float DefaultSlider => (1f - Min) / (Max - Min);

    // The ring and the frame offset inherit the whole transform chain. The skinned cut measures both in metres.
    internal static float RootScale(Transform root, bool warn = false)
    {
        var s = root.lossyScale;
        float scale = s.z == 0 ? 1f : Mathf.Abs(s.z);
        if (warn && (s.z <= 0 || Mathf.Abs(s.x - scale) > scale * 0.0001f || Mathf.Abs(s.y - scale) > scale * 0.0001f))
            Debug.LogWarning($"[Portal] Avatar root scale {s:F5} including parents isn't uniform and positive. The cut uses {scale} on all axes and may miss the ring. Use the same positive scale on all three axes.");
        return scale;
    }

    // After the mirror and the write-defaults repair: one always-playing state, writing only the scale on every
    // frame-rooted renderer. Adding it at the end leaves the avatar's layer numbers and its own ScaleFactor users alone.
    internal static void ScaleCut(VRCAvatarDescriptor avatar, List<string> bodies)
    {
        const string param = "ScaleFactor", layer = "Echo Portals avatar scale";
        var fx = avatar.baseAnimationLayers.FirstOrDefault(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as AnimatorController;
        if (!fx || !PortalBuildClips.Generated(fx))
        {
            Debug.LogWarning("[Portal] WARNING: no FX controller made by this build was found, so the portal cut can't follow a height change in VRChat. At the uploaded height it lines up with the ring.");
            return;
        }
        var existing = fx.parameters.FirstOrDefault(p => p.name == param);
        if (existing == null) fx.AddParameter(new AnimatorControllerParameter { name = param, type = AnimatorControllerParameterType.Float, defaultFloat = 1 });
        else if (existing.type != AnimatorControllerParameterType.Float)
        {
            // the avatar works as uploaded; only a height change in VRChat isn't followed
            Debug.LogWarning($"[Portal] WARNING: this avatar's FX controller has {param} as {existing.type}, but VRChat's is a Float. If you change your avatar's height in VRChat, the portal cut won't line up with the ring. Change that parameter to Float.");
            return;
        }

        float scale = RootScale(avatar.transform);
        void Save(UnityEngine.Object o) { if (EditorUtility.IsPersistent(fx)) AssetDatabase.AddObjectToAsset(o, fx); }
        AnimationClip At(float factor)
        {
            var clip = new AnimationClip { name = layer + " x" + factor };
            var curve = AnimationCurve.Constant(0, 1f / 60f, scale * factor);
            foreach (var path in bodies)
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(SkinnedMeshRenderer), "material." + PortalShaderPatch.ScaleProp), curve);
            Save(clip);
            return clip;
        }

        // ScaleFactor is a ratio, not an eye height. Cover even OSC's 0.01 to 10000 m, with 1 exact and the normal
        // range away from the huge endpoint. Zero (an uninitialised animator) keeps the uploaded scale.
        float height = avatar.ViewPosition.y > 0 ? avatar.ViewPosition.y : 1f;
        var tree = new BlendTree { name = layer, blendType = BlendTreeType.Simple1D, blendParameter = param, useAutomaticThresholds = false };
        var rest = At(1);
        tree.AddChild(rest, 0);
        float low = Mathf.Min(0.001f, 0.01f / height);
        tree.AddChild(At(low), low);
        tree.AddChild(rest, 1);
        tree.AddChild(At(10), 10);
        float high = Mathf.Max(100, 10000f / height);
        tree.AddChild(At(high), high);
        Save(tree);
        var sm = new AnimatorStateMachine { name = layer, hideFlags = HideFlags.HideInHierarchy };
        Save(sm);
        var state = sm.AddState("Scale cut");
        state.motion = tree;
        state.writeDefaultValues = PortalSps.WriteDefaults(fx);   // like the avatar's other layers
        sm.defaultState = state;
        PortalBuildBounds.AddLayer(avatar, fx, new AnimatorControllerLayer { name = layer, stateMachine = sm, defaultWeight = 1 });
        EditorUtility.SetDirty(fx);
    }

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
