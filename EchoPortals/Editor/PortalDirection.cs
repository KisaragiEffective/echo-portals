using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

// Two-way (as a role swap) and long reach:
//  - placement moves from the portals to two "spots" (SpotA / SpotB: hand-following while placing, frozen in the world after);
//    each portal follows a spot. "Swap direction" makes the blue portal (the way in) follow the other spot, so blue and
//    orange trade places and you go through the other way without placing again. One copy body, no extra cost.
//  - "Reach" slider: while placing, push the ring from 12 cm up to 5 m in front of the palm (a far wall / the floor ahead).
//    Avatars can't sense world geometry, so there is no wall snapping.
public static class PortalDirection
{
    public const float MaxReach = 5f;

    public static string Apply(GameObject root, string clipFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        if (rig.Find("SpotA")) return "direction/reach already set up";
        var pA = rig.Find("PortalA"); var pB = rig.Find("PortalB");
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);

        // 1) spots take over the hand placement constraints
        Transform Spot(Transform portal, string name)
        {
            var spot = new GameObject(name).transform;
            spot.SetParent(rig, false);
            spot.SetPositionAndRotation(portal.position, portal.rotation);
            var old = portal.GetComponent<VRCParentConstraint>();
            UnityEditorInternal.ComponentUtility.CopyComponent(old);
            UnityEditorInternal.ComponentUtility.PasteComponentAsNew(spot.gameObject);
            UnityEngine.Object.DestroyImmediate(old);
            return spot;
        }
        var oldA = P(pA); var oldB = P(pB);
        var sA = Spot(pA, "SpotA"); var sB = Spot(pB, "SpotB");

        // 2) each portal follows its own spot (source0) or, swapped, the other one (source1)
        void Follow(Transform portal, Transform own, Transform other)
        {
            var c = portal.gameObject.AddComponent<VRCParentConstraint>();
            c.GlobalWeight = 1; c.SolveInLocalSpace = false; c.Locked = true; c.FreezeToWorld = false; c.RebakeOffsetsWhenUnfrozen = false; c.IsActive = true;
            c.Sources.Add(new VRCConstraintSource(own, 1f, Vector3.zero, Vector3.zero));
            c.Sources.Add(new VRCConstraintSource(other, 0f, Vector3.zero, Vector3.zero));
            EditorUtility.SetDirty(c);
        }
        Follow(pA, sA, sB); Follow(pB, sB, sA);

        // 3) existing clips that drive the placement constraint (Place A/B, Upright) now drive the spots
        int moved = 0;
        foreach (var guid in AssetDatabase.FindAssets("t:AnimationClip", new[] { clipFolder }))
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(AssetDatabase.GUIDToAssetPath(guid));
            foreach (var b in AnimationUtility.GetCurveBindings(clip).Where(b => b.type == typeof(VRCParentConstraint) && (b.path == oldA || b.path == oldB)))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, b);
                AnimationUtility.SetEditorCurve(clip, b, null);
                AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(b.path == oldA ? P(sA) : P(sB), b.type, b.propertyName), curve);
                moved++;
            }
        }

        // 4) Swap direction toggle
        var swap = Clip(clipFolder, "SwapDirection", clip =>
        {
            foreach (var p in new[] { pA, pB })
            {
                Set(clip, P(p), "Sources.source0.Weight", 0);
                Set(clip, P(p), "Sources.source1.Weight", 1);
            }
        });
        PortalMenu.AddToggle(rig.gameObject, $"{menu}/Swap direction", swap);

        // 5) Reach slider: the hand offset grows along the palm normal (rest = the 12 cm placement offset)
        var reach = Clip(clipFolder, "Reach", clip =>
        {
            foreach (var s in new[] { sA, sB })
            {
                var off = s.GetComponent<VRCParentConstraint>().Sources[0].ParentPositionOffset;
                var far = off.normalized * MaxReach;
                Set(clip, P(s), "Sources.source0.ParentPositionOffset.x", far.x);
                Set(clip, P(s), "Sources.source0.ParentPositionOffset.y", far.y);
                Set(clip, P(s), "Sources.source0.ParentPositionOffset.z", far.z);
            }
        });
        PortalMenu.AddToggle(rig.gameObject, $"{menu}/Reach", reach, slider: true);

        AssetDatabase.SaveAssets();
        return $"spots + follow constraints; {moved} placement curves moved to the spots; toggles '{menu}/Swap direction' and slider '{menu}/Reach' (0 = 12 cm, 1 = {MaxReach} m)";
    }

    static void Set(AnimationClip c, string path, string prop, float v) =>
        AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(path, typeof(VRCParentConstraint), prop), AnimationCurve.Constant(0, 1f / 60f, v));

    // shared by every scene that uses the rig: reuse (refilled), never duplicate
    static AnimationClip Clip(string folder, string name, Action<AnimationClip> fill)
    {
        var path = $"{folder}/{name}.anim";
        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        if (clip) { clip.ClearCurves(); fill(clip); EditorUtility.SetDirty(clip); return clip; }
        clip = new AnimationClip { name = name };
        fill(clip);
        AssetDatabase.CreateAsset(clip, path);
        return clip;
    }
}
