using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// Fewer constraints: every copied bone follows its wearer bone with a local-space parent constraint (~360 per exit). A
// wearer bone that can never move relative to its parent at runtime doesn't need one: its copy keeps the same local pose
// under its own (followed) parent. At build, after VRCFury (PhysBones and armature links are final), a bone counts as
// MOVING if it is a humanoid bone, an eye-look bone, inside a PhysBone chain, carries a constraint, or is animated by any
// clip of the built controllers (transform curves). Every other copied bone gets its local pose baked and loses its
// constraint.
public static class PortalBoneTrim
{
    public static string Apply(GameObject avatar) => Apply(avatar, null);

    // A late optional pass trims only its own links. Leave all earlier results and the world/local relays alone.
    internal static string Apply(GameObject avatar, List<VRCParentConstraint> links,
        List<VRCParentConstraint> existing = null, List<VRCScaleConstraint> scales = null, Action<int> projected = null)
    {
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return "no rig";
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var moving = new HashSet<Transform>();

        var anim = avatar.GetComponent<Animator>();
        if (anim && anim.isHuman)
            foreach (HumanBodyBones b in Enum.GetValues(typeof(HumanBodyBones)))
                if (b != HumanBodyBones.LastBone && anim.GetBoneTransform(b) is Transform t) moving.Add(t);
        if (d.enableEyeLook)
        {
            var e = d.customEyeLookSettings;
            moving.Add(e.leftEye); moving.Add(e.rightEye);
            if (e.eyelidType == VRCAvatarDescriptor.EyelidType.Bones)   // VRChat moves eyelid bones for blinking
                foreach (var t in new[] { e.upperLeftEyelid, e.upperRightEyelid, e.lowerLeftEyelid, e.lowerRightEyelid }) moving.Add(t);
        }
        if (d.lipSync == VRC.SDKBase.VRC_AvatarDescriptor.LipSyncStyle.JawFlapBone) moving.Add(d.lipSyncJawBone);   // jaw-flap lip sync

        int pbs = 0;
        foreach (var pb in avatar.GetComponentsInChildren<VRCPhysBoneBase>(true))
        {
            if (pb.transform.IsChildOf(rig)) continue;
            var start = pb.rootTransform ? pb.rootTransform : pb.transform;
            foreach (var t in start.GetComponentsInChildren<Transform>(true)) moving.Add(t);
            pbs++;
        }
        // constraints move their TARGET (VRCFury's limb scaling puts scale constraints elsewhere and retargets them at bones)
        var scaled = new HashSet<Transform>();
        foreach (var c in avatar.GetComponentsInChildren<VRCConstraintBase>(true))
        {
            if (c.transform.IsChildOf(rig)) continue;
            var target = c.TargetTransform ? c.TargetTransform : c.transform;
            moving.Add(target);
            if (c is VRCScaleConstraint) scaled.Add(target);
        }
        foreach (var c in avatar.GetComponentsInChildren<Component>(true).OfType<UnityEngine.Animations.IConstraint>()) moving.Add(((Component)c).transform);

        int curves = 0;
        void Scan(IEnumerable<AnimationClip> clips, Transform from)
        {
            foreach (var clip in clips)
                foreach (var b in AnimationUtility.GetCurveBindings(clip))
                {
                    if (b.type != typeof(Transform)) continue;
                    var t = b.path.Length == 0 ? from : from.Find(b.path);
                    if (t && moving.Add(t)) curves++;
                    if (t && b.propertyName.StartsWith("m_LocalScale", StringComparison.Ordinal)) scaled.Add(t);
                }
        }
        Scan(PortalBuildClips.Clips(d), root);
        // a prop can have its own Animator (a rifle's bolt)
        if (links != null)
            foreach (var a in avatar.GetComponentsInChildren<Animator>(true))
                if (a.transform != root && !a.transform.IsChildOf(rig) && a.runtimeAnimatorController)
                    Scan(a.runtimeAnimatorController.animationClips.Where(x => x), a.transform);
        moving.Remove(null);

        // copied bones: a local-space parent constraint with one source, a wearer transform of the same name, under an
        // exit's Flip (PortalSps' own build copies and the hips copy follow rig objects, so they stay untouched)
        // exits' Flip, clone exits' Flip, clone bodies' Body
        var flips = PortalExits.All(rig).Concat(PortalExits.Clones(rig)).Concat(PortalExits.FullParts(rig)).SelectMany(e => new[] { e.Find("Flip"), e.Find("Body") }).Where(f => f).ToList();
        if (existing != null) links.AddRange(existing);
        int removed = 0, kept = 0, scaleAdded = 0;
        foreach (var c in links ?? (IEnumerable<VRCParentConstraint>)rig.GetComponentsInChildren<VRCParentConstraint>(true))
        {
            if (!flips.Any(f => c.transform.IsChildOf(f)) || !c.SolveInLocalSpace || c.Sources.Count != 1) continue;
            var src = c.Sources[0].SourceTransform;
            bool rigid = existing?.Contains(c) == true;
            if (!src || src.IsChildOf(rig) || !src.IsChildOf(root) || src.name != c.transform.name && !rigid) continue;
            bool addScale = (scaled.Contains(src) || (rigid || links != null) && src.GetComponent<UnityEngine.Animations.ScaleConstraint>()) && !c.GetComponent<VRCScaleConstraint>();
            if (projected != null)
            {
                if (addScale) scaleAdded++;
                if (!moving.Contains(src)) removed++;
                continue;
            }
            if (addScale)
            {
                // a parent constraint carries no scale: limb scaling would make the copy's arms / legs a few % off (1.5 cm at the hand)
                var sc = c.gameObject.AddComponent<VRCScaleConstraint>();
                if (rigid) scales.Add(sc);
                sc.Sources.Add(new VRCConstraintSource(src, 1f, Vector3.zero, Vector3.zero));
                sc.SolveInLocalSpace = true; sc.GlobalWeight = 1; sc.Locked = true; sc.IsActive = true;
                scaleAdded++;
            }
            if (rigid || moving.Contains(src)) { kept++; continue; }
            c.transform.localPosition = src.localPosition; c.transform.localRotation = src.localRotation; c.transform.localScale = src.localScale;
            UnityEngine.Object.DestroyImmediate(c);
            removed++;
        }
        int total = avatar.GetComponentsInChildren<VRCConstraintBase>(true).Length;
        projected?.Invoke(total + scaleAdded - removed);
        return $"[Portal] bone trim: {removed} copied-bone constraints removed (static wearer bones), {kept} kept (moving: humanoid, {pbs} PhysBones, constraints, {curves} clip-animated transforms); {scaleAdded} scale constraints added (limb scaling on {scaled.Count} bones); avatar now {total} constraints";
    }
}

public sealed class PortalBoneTrimBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99870;   // after VRCFury / mirror / shader patch, before bounds (99900)
    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        if (PortalRigid.Get(avatar)?.spaces != null) return true;
        try { Debug.Log(PortalBoneTrim.Apply(avatar)); }
        catch (Exception e)
        {
            if (PortalRigid.Active(avatar)) { PortalLog.Failed("rigid bone trim", e); return false; }
            Debug.LogWarning("[Portal] bone trim skipped (all constraints kept): " + e.Message);
        }
        return true;
    }
}
