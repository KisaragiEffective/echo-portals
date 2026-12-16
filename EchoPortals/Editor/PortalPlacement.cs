using System;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

// Hand placement: the portal sits `distance` in front of the palm, its "into" side (+z) facing away from the palm,
// its top towards the fingers. Optional "Upright" toggle: while placing, only the heading follows the hand.
public static class PortalPlacement
{
    public static string Apply(GameObject root, float distance, string clipFolder, string menu = "Portal")
    {
        var anim = root.GetComponent<Animator>();
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        var report = "";
        foreach (var (name, side) in new[] { ("PortalA", HumanBodyBones.RightHand), ("PortalB", HumanBodyBones.LeftHand) })
        {
            bool right = side == HumanBodyBones.RightHand;
            var hand = anim.GetBoneTransform(side);
            var (palm, fingers) = PalmFrame(anim, right);
            var world = Quaternion.LookRotation(palm, fingers);
            var c = rig.Find(name).GetComponent<VRCParentConstraint>();
            var s = c.Sources[0];
            s.ParentPositionOffset = hand.InverseTransformVector(palm * distance);   // unscaled metres in hand space
            s.ParentRotationOffset = (Quaternion.Inverse(hand.rotation) * world).eulerAngles;
            c.Sources[0] = s;
            c.RotationAtRest = Vector3.zero;
            EditorUtility.SetDirty(c);
            report += $"{name}: palm {palm:F2} fingers {fingers:F2} offset {s.ParentPositionOffset:F3}; ";
        }
        var upright = Clip(clipFolder, "Upright", clip =>
        {
            foreach (var n in new[] { "PortalA", "PortalB" })
            {
                var path = AnimationUtility.CalculateTransformPath(rig.Find(n), root.transform);
                foreach (var p in new[] { "AffectsRotationX", "AffectsRotationZ" })
                    AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve(path, typeof(VRCParentConstraint), p), AnimationCurve.Constant(0, 1f / 60f, 0));
            }
        });
        if (!rig.GetComponents<MonoBehaviour>().Any(m => m && m.GetType().FullName == "VF.Model.VRCFury" && ToggleName(m) == $"{menu}/Upright"))
            PortalMenu.AddToggle(rig.gameObject, $"{menu}/Upright", upright, defaultOn: false, saved: true);   // default off
        return report + "Upright toggle (default off, saved)";
    }

    // palm normal + finger direction in world space, from the finger bones (works in any pose)
    public static (Vector3 palm, Vector3 fingers) PalmFrame(Animator anim, bool right)
    {
        Transform B(HumanBodyBones b) => anim.GetBoneTransform(b);
        var hand = B(right ? HumanBodyBones.RightHand : HumanBodyBones.LeftHand);
        var index = B(right ? HumanBodyBones.RightIndexProximal : HumanBodyBones.LeftIndexProximal);
        var middle = B(right ? HumanBodyBones.RightMiddleProximal : HumanBodyBones.LeftMiddleProximal);
        var little = B(right ? HumanBodyBones.RightLittleProximal : HumanBodyBones.LeftLittleProximal);
        var fingers = (middle.position - hand.position).normalized;
        var across = index.position - little.position;
        var palm = Vector3.Cross(across, fingers).normalized * (right ? -1 : 1);
        fingers = Vector3.ProjectOnPlane(fingers, palm).normalized;
        return (palm, fingers);
    }

    static string ToggleName(MonoBehaviour m)
    {
        var content = m.GetType().GetField("content")?.GetValue(m);
        return content?.GetType().GetField("name")?.GetValue(content) as string;
    }

    static AnimationClip Clip(string folder, string name, Action<AnimationClip> fill)
    {
        // reinstall: refill the existing clip (same GUID) instead of piling up "Upright 1", "Upright 2", ...
        var path = $"{folder}/{name}.anim";
        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        if (clip) { clip.ClearCurves(); fill(clip); EditorUtility.SetDirty(clip); return clip; }
        clip = new AnimationClip { name = name };
        fill(clip);
        AssetDatabase.CreateAsset(clip, path);
        return clip;
    }
}
