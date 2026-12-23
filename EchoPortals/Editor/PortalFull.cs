using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// Full portaling: the way back too. Push something into ORANGE and it comes out of BLUE.
//  - Your meshes can only be cut at one ring (the cut lives in one root bone's space), so a TWIN of your meshes rides your
//    real skeleton (no constraints) with its root bone at orange's frame: cut at orange.
//  - Rev (under PortalA): a body copy that shows what went into orange, coming out of blue (like an exit, mirrored the
//    other way: hips follow PortalB/InB). One body copy (~330-360 constraints).
//  - A sensor at orange (own body probes, added at build) switches: something of yours is in orange -> your normal meshes
//    hide (_PortalHide, patched shader v4), the orange exits' copies hide with them, the twin + Rev show. One ring at a
//    time: while something of yours is in orange, orange wins (blue doesn't cut you).
// Menu: Portal/Full portaling (default off, saved) arms the sensor.
public static class PortalFull
{
    public const string Param = "EchoPortals/InB";
    public const string Tag = "EchoPortalsBody";

    public static bool Installed(Transform rig) => rig && rig.Find("Twin") && rig.Find("PortalA/Rev");

    public static string Add(GameObject root, string clipFolder, string matFolder, string swapFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        if (Installed(rig)) return "full portaling kept";
        // check everything that can fail BEFORE touching the scene, so a failed Add never leaves a half install
        if (Type.GetType("com.vrcfury.api.FuryComponents, com.vrcfury.api") == null) throw new InvalidOperationException("VRCFury's public API wasn't found: update VRCFury");
        if (!AssetDatabase.IsValidFolder(clipFolder)) throw new InvalidOperationException($"clip folder {clipFolder} not found");
        if (!rig.Find("PortalA") || !rig.Find("PortalB") || !root.GetComponent<Animator>() || !root.GetComponent<Animator>().isHuman)
            throw new InvalidOperationException("needs the portal rig (PortalA / PortalB) on a humanoid avatar");
        // leftovers of an earlier failed or hand-edited install: clear them first (no second Rev / gate / controller)
        if (rig.Find("Twin") || rig.Find("PortalA/Rev") || rig.Find("PortalB/InB") || rig.Find("PortalB/Ring/FullGate")) Remove(root, clipFolder, matFolder, swapFolder, menu);
        var pA = rig.Find("PortalA"); var pB = rig.Find("PortalB");
        var frameA = PortalBuilder.Frame(pA); var frameB = PortalBuilder.Frame(pB);
        var hips = root.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips);
        var vf = Type.GetType("VF.Model.VRCFury, VRCFury");
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);
        void Follow(Transform t, Transform src, bool local)
        {
            if (!t.TryGetComponent<VRCParentConstraint>(out var c)) c = t.gameObject.AddComponent<VRCParentConstraint>();
            c.Sources.Clear(); c.Sources.Add(new VRCConstraintSource(src, 1f, Vector3.zero, Vector3.zero));
            c.SolveInLocalSpace = local; c.GlobalWeight = 1; c.Locked = true; c.IsActive = true; c.FreezeToWorld = false; c.RebakeOffsetsWhenUnfrozen = false;
            EditorUtility.SetDirty(c);
        }
        var wearer = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();
        if (PortalRootBones.Marked(rig)) wearer.RemoveAll(w => PortalBuilder.EchoPuppet(w.transform, root.transform));

        // InB: your hips relative to orange
        var inB = pB.Find("InB");
        if (!inB) { inB = new GameObject("InB").transform; inB.SetParent(pB, false); Follow(inB, hips, false); }

        // Rev: exit 1's Flip + Copy, moved under blue; hips follow InB; skins cut at blue's frame (copy materials show the
        // part on blue's front side)
        var rev = UnityEngine.Object.Instantiate(pB.gameObject, pA).transform;
        rev.name = "Rev"; rev.localPosition = Vector3.zero; rev.localRotation = Quaternion.identity; rev.localScale = Vector3.one;
        foreach (Transform ch in rev.Cast<Transform>().ToArray()) if (ch.name != "Flip" && ch.name != "Copy") UnityEngine.Object.DestroyImmediate(ch.gameObject);
        foreach (var c in rev.GetComponentsInChildren<ContactBase>(true)) UnityEngine.Object.DestroyImmediate(c);
        foreach (var c in rev.GetComponentsInChildren<Camera>(true)) UnityEngine.Object.DestroyImmediate(c.gameObject);
        if (vf != null) foreach (var c in rev.GetComponentsInChildren(vf, true)) UnityEngine.Object.DestroyImmediate(c);
        if (rev.TryGetComponent<VRCParentConstraint>(out var revFollow)) UnityEngine.Object.DestroyImmediate(revFollow);
        var flip = rev.Find("Flip");
        foreach (Transform ch in flip.Cast<Transform>().ToArray()) if (ch.name != hips.name) UnityEngine.Object.DestroyImmediate(ch.gameObject);
        flip.gameObject.SetActive(true); rev.Find("Copy").gameObject.SetActive(true);
        Follow(flip.Find(hips.name), inB, true);
        foreach (var s in rev.Find("Copy").GetComponentsInChildren<SkinnedMeshRenderer>(true)) { s.rootBone = frameA; s.probeAnchor = flip.Find(hips.name); EditorUtility.SetDirty(s); }
        rev.gameObject.SetActive(false);

        // Twin: your own meshes again, on your real bones, cut at orange
        var twin = new GameObject("Twin").transform; twin.SetParent(rig, false);
        var twinCopy = new GameObject("Copy").transform; twinCopy.SetParent(twin, false);
        // the twin's meshes take exit 1's copy names, so they pair with their wearer like every copy does
        var exit1 = PortalBuilder.CopyPairs(pB.Find("Copy"), wearer, root.transform);
        foreach (var w in wearer)
        {
            var go = new GameObject(exit1.TryGetValue(w, out var c1) ? c1.name : w.name); go.transform.SetParent(twinCopy, false);
            go.SetActive(w.gameObject.activeSelf);
            var s = go.AddComponent<SkinnedMeshRenderer>();
            EditorUtility.CopySerialized(w, s);
            s.sharedMesh = w.sharedMesh; s.bones = w.bones;
            s.enabled = w.enabled && PortalBuilder.ActiveUnder(w.transform.parent, root.transform);
            // slots the portal can't cut never hide on you, so on the twin they'd draw twice: blank them
            s.sharedMaterials = w.sharedMaterials.Select(m => PortalShaders.Named(m) != null ? m : PortalBuilder.Nothing()).ToArray();
            for (int i = 0; i < w.sharedMesh.blendShapeCount; i++) s.SetBlendShapeWeight(i, w.GetBlendShapeWeight(i));
            s.rootBone = frameB; s.probeAnchor = w.probeAnchor ? w.probeAnchor : hips;
        }
        twin.gameObject.SetActive(false);

        // sensor: something of yours past orange (+z, into it), inside the ring. Not local-only: every client switches the same.
        var ringB = pB.Find("Ring");
        // FullGate (rest on) is switched off while orange is being placed: in your hand the ring is next to your body
        var gate = new GameObject("FullGate").transform; gate.SetParent(ringB, false);
        var sense = new GameObject("FullSense").transform; sense.SetParent(gate, false);
        var recv = sense.gameObject.AddComponent<VRCContactReceiver>();
        recv.shapeType = ContactBase.ShapeType.Capsule; recv.radius = PortalBuilder.RingRadius * 0.75f; recv.height = 1.2f;
        recv.position = new Vector3(0, 0, 0.6f + 0.01f); recv.rotation = Quaternion.Euler(90, 0, 0);   // behind orange's plane (+z), like CloneSense
        recv.collisionTags.Add(Tag); recv.allowSelf = true; recv.allowOthers = false; recv.localOnly = false;
        recv.receiverType = ContactReceiver.ReceiverType.Constant; recv.parameter = Param;
        sense.gameObject.SetActive(false);

        // gate (VRCFury Full Controller): A = normal; B = your meshes + orange exits hidden, twin + Rev shown
        AnimationClip Gate(string name, float b) => PortalMenu.Clip(clipFolder, name, c =>
        {
            foreach (var t in new[] { twin, rev }) AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(P(t), typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1f / 60f, b));
            foreach (var w in wearer.Where(w => !PortalBuilder.EchoPuppet(w.transform, root.transform)))
                AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(P(w.transform), typeof(SkinnedMeshRenderer), "material." + PortalShaderPatch.HideProp), AnimationCurve.Constant(0, 1f / 60f, b));
        });
        var modeA = Gate("FullModeA", 0); var modeB = Gate("FullModeB", 1);
        var ctrlPath = $"{clipFolder}/FullPortal.controller";
        AssetDatabase.DeleteAsset(ctrlPath);
        var ctrl = AnimatorController.CreateAnimatorControllerAtPath(ctrlPath);
        ctrl.AddParameter(Param, AnimatorControllerParameterType.Float);
        var sm = ctrl.layers[0].stateMachine;
        var sA = sm.AddState("Blue (normal)"); sA.motion = modeA; sA.writeDefaultValues = false;
        var sB = sm.AddState("Orange (back way)"); sB.motion = modeB; sB.writeDefaultValues = false;
        sm.defaultState = sA;
        var t1 = sA.AddTransition(sB); t1.hasExitTime = false; t1.duration = 0; t1.AddCondition(AnimatorConditionMode.Greater, 0.5f, Param);
        var t2 = sB.AddTransition(sA); t2.hasExitTime = false; t2.duration = 0; t2.AddCondition(AnimatorConditionMode.Less, 0.5f, Param);
        EditorUtility.SetDirty(ctrl);
        // hosted on the avatar root's child "Portal" but the clip paths are from the avatar root: VRCFury resolves a path
        // that doesn't exist under the host from the avatar root
        var api = Type.GetType("com.vrcfury.api.FuryComponents, com.vrcfury.api") ?? throw new InvalidOperationException("VRCFury's public API wasn't found: update VRCFury");
        var fc = api.GetMethod("CreateFullController").Invoke(null, new object[] { rig.gameObject });
        fc.GetType().GetMethod("AddController").Invoke(fc, new object[] { ctrl, VRCAvatarDescriptor.AnimLayerType.FX });
        fc.GetType().GetMethod("AddGlobalParam").Invoke(fc, new object[] { Param });

        var placeB = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/PlaceB.anim");
        if (!placeB) Debug.LogWarning($"[Echo Portals] {clipFolder}/PlaceB.anim not found: placing orange may switch the way back on while orange is in your hand");
        else
        {
            AnimationUtility.SetEditorCurve(placeB, EditorCurveBinding.FloatCurve(P(gate), typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1f / 60f, 0));
            EditorUtility.SetDirty(placeB);
        }
        var arm = PortalMenu.Clip(clipFolder, "FullArm", c =>
            AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(P(sense), typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1f / 60f, 1)));
        if (!PortalMenu.HasToggle(rig.gameObject, $"{menu}/Full portaling"))
            PortalMenu.AddToggle(rig.gameObject, $"{menu}/Full portaling", arm, defaultOn: false, saved: true);

        var log = new List<string> { $"full portaling: twin of {wearer.Count} meshes cut at orange, Rev copy at blue, sensor at orange, toggle '{menu}/Full portaling'" };
        log.Add(PortalSize.Cover(root, clipFolder));
        log.Add(PortalGuides.LinkFace(root));
        log.Add(PortalSwaps.Apply(root, matFolder, swapFolder).Trim());
        AssetDatabase.SaveAssets();
        return string.Join("; ", log);
    }

    public static string Remove(GameObject root, string clipFolder, string matFolder, string swapFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName);
        if (!rig || !(rig.Find("Twin") || rig.Find("PortalA/Rev"))) return "no full portaling to remove";
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);
        var parts = new[] { rig.Find("Twin"), rig.Find("PortalA/Rev"), rig.Find("PortalB/InB"), rig.Find("PortalB/Ring/FullGate"), rig.Find("PortalB/Ring/FullSense") }.Where(t => t).ToList();
        var paths = parts.SelectMany(t => new[] { P(t), P(t) + "/" }).ToList();
        foreach (var t in parts) UnityEngine.Object.DestroyImmediate(t.gameObject);
        var ctrlPath = $"{clipFolder}/FullPortal.controller";
        var guid = AssetDatabase.AssetPathToGUID(ctrlPath);
        int fury = PortalMenu.RemoveFury(rig.gameObject, m => PortalMenu.FuryName(m) == $"{menu}/Full portaling"
            || (!string.IsNullOrEmpty(guid) && EditorJsonUtility.ToJson(m).Contains(guid)));
        foreach (var n in new[] { "FullPortal.controller", "FullModeA.anim", "FullModeB.anim", "FullArm.anim" }) AssetDatabase.DeleteAsset($"{clipFolder}/{n}");
        int curves = PortalMenu.DropCurves(clipFolder, paths);
        var swaps = PortalSwaps.Apply(root, matFolder, swapFolder).Trim();
        AssetDatabase.SaveAssets();
        return $"full portaling removed ({parts.Count} parts, {fury} VRCFury components, {curves} clip curves); {swaps}";
    }

    // body probes for the orange sensor: on your real bones, added to the build copy only (Remove never has to find them)
    public static readonly HumanBodyBones[] Probed =
    {
        HumanBodyBones.Head, HumanBodyBones.Hips, HumanBodyBones.Chest, HumanBodyBones.LeftHand, HumanBodyBones.RightHand,
        HumanBodyBones.LeftLowerArm, HumanBodyBones.RightLowerArm, HumanBodyBones.LeftFoot, HumanBodyBones.RightFoot,
        // tips: a reaching hand goes fingers first, so switch when the fingertips cross, not the wrist
        HumanBodyBones.LeftMiddleDistal, HumanBodyBones.RightMiddleDistal, HumanBodyBones.LeftToes, HumanBodyBones.RightToes,
    };
    static readonly HashSet<HumanBodyBones> Tips = new HashSet<HumanBodyBones> { HumanBodyBones.LeftMiddleDistal, HumanBodyBones.RightMiddleDistal, HumanBodyBones.LeftToes, HumanBodyBones.RightToes };
    public static int Contacts => Probed.Length + 1;   // probes + the orange sensor
    public static int ContactsFor(GameObject avatar)
    {
        var anim = avatar.GetComponent<Animator>();
        return anim && anim.isHuman ? Probed.Count(b => anim.GetBoneTransform(b)) + 1 : Contacts;
    }

    public static int AddProbes(GameObject avatar)
    {
        var anim = avatar.GetComponent<Animator>(); int n = 0;
        foreach (var b in Probed)
        {
            var t = anim.GetBoneTransform(b); if (!t) continue;
            var go = new GameObject("PortalBodyProbe"); go.transform.SetParent(t, false);
            var s = go.AddComponent<VRCContactSender>();
            s.shapeType = ContactBase.ShapeType.Sphere; s.radius = Tips.Contains(b) ? 0.03f : 0.06f; s.collisionTags.Add(Tag);
            n++;
        }
        return n;
    }
}

public sealed class PortalFullBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99780;   // before PortalSps (99790): its contact count includes these probes
    public bool OnPreprocessAvatar(GameObject avatar)
    {
        var rig = avatar.transform.Find(PortalBuilder.RigName);
        if (!PortalFull.Installed(rig)) return true;
        try { Debug.Log($"[Portal] full portaling: {PortalFull.AddProbes(avatar)} body probes for the orange sensor"); return true; }
        catch (Exception e) { PortalLog.Failed("full portaling", e); return false; }
    }
}
