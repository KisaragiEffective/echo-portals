using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

// Phase 4b: a clone with its OWN portal pair. Clone<i> is a live copy of you (does what you do) standing where you put it;
// it is cut like you, against its own blue ring CloneA<i>, and what goes through comes out of its own orange ring CloneB<i>.
//   rig/HipsRel             world-follows your hips (its pose relative to the rig = your hips relative to the avatar)
//   rig/Clone<i>            anchor: follows the avatar root 1 m to the side while placing, frozen in the world otherwise
//       Body/<hips>/...     copied bones (hips follow HipsRel in local space, the rest follow your bones)
//       Copy/<skins>        your portal materials, root bone = CloneA<i>'s frame (so the clone is cut at ITS blue ring)
//   rig/CloneA<i>           in-portal (cyan) on its own spot SpotCA<i> (right hand), InA follows the clone's hips
//   rig/CloneB<i>           out-portal (orange) on SpotCB<i> (left hand); Flip copy follows CloneA<i>/InA like exit 1 does InA
// Everything is built from the existing rig parts (PortalA / PortalB). One "Clone <i>" toggle (default off, saved) switches it
// all on; off = nothing of it runs. Cost: two more full body copies (~660 constraints after the bone trim).
public static class PortalClone
{
    public const int Max = 1;   // constraint budget: 2 body copies each

    public static string Remove(GameObject root, int index, string clipFolder, string matFolder, string swapFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName);
        if (!rig || !rig.Find("Clone" + index)) return $"no clone {index} to remove";
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);
        var parts = new[] { "Clone", "CloneA", "CloneB", "SpotCA", "SpotCB" }.Select(n => rig.Find(n + index)).Where(t => t).ToList();
        if (!rig.Cast<Transform>().Any(t => t.name.StartsWith("Clone") && t.name != "Clone" + index && System.Text.RegularExpressions.Regex.IsMatch(t.name, @"^Clone\d+$")) && rig.Find("HipsRel"))
            parts.Add(rig.Find("HipsRel"));
        var paths = parts.SelectMany(t => new[] { P(t), P(t) + "/" }).ToList();
        foreach (var t in parts) UnityEngine.Object.DestroyImmediate(t.gameObject);
        int fury = PortalMenu.RemoveFury(rig.gameObject, m => (PortalMenu.FuryName(m) ?? "").StartsWith($"{menu}/Clone {index}/", StringComparison.Ordinal));
        foreach (var n in new[] { $"Clone{index}", $"PlaceClone{index}", $"PlaceCA{index}", $"PlaceCB{index}" }) AssetDatabase.DeleteAsset($"{clipFolder}/{n}.anim");
        int curves = PortalMenu.DropCurves(clipFolder, paths);
        var swaps = PortalSwaps.Apply(root, matFolder, swapFolder).Trim();
        AssetDatabase.SaveAssets();
        return $"clone {index} removed ({parts.Count} parts, {fury} VRCFury components, {curves} clip curves); {swaps}";
    }

    public static string Add(GameObject root, int index, string clipFolder, string matFolder, string swapFolder, string menu = "Portal")
    {
        if (index < 1 || index > Max) throw new ArgumentOutOfRangeException(nameof(index), $"1..{Max} clones");
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        var name = "Clone" + index;
        if (rig.Find(name)) return $"{name} kept";
        var pA = rig.Find("PortalA"); var pB = rig.Find("PortalB");
        var sA = rig.Find("SpotA") ?? throw new InvalidOperationException("run PortalDirection first (spots)"); var sB = rig.Find("SpotB");
        var hips = root.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips);
        var vf = Type.GetType("VF.Model.VRCFury, VRCFury");
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);
        void Set(AnimationClip c, string path, Type type, string prop, float v) =>
            AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(path, type, prop), AnimationCurve.Constant(0, 1f / 60f, v));
        float Get(AnimationClip c, string path, Type type, string prop) => AnimationUtility.GetEditorCurve(c, EditorCurveBinding.FloatCurve(path, type, prop)).Evaluate(0);
        void Strip(Transform t, params string[] keep)
        {
            foreach (Transform ch in t.Cast<Transform>().ToArray()) if (!keep.Contains(ch.name)) UnityEngine.Object.DestroyImmediate(ch.gameObject);
            foreach (var c in t.GetComponentsInChildren<ContactBase>(true)) UnityEngine.Object.DestroyImmediate(c);
            foreach (var c in t.GetComponentsInChildren<Camera>(true)) UnityEngine.Object.DestroyImmediate(c.gameObject);
            if (vf != null) foreach (var c in t.GetComponentsInChildren(vf, true)) UnityEngine.Object.DestroyImmediate(c);
        }
        T Dup<T>(Transform src, string n) where T : class { var t = UnityEngine.Object.Instantiate(src.gameObject, rig).transform; t.name = n; return t as T; }
        void Follow(Transform t, Transform src, bool local)
        {
            if (!t.TryGetComponent<VRCParentConstraint>(out var c)) c = t.gameObject.AddComponent<VRCParentConstraint>();   // never ?? on Unity objects
            c.Sources.Clear(); c.Sources.Add(new VRCConstraintSource(src, 1f, Vector3.zero, Vector3.zero));
            c.SolveInLocalSpace = local; c.GlobalWeight = 1; c.Locked = true; c.IsActive = true; c.FreezeToWorld = false; c.RebakeOffsetsWhenUnfrozen = false;
            EditorUtility.SetDirty(c);
        }

        // your hips relative to the avatar
        var hipsRel = rig.Find("HipsRel");
        if (!hipsRel) { hipsRel = new GameObject("HipsRel").transform; hipsRel.SetParent(rig, false); Follow(hipsRel, hips, false); }

        // spots for the clone's two portals (same hand placement as A / B), next to the clone's start spot
        var side = root.transform.right * 1.0f;
        var spotA = Dup<Transform>(sA, "SpotCA" + index); spotA.position = sA.position + side; Strip(spotA);
        var spotB = Dup<Transform>(sB, "SpotCB" + index); spotB.position = sB.position + side * 2.5f; Strip(spotB);

        // in-portal: PortalA's ring + frame + InA; InA follows the CLONE's hips
        var cA = Dup<Transform>(pA, "CloneA" + index);
        Strip(cA, "Ring", "Size", "FrameA", "InA");
        foreach (Transform ch in cA.Find("Ring").Cast<Transform>().ToArray()) if (ch.name != "Arrow") UnityEngine.Object.DestroyImmediate(ch.gameObject);
        Follow(cA, spotA, false);
        var frameA = PortalBuilder.Frame(cA);
        // the clone is cut at its own blue ring all the time: its frame never rides your head (PortalMenu.Follow)
        foreach (var f in frameA.GetComponents<VRCConstraintBase>()) UnityEngine.Object.DestroyImmediate(f);

        // out-portal: like an extra exit, following the clone's in-portal
        var cB = Dup<Transform>(pB, "CloneB" + index);
        Strip(cB, "Ring", "Size", "FrameB", "Flip", "Copy");
        foreach (Transform ch in cB.Find("Ring").Cast<Transform>().ToArray()) if (ch.name != "Arrow") UnityEngine.Object.DestroyImmediate(ch.gameObject);
        foreach (Transform ch in cB.Find("Flip").Cast<Transform>().ToArray()) if (ch.name != hips.name) UnityEngine.Object.DestroyImmediate(ch.gameObject);
        Follow(cB, spotB, false);
        Follow(cB.Find("Flip/" + hips.name), cA.Find("InA"), true);

        // clone body: PortalB's Flip + Copy (bones and skins instantiated together, so skins keep their own bones)
        var clone = Dup<Transform>(pB, name);
        Strip(clone, "Flip", "Copy");
        var body = clone.Find("Flip"); body.name = "Body"; body.localRotation = Quaternion.identity; body.localPosition = Vector3.zero;
        foreach (Transform ch in body.Cast<Transform>().ToArray()) if (ch.name != hips.name) UnityEngine.Object.DestroyImmediate(ch.gameObject);
        Follow(body.Find(hips.name), hipsRel, true);
        Follow(cA.Find("InA"), body.Find(hips.name), false);   // the clone's in-portal reads the CLONE's hips
        var anchor = clone.GetComponent<VRCParentConstraint>();
        anchor.Sources.Clear();
        anchor.Sources.Add(new VRCConstraintSource(root.transform, 1f, new Vector3(1.0f, 0, 0), Vector3.zero));   // 1 m to your right
        anchor.SolveInLocalSpace = false; anchor.FreezeToWorld = true; anchor.IsActive = true; anchor.Locked = true;
        EditorUtility.SetDirty(anchor);
        clone.SetPositionAndRotation(root.transform.position + side, root.transform.rotation);
        var wearer = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();
        // the clone's copies keep exit 1's names: paired like every copy ("Back (Hair B)" next to "Back")
        var cloneOf = PortalBuilder.CopyPairs(clone.Find("Copy"), wearer, root.transform).ToDictionary(kv => kv.Value, kv => kv.Key);
        int skins = 0;
        foreach (var s in clone.Find("Copy").GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (!cloneOf.TryGetValue(s, out var w)) continue;
            // cut like you, at the clone's own blue ring; slots the portal can't cut (custom eye / lash stencil passes) are
            // blanked like on every other copy, or they'd stay floating when the clone's head goes through its blue ring
            s.sharedMaterials = w.sharedMaterials.Select(m => PortalShaders.Named(m) != null ? m : PortalBuilder.Nothing()).ToArray();
            s.rootBone = frameA;
            s.probeAnchor = body.Find(hips.name);
            EditorUtility.SetDirty(s); skins++;
        }

        // shown only while "Clone <i>" is on: the four objects rest inactive, their insides rest ON with frames in place
        foreach (var t in new[] { body, clone.Find("Copy"), cA.Find("Ring"), cB.Find("Ring"), cB.Find("Flip"), cB.Find("Copy") }) t.gameObject.SetActive(true);
        // whole local pose: the blue frame it was copied from may have been moved and turned by its head follow (VRChat
        // constraints run in edit mode), and a turned frame would cut beside the clone's ring
        foreach (var f in new[] { PortalBuilder.Frame(cA), PortalBuilder.Frame(cB) }) f.SetLocalPositionAndRotation(new Vector3(0, 0, -PortalBuilder.D), Quaternion.identity);
        foreach (var t in new[] { clone, cA, cB }) t.gameObject.SetActive(false);
        var show = PortalMenu.Clip(clipFolder, "Clone" + index, c => { foreach (var t in new[] { clone, cA, cB }) Set(c, P(t), typeof(GameObject), "m_IsActive", 1); });

        // placement: the clone follows you (1 m to your right) while placing; its portals by hand like A / B
        var placeC = PortalMenu.Clip(clipFolder, $"PlaceClone{index}", c => Set(c, P(clone), typeof(VRCParentConstraint), "FreezeToWorld", 0));
        var placeCA = PortalMenu.Clip(clipFolder, $"PlaceCA{index}", c => Set(c, P(spotA), typeof(VRCParentConstraint), "FreezeToWorld", 0));
        var placeCB = PortalMenu.Clip(clipFolder, $"PlaceCB{index}", c => Set(c, P(spotB), typeof(VRCParentConstraint), "FreezeToWorld", 0));
        var sub = $"{menu}/Clone {index}";
        PortalMenu.AddToggle(rig.gameObject, $"{sub}/Clone on", show, saved: true);
        PortalMenu.AddToggle(rig.gameObject, $"{sub}/Place clone (beside you)", placeC);
        PortalMenu.AddToggle(spotA.gameObject, $"{sub}/Place its blue (right hand)", placeCA);
        PortalMenu.AddToggle(spotB.gameObject, $"{sub}/Place its orange (left hand)", placeCB);

        // Reach / Upright move its spots like A's / B's; Arrows shows its arrows; Size scales its rings
        AnimationClip Load(string n) => AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/{n}.anim");
        foreach (var clip in new[] { Load("Reach"), Load("Upright") }.Where(c => c))
        {
            foreach (var (from, to) in new[] { (sA, spotA), (sB, spotB) })
                foreach (var b in AnimationUtility.GetCurveBindings(clip).Where(b => b.path == P(from)).ToArray())
                    Set(clip, P(to), b.type, b.propertyName, Get(clip, b.path, b.type, b.propertyName));
            EditorUtility.SetDirty(clip);
        }
        var arrows = Load("Arrows");
        if (arrows)
        {
            foreach (var a in new[] { cA.Find("Ring/Arrow"), cB.Find("Ring/Arrow") }.Where(a => a)) { Set(arrows, P(a), typeof(GameObject), "m_IsActive", 1); a.gameObject.SetActive(false); }
            EditorUtility.SetDirty(arrows);
        }
        var log = new List<string> { $"{name}: {skins} clone skins on your portal materials, its portals CloneA{index} / CloneB{index}, menu '{sub}'" };
        log.Add(PortalSize.Cover(root, clipFolder));
        log.Add(PortalGuides.LinkFace(root));
        log.Add(PortalSwaps.Apply(root, matFolder, swapFolder).Trim());
        AssetDatabase.SaveAssets();
        return string.Join("; ", log);
    }
}
