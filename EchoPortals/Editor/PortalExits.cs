using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

// Phase 4a "one in, several out": extra orange exits PortalB2, PortalB3, ... Each is a full clone of PortalB's body copy
// (FrameB, Flip with the copied bones, Copy with the copy renderers, Ring) under its own placement spot SpotB<i>, so whatever
// goes into blue comes out of EVERY orange ring. Child names stay identical (FrameB / Flip / Copy), so everything that finds
// copies by root-bone name (shader patch, bounds, check) covers them; the copy materials are shared (the cut is local to
// each renderer's root bone). Exit 1 alone keeps the extras: Swap direction, Clone view, the window and SPS (cost caps).
public static class PortalExits
{
    public const int Max = 4;   // every exit is a full body copy: skins, slots, one constraint per copied bone
    // shared budget with the clone (2 copies): ~330 constraints per copy on a full-body avatar, VRChat allows 2,000
    public const int MaxCopies = 5;
    public static int BodyCopies(Transform rig) => All(rig).Count + 2 * rig.Cast<Transform>().Count(t => Regex.IsMatch(t.name, @"^Clone\d+$")) + (rig.Find("PortalA/Rev") ? 1 : 0);

    // PortalB first, then PortalB2, PortalB3, ...
    public static List<Transform> All(Transform rig) => rig.Cast<Transform>()
        .Where(t => t.name == "PortalB" || Regex.IsMatch(t.name, @"^PortalB\d+$"))
        .OrderBy(t => t.name.Length).ThenBy(t => t.name, StringComparer.Ordinal).ToList();

    // phase 4b clones: Clone<i> (a live copy of you with its own in-portal CloneA<i>) and its exit CloneB<i>
    public static List<Transform> Clones(Transform rig) => rig.Cast<Transform>().Where(t => Regex.IsMatch(t.name, @"^Clone(B)?\d+$"))
        .OrderBy(t => t.name, StringComparer.Ordinal).ToList();

    // every copy-renderer container: exits first (exit 1 = [0]), then clone bodies and clone exits
    // full portaling: the orange-cut twin of you (rig/Twin) and the reverse copy at blue (PortalA/Rev)
    public static List<Transform> FullParts(Transform rig) => new[] { rig.Find("Twin"), rig.Find("PortalA/Rev") }.Where(t => t).ToList();
    public static List<Transform> Copies(Transform rig) => All(rig).Concat(Clones(rig)).Concat(FullParts(rig)).Select(e => e.Find("Copy")).Where(c => c).ToList();

    static readonly HashSet<string> Keep = new HashSet<string> { "Ring", "FrameB", "Size", "Flip", "Copy" };

    // total = how many orange exits in all (1 = just PortalB). Idempotent: existing exits are kept.
    public static string Add(GameObject root, int total, string clipFolder, string matFolder, string swapFolder, string menu = "Portal")
    {
        if (total < 1 || total > Max) throw new ArgumentOutOfRangeException(nameof(total), $"1..{Max} exits");
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        var pB = rig.Find("PortalB"); var sB = rig.Find("SpotB") ?? throw new InvalidOperationException("run PortalDirection first (spots)");
        var hips = root.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Hips);
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);
        AnimationClip Load(string name) => AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/{name}.anim") ?? throw new InvalidOperationException($"clip {clipFolder}/{name}.anim not found");
        var portalOn = Load("PortalOn"); var reach = Load("Reach"); var upright = Load("Upright");
        var arrows = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/Arrows.anim");   // older installs have no Arrows toggle
        void Set(AnimationClip c, string path, Type type, string prop, float v) =>
            AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(path, type, prop), AnimationCurve.Constant(0, 1f / 60f, v));
        float Get(AnimationClip c, string path, Type type, string prop) => AnimationUtility.GetEditorCurve(c, EditorCurveBinding.FloatCurve(path, type, prop)).Evaluate(0);

        var log = new List<string>();
        for (int i = 2; i <= total; i++)
        {
            var name = "PortalB" + i;
            if (rig.Find(name)) { log.Add($"{name} kept"); continue; }

            // placement spot: same hand constraint as SpotB, frozen in the world at rest, first spot further left
            var spot = UnityEngine.Object.Instantiate(sB.gameObject, rig).transform;
            spot.name = "SpotB" + i;
            spot.position = sB.position - root.transform.right * 0.9f * (i - 1);
            spot.rotation = sB.rotation;
            StripVrcFury(spot);

            var e = UnityEngine.Object.Instantiate(pB.gameObject, rig).transform;
            e.name = name;
            e.SetSiblingIndex(pB.GetSiblingIndex() + i - 1);
            e.SetPositionAndRotation(spot.position, spot.rotation);
            // keep only the body copy: exit 1's extras (window / clone view cameras, SPS, contacts) stay on exit 1
            foreach (Transform ch in e.Cast<Transform>().ToArray()) if (!Keep.Contains(ch.name)) UnityEngine.Object.DestroyImmediate(ch.gameObject);
            foreach (Transform ch in e.Find("Ring").Cast<Transform>().ToArray()) if (ch.name != "Arrow") UnityEngine.Object.DestroyImmediate(ch.gameObject);   // window quad
            var flip = e.Find("Flip");
            foreach (Transform ch in flip.Cast<Transform>().ToArray()) if (ch.name != hips.name) UnityEngine.Object.DestroyImmediate(ch.gameObject);
            foreach (var c in e.GetComponentsInChildren<ContactBase>(true)) UnityEngine.Object.DestroyImmediate(c);
            foreach (var c in e.GetComponentsInChildren<Camera>(true)) UnityEngine.Object.DestroyImmediate(c.gameObject);
            StripVrcFury(e);
            // follows its own spot only (Swap direction is an A <-> exit 1 trade)
            var follow = e.GetComponent<VRCParentConstraint>();
            follow.Sources.Clear();
            follow.Sources.Add(new VRCConstraintSource(spot, 1f, Vector3.zero, Vector3.zero));
            EditorUtility.SetDirty(follow);

            // Portal On shows it, Reach / Upright move its spot like SpotB's, Arrows shows its arrow
            foreach (var t in new[] { e.Find("Flip"), e.Find("Copy"), e.Find("Ring") }) Set(portalOn, P(t), typeof(GameObject), "m_IsActive", 1);
            Set(portalOn, P(PortalBuilder.Frame(e)), typeof(Transform), "m_LocalPosition.z", -PortalBuilder.D);
            foreach (var b in AnimationUtility.GetCurveBindings(reach).Where(b => b.path == P(sB)).ToArray())
                Set(reach, P(spot), b.type, b.propertyName, Get(reach, b.path, b.type, b.propertyName));
            foreach (var b in AnimationUtility.GetCurveBindings(upright).Where(b => b.path == P(sB)).ToArray())
                Set(upright, P(spot), b.type, b.propertyName, Get(upright, b.path, b.type, b.propertyName));
            var arrow = e.Find("Ring/Arrow");
            if (arrow && arrows) { Set(arrows, P(arrow), typeof(GameObject), "m_IsActive", 1); arrow.gameObject.SetActive(false); }

            var place = PortalMenu.Clip(clipFolder, "PlaceB" + i, c => Set(c, P(spot), typeof(VRCParentConstraint), "FreezeToWorld", 0));
            PortalMenu.AddToggle(spot.gameObject, $"{menu}/Place B{i} (left hand)", place);
            int bones = flip.GetComponentsInChildren<Transform>(true).Length - 1;
            log.Add($"{name}: {e.Find("Copy").GetComponentsInChildren<SkinnedMeshRenderer>(true).Length} copy skins, {bones} copied bones, toggle '{menu}/Place B{i} (left hand)'");
        }
        foreach (var c in new[] { portalOn, reach, upright, arrows }) if (c) EditorUtility.SetDirty(c);
        log.Add(Toggles(root, clipFolder, menu));
        log.Add(PortalSize.Cover(root, clipFolder));
        log.Add(PortalGuides.LinkFace(root));
        log.Add(PortalSwaps.Apply(root, matFolder, swapFolder).Trim());   // menu material swaps drive the new copies too
        AssetDatabase.SaveAssets();
        return "exits: " + string.Join("; ", log);
    }

    // each extra exit: "Exit <i>" toggle (default off, saved) switches the whole exit on; off = hidden and nothing of it runs.
    // Toggles live on always-active objects (spot / rig): VRCFury components on an inactive object are not reliable.
    public static string Toggles(GameObject root, string clipFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName);
        var done = new List<string>();
        foreach (var e in All(rig).Skip(1))
        {
            int i = int.Parse(e.name.Substring("PortalB".Length));
            var spot = rig.Find("SpotB" + i);
            // older 4a installs hosted "Place B<i>" on the exit itself: move it to the spot
            var vf = Type.GetType("VF.Model.VRCFury, VRCFury");
            foreach (var c in e.GetComponents(vf)) UnityEngine.Object.DestroyImmediate(c);
            var place = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/PlaceB{i}.anim");
            if (place && !PortalMenu.HasToggle(spot.gameObject, $"{menu}/Place B{i} (left hand)")) PortalMenu.AddToggle(spot.gameObject, $"{menu}/Place B{i} (left hand)", place);
            var show = PortalMenu.Clip(clipFolder, "Exit" + i, c => AnimationUtility.SetEditorCurve(c,
                EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(e, root.transform), typeof(GameObject), "m_IsActive"), AnimationCurve.Constant(0, 1f / 60f, 1)));
            e.gameObject.SetActive(false);
            if (!PortalMenu.HasToggle(rig.gameObject, $"{menu}/Exit {i}")) PortalMenu.AddToggle(rig.gameObject, $"{menu}/Exit {i}", show, defaultOn: false, saved: true);
            done.Add($"Exit {i}");
        }
        return done.Count == 0 ? "no extra exits" : "toggles (default off, saved): " + string.Join(", ", done);
    }

    // back down to `keep` orange exits (1 = just PortalB): deletes PortalB<i> / SpotB<i> above it, their curves in the rig
    // clips and their "Exit <i>" toggles. The PlaceB<i> / Exit<i> clip files stay (reused if the exit is added again).
    public static string RemoveExtra(GameObject root, int keep, string clipFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("no portal rig");
        var gone = All(rig).Skip(Math.Max(1, keep)).ToList();
        if (gone.Count == 0) return "no extra exits to remove";
        var names = gone.Select(g => g.name).ToList();
        var paths = new List<string>();
        foreach (var e in gone)
        {
            int i = int.Parse(e.name.Substring("PortalB".Length));
            paths.Add(AnimationUtility.CalculateTransformPath(e, root.transform) + "/");
            var spot = rig.Find("SpotB" + i);
            if (spot) { paths.Add(AnimationUtility.CalculateTransformPath(spot, root.transform)); UnityEngine.Object.DestroyImmediate(spot.gameObject); }
            paths.Add(AnimationUtility.CalculateTransformPath(e, root.transform));
            var vf = Type.GetType("VF.Model.VRCFury, VRCFury");
            foreach (var c in rig.GetComponents(vf))
            {
                var content = c.GetType().GetField("content")?.GetValue(c);
                if (content?.GetType().GetField("name")?.GetValue(content) as string == $"{menu}/Exit {i}") UnityEngine.Object.DestroyImmediate(c);
            }
            UnityEngine.Object.DestroyImmediate(e.gameObject);
        }
        bool Gone(string p) => paths.Any(x => x.EndsWith("/") ? p.StartsWith(x, StringComparison.Ordinal) : p == x);
        int curves = 0;
        foreach (var n in new[] { "PortalOn", "Reach", "Upright", "Arrows", "Size" })
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/{n}.anim");
            if (!clip) continue;
            foreach (var b in AnimationUtility.GetCurveBindings(clip).Where(b => Gone(b.path)).ToArray()) { AnimationUtility.SetEditorCurve(clip, b, null); curves++; }
            EditorUtility.SetDirty(clip);
        }
        AssetDatabase.SaveAssets();
        return $"removed {string.Join(", ", names)} ({curves} rig clip curves)";
    }

    static void StripVrcFury(Transform t)
    {
        var vf = Type.GetType("VF.Model.VRCFury, VRCFury");
        if (vf == null) return;
        foreach (var c in t.GetComponentsInChildren(vf, true)) UnityEngine.Object.DestroyImmediate(c);
    }
}
