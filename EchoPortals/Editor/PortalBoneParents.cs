using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// The copy's bones mirror your skeleton as it was at install: each copied bone follows its wearer bone with a LOCAL-space
// parent constraint, so it is only right while its parent is the copy of its wearer bone's parent. Build tools can change
// your skeleton before Echo's steps run. Marshmallow PB (NDMF, Resolving phase) puts a generated, physics-driven bone with
// the SAME name between the chest and each breast bone and moves the breast bone's children up to it. The copy then read a
// pose relative to the new bone but applied it under the copied chest, so the copy's breasts sat inside its chest, and the
// bone trim (99870) baked that wrong pose because the breast bone itself no longer moves relative to its new parent.
// At build, after every other tool and before Echo's own steps (99770), each copied bone whose wearer bone now has another
// parent is moved under the copy of that parent. Wearer bones in between that have no copy get one, with the same local-space
// parent constraint (the bone trim at 99870 removes it again where the bone can't move, and adds a scale constraint where it
// is scaled). Wearer bones whose new parent chain leaves the hips are left as they were. A bone that is still below its copied
// parent's bone, with only still, zero-offset wrappers in between (Modular Avatar / VRCFury armature links make those), keeps
// its copy as installed: the copy already lands in the same place. On an avatar whose skeleton no build tool really changed,
// this step changes nothing.
public static class PortalBoneParents
{
    internal static Dictionary<Transform, Transform> Copies(Transform root, Transform rig, Transform hips, Transform hipsCopy)
    {
        // wearer bone -> its copy in this skeleton: a bone under the copied hips with a local-space parent constraint whose one
        // source is a wearer transform. No name check: Modular Avatar's Merge Armature renames merged outfit bones
        // ("Skirt_Root$<guid>"), and those copies must still be found (the hips copy follows a rig object; the rig's cameras
        // sit beside the copied hips, not under them)
        var copyOf = new Dictionary<Transform, Transform> { [hips] = hipsCopy };
        foreach (var c in hipsCopy.GetComponentsInChildren<VRCParentConstraint>(true))
        {
            if (c.transform == hipsCopy || !c.SolveInLocalSpace || c.Sources.Count != 1) continue;
            var src = c.Sources[0].SourceTransform;
            if (!src || src.IsChildOf(rig) || !src.IsChildOf(root)) continue;
            if (!copyOf.ContainsKey(src)) copyOf[src] = c.transform;
        }
        return copyOf;
    }

    internal static Transform Ensure(Transform bone, Transform hips, Dictionary<Transform, Transform> copyOf, Action<Transform, Transform> created, Action<Transform> track = null)
    {
        // The map starts at the hips for body bones, or the avatar root for parts outside the hips.
        Transform Make(Transform w)
        {
            if (!w) return null;
            if (copyOf.TryGetValue(w, out var have) && have) return have;
            if (!w.IsChildOf(hips)) return null;
            var parent = Make(w.parent);
            if (!parent) return null;
            var c = new GameObject(w.name).transform;
            track?.Invoke(c);
            c.SetParent(parent, false);
            c.localPosition = w.localPosition; c.localRotation = w.localRotation; c.localScale = w.localScale;
            Follow(c, w, true);
            created(w, c);
            return copyOf[w] = c;
        }
        return Make(bone);
    }

    internal static void Follow(Transform c, Transform w, bool local)
    {
        var k = c.gameObject.AddComponent<VRCParentConstraint>();
        k.Sources.Add(new VRCConstraintSource(w, 1f, Vector3.zero, Vector3.zero));
        k.SolveInLocalSpace = local; k.GlobalWeight = 1; k.Locked = true; k.RebakeOffsetsWhenUnfrozen = false; k.FreezeToWorld = false; k.IsActive = true;
    }

    public static string Apply(GameObject avatar)
    {
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return null;
        var anim = avatar.GetComponent<Animator>();
        var hips = anim && anim.isHuman ? anim.GetBoneTransform(HumanBodyBones.Hips) : null;
        if (!hips) return "[Portal] bone parents: no humanoid hips, skipped";

        // every copied skeleton, as the bone trim finds them: exits' Flip, clone exits' Flip, clone bodies' Body, Twin / Rev
        var skeletons = PortalExits.All(rig).Concat(PortalExits.Clones(rig)).Concat(PortalExits.FullParts(rig))
            .SelectMany(e => new[] { e.Find("Flip"), e.Find("Body") }).Where(f => f).ToList();
        int moved = 0, made = 0, outside = 0, rebound = 0, meshes = 0;
        List<SkinnedMeshRenderer> bodies = null;
        HashSet<Transform> moving = null;
        var inserted = new SortedSet<string>(StringComparer.Ordinal);
        // The copied hips follow yours in position and rotation only. If a parent of yours has a scale (an armature exported at
        // 100, or one you resized), the copy needs it too, or the whole copy comes out in another size.
        var hipsScale = (root.worldToLocalMatrix * hips.localToWorldMatrix).lossyScale;
        int resized = 0;
        foreach (var skeleton in skeletons)
        {
            var hipsCopy = skeleton.Find(hips.name);
            if (!hipsCopy) continue;
            if ((hipsCopy.localScale - hipsScale).magnitude > 1e-4f * hipsScale.magnitude) { hipsCopy.localScale = hipsScale; resized++; }
            var copyOf = Copies(root, rig, hips, hipsCopy);
            Transform GetCopy(Transform w) => Ensure(w, hips, copyOf, (src, _) => { made++; inserted.Add(src.name); });
            var sourceOf = copyOf.ToDictionary(kv => kv.Value, kv => kv.Key);
            // parents first, so a bone that moved above one of its old ancestors is settled before that ancestor
            foreach (var w in copyOf.Keys.Where(w => w != hips).OrderBy(Depth).ToList())
            {
                var c = copyOf[w];
                // still under its copied parent's bone, with only still, zero-offset transforms in between (Modular Avatar /
                // VRCFury armature links leave such wrappers): the copy already ends up in the same place, so it stays as installed
                if (c.parent && sourceOf.TryGetValue(c.parent, out var was) && w.parent && (w.parent == was || (w.parent.IsChildOf(was) && StillBetween(w.parent, was, moving ??= Moving(avatar, rig))))) continue;
                var want = GetCopy(w.parent);
                if (!want) { outside++; continue; }
                if (c.parent == want || want == c || want.IsChildOf(c)) continue;
                c.SetParent(want, false);
                c.localPosition = w.localPosition; c.localRotation = w.localRotation; c.localScale = w.localScale;
                moved++;
            }

            // copy-skin bones the installer couldn't anchor (left on the portal: before 0.2.6-beta.2, the bones of a Modular
            // Avatar Merge Armature outfit with a prefix or suffix). Now that the build tools have merged them, each such bone
            // becomes the copy of the wearer bone at the same index of the same mesh: the bone that vertex group follows. Only
            // skins with such a bone change; every other copy (and every anchored bone) stays exactly as installed. If the
            // merge gave the wearer a new mesh with other bind poses (Modular Avatar refits a moved outfit bone that way),
            // the repaired copy takes that mesh too.
            var copies = skeleton.parent ? skeleton.parent.Find("Copy") : null;
            if (!copies) continue;
            foreach (var kv in PortalBuilder.CopyPairs(copies, bodies ??= Bodies(root, rig), root))
            {
                SkinnedMeshRenderer w = kv.Key, c = kv.Value;
                var wb = w.bones; var cb = c.bones;
                if (!cb.Contains(skeleton)) continue;
                var wm = w.sharedMesh; var cm = c.sharedMesh;
                if (!wm || !cm) continue;
                bool sameMesh = wm == cm;
                // a build tool's new mesh for the wearer (Modular Avatar / NDMF keep it in their generated assets): same vertices,
                // same bone slots, and every vertex on the same slots (a tool that reorders the bones keeps all the counts)
                bool refit = !sameMesh && Refit(wm, cm);
                if (wb.Length != cb.Length || !sameMesh && !refit) continue;   // WarnLoose checks what still matters after the last repair
                int n = 0;
                for (int i = 0; i < wb.Length; i++)
                {
                    if (cb[i] != skeleton) continue;
                    var b = wb[i];
                    if (!b || !b.IsChildOf(hips) || b.IsChildOf(rig)) continue;
                    var want = GetCopy(b);
                    if (!want) continue;
                    cb[i] = want; n++;
                }
                if (n == 0) continue;
                c.bones = cb; rebound += n;
                if (refit && !BindposesEqual(wm, cm)) { c.sharedMesh = wm; meshes++; }
            }
        }
        if (resized > 0) Debug.Log($"[Portal] bone parents: your armature is scaled, {resized} copied skeleton(s) set to its size ({hipsScale.x:0.####})");
        int repaired = RepairSkins(root, rig, hips);
        if (repaired > 0) Debug.Log($"[Portal] bone parents: {repaired} copies matched to cut meshes or Scale Adjuster bones");
        if (moved == 0 && made == 0 && rebound == 0 && meshes == 0) return null;
        if (moved == 0 && made == 0)
            return $"[Portal] bone parents: copy skins put on their wearers' bones: {rebound} bones" + (meshes > 0 ? $", {meshes} refitted meshes taken over" : "");
        return $"[Portal] bone parents: a build tool changed your skeleton; {moved} copied bones moved to their bones' new parents, {made} bones in between copied ({string.Join(", ", inserted)})" +
            (rebound > 0 || meshes > 0 ? $"; copy skins put on their wearers' bones: {rebound} bones" + (meshes > 0 ? $", {meshes} refitted meshes taken over" : "") : "") +
            (outside > 0 ? $"; {outside} copied bones kept (their bones' parents are outside the hips)" : "");
    }

    static bool ScaleProxy(Transform t) => t && t.name == "ScaleProxy" && t.localPosition == Vector3.zero
        && t.localRotation == Quaternion.identity && t.localScale != Vector3.one;

    // MA's cutter keeps the vertices and triangles it didn't remove in order. Match influences by their
    // transforms, not the slot numbers or bind poses (Merge Armature can refit them).
    static void ProveCut(SkinnedMeshRenderer w, SkinnedMeshRenderer c, Transform[] wb, Transform[] followed)
    {
        var (original, bones, before, slots) = PortalRootBones.Original(w);
        var wm = w.sharedMesh; var cm = c.sharedMesh;
        if (!original) throw new Exception("missing original mesh");
        if (Application.isPlaying && (!original.isReadable || before && !before.isReadable)) throw new Exception("unreadable original mesh");
        if (wm.vertexCount == 0 || original.vertexCount != cm.vertexCount || original.subMeshCount != cm.subMeshCount || wm.subMeshCount != cm.subMeshCount
            || c.sharedMaterials.Length != slots || w.sharedMaterials.Length != slots || bones.Length != followed.Length || original.bindposes.Length != bones.Length
            || wb.Length > bones.Length || cm.bindposeCount != bones.Length
            || cm != original && !SameWeights(cm, original)) throw new Exception("changed copy or slots");
        var src = original.vertices; var dst = wm.vertices;
        List<Vector4> UV(Mesh m) { var uv0 = new List<Vector4>(); m.GetUVs(0, uv0); return uv0; }
        var uv = UV(original); var cut = UV(wm);
        if (uv.Count != src.Length || cut.Count != dst.Length || cm != original && !UV(cm).SequenceEqual(uv)) throw new Exception("missing or changed UVs");
        // VRCFury can bake away a resting shape. Require the pre-bake position and the same baked position on the copy.
        bool baked = before && before.vertexCount == dst.Length && before.blendShapeCount > wm.blendShapeCount;
        var rest = baked ? before.vertices : dst;
        var copy = cm == original ? src : cm.vertices;
        bool copyBaked = cm.blendShapeCount < original.blendShapeCount;
        // both sides of a hair card share position, UV and weights
        var facing = original.normals; var turned = wm.normals;
        bool normals = !baked && facing.Length == src.Length && turned.Length == dst.Length;
        var a = original.GetBonesPerVertex(); var b = wm.GetBonesPerVertex();
        var x = original.GetAllBoneWeights(); var y = wm.GetAllBoneWeights();
        var map = new int[dst.Length];
        var used = new bool[256];
        bool Match(int i, int j, int from, int to)
        {
            if (!uv[i].Equals(cut[j]) || src[i] != rest[j] || a[i] != b[j] || a[i] == 0 || normals && facing[i] != turned[j]) return false;
            if (copy[i] != dst[j] && (src[i] != dst[j] || !copyBaked)) return false;
            Array.Clear(used, 0, a[i]);
            for (int k = from; k < from + a[i]; k++)
            {
                var weight = x[k];
                // MA may have destroyed the merged outfit bone. Its installed copy follows the merge target.
                var t = bones[weight.boneIndex];
                if (!t && !ReferenceEquals(t, null)) t = followed[weight.boneIndex];
                int n = 0;
                for (; n < b[j]; n++)
                {
                    var other = y[to + n];
                    var bone = wb[other.boneIndex];
                    if (!used[n] && (bone == t || ScaleProxy(bone) && bone.parent == t) && Mathf.Abs(weight.weight - other.weight) <= 1e-4f) break;
                }
                if (n == b[j]) return false;
                used[n] = true;
            }
            return true;
        }
        for (int i = 0, j = 0, from = 0, to = 0; j < dst.Length; j++)
        {
            while (i < src.Length && !Match(i, j, from, to)) from += a[i++];
            if (i == src.Length) throw new Exception("vertices or bone weights changed");
            map[j] = i; from += a[i++]; to += b[j];
        }
        for (int s = 0; s < wm.subMeshCount; s++)
        {
            if (wm.GetTopology(s) != MeshTopology.Triangles || original.GetTopology(s) != MeshTopology.Triangles || cm.GetTopology(s) != MeshTopology.Triangles)
                throw new Exception("not triangles");
            var was = original.GetTriangles(s); var now = wm.GetTriangles(s);
            if (cm != original && !cm.GetTriangles(s).SequenceEqual(was)) throw new Exception("copy triangles changed");
            // MA leaves one 0,0,0 triangle in an emptied material slot.
            int end = now.Length == 3 && now.All(v => v == 0) ? 0 : now.Length;
            int p = 0;
            for (int k = 0; k < was.Length; k += 3)
            {
                int u = was[k], v = was[k + 1], z = was[k + 2];
                if (p < end && map[now[p]] == u && map[now[p + 1]] == v && map[now[p + 2]] == z) p += 3;
            }
            if (p != end) throw new Exception("triangles changed slots or order");
        }
    }

    static readonly Dictionary<SkinnedMeshRenderer, string> refused = new();
    static bool MenuCut(Transform[] bones) => bones.Any(b => b && b.name.StartsWith("NaNimatedBone for ", StringComparison.Ordinal));

    // Run after the usual repairs. A cut mesh is only taken over on a copy that already hangs on bones it doesn't have: a copy
    // that works stays as it is (it may show what the wearer cut away). Each copy gets its own transaction, including all intermediate bones.
    static int RepairSkins(Transform root, Transform rig, Transform hips)
    {
        refused.Clear();
        var pairs = PortalRootBones.RecordedCopies(root);
        if (pairs == null) return 0;
        int repaired = 0;
        Transform[] bakes = null;
        var taken = new HashSet<SkinnedMeshRenderer>();   // full portaling's twin hangs on your own bones: it takes the cut mesh when an exit's copy did
        foreach (var container in PortalExits.Copies(rig))
        {
            var exit = container.parent;
            bool twin = exit.name == "Twin";
            var skeleton = exit.Find("Flip") ?? exit.Find("Body");
            var h = skeleton ? skeleton.Find(hips.name) : null;
            Dictionary<Transform, Transform> copies = null;
            foreach (var pair in pairs)
            {
                var w = pair.Key;
                if (!w || !w.sharedMesh || !w.transform.IsChildOf(root) || w.transform.IsChildOf(rig) || PortalRigid.Wearer(w)) continue;
                var c = pair.Value.FirstOrDefault(r => r && r.transform.IsChildOf(container));
                if (!c || !c.sharedMesh) continue;
                var wm = w.sharedMesh; var cm = c.sharedMesh;
                var wb = w.bones; var cb = c.bones;
                bool cut = wm.vertexCount < cm.vertexCount;
                if (MenuCut(wb) || (cut ? !(twin && taken.Contains(w)) && Affected(w, c, skeleton, rig) == 0 : twin || wb.Length != cb.Length || !wb.Any(ScaleProxy))) continue;
                var made = new List<Transform>();
                var bounds = c.localBounds;
                float[] weights = null;
                void Set(Mesh mesh, Transform[] bones)
                {
                    if (cut) c.sharedMesh = mesh;
                    c.bones = bones;
                    if (!cut) return;
                    c.localBounds = bounds;
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                    {
                        int old = mesh == cm ? i : cm.GetBlendShapeIndex(mesh.GetBlendShapeName(i));
                        c.SetBlendShapeWeight(i, old >= 0 ? weights[old] : w.GetBlendShapeWeight(i));
                    }
                }
                bool changed = false;
                try
                {
                    if (!PortalRootBones.SameRecordedMesh(root, w, c) || !twin && !h || Application.isPlaying && (!wm.isReadable || !cm.isReadable))
                        throw new Exception("missing original mesh, readable data or copied hips");
                    copies ??= twin ? new() : Copies(root, rig, hips, h);
                    var sources = copies.ToDictionary(kv => kv.Value, kv => kv.Key);
                    var followed = cb.Select(b => twin ? b : b && sources.TryGetValue(b, out var t) ? t : null).ToArray();
                    var slots = cut ? Enumerable.Range(0, wb.Length).ToArray() : wm.GetAllBoneWeights().Where(x => x.weight > 0)
                        .Select(x => x.boneIndex).Distinct().Where(i => ScaleProxy(wb[i]) && followed[i] && wb[i].parent == followed[i]).ToArray();
                    if (!cut && slots.Length == 0) continue;
                    var poses = wm.bindposes;
                    if (poses.Length != wb.Length || slots.Any(i => !poses[i].ValidTRS() || !wb[i] || !wb[i].IsChildOf(hips) || wb[i].IsChildOf(rig)))
                        throw new Exception("missing bind poses or bones outside the hips");
                    bakes ??= root.GetComponentsInChildren<Transform>(true).Where(t => !t.IsChildOf(rig) && PortalSps.IsBake(t)).ToArray();
                    if (PortalSps.PlugSkin(w, wb, hips, root, bakes)) throw new Exception("SPS plug");
                    if (cut)
                    {
                        ProveCut(w, c, wb, followed);
                        weights = Enumerable.Range(0, cm.blendShapeCount).Select(c.GetBlendShapeWeight).ToArray();
                        for (int i = 0; i < weights.Length; i++)
                        {
                            int j = wm.GetBlendShapeIndex(cm.GetBlendShapeName(i));
                            if (j < 0 || cm.GetBlendShapeFrameCount(i) != wm.GetBlendShapeFrameCount(j))
                                throw new Exception("missing shape or frames for " + cm.GetBlendShapeName(i));
                        }
                    }
                    // only the slot moves here, the copy keeps its mesh: VRCFury may have baked shapes away on one side
                    else if (wm != cm && (wm.vertexCount != cm.vertexCount || wm.bindposes.Length != cm.bindposes.Length || !SameWeights(wm, cm))) throw new Exception("bone slots changed");
                    var next = cut ? new Transform[wb.Length] : c.bones;
                    foreach (int i in slots)
                    {
                        next[i] = twin ? wb[i] : Ensure(wb[i], hips, copies, (_, _) => { }, made.Add);
                        if (!next[i] || ScaleProxy(wb[i]) && next[i].localScale != wb[i].localScale) throw new Exception("missing or differently scaled copied bone");
                    }
                    if (made.Count > 0) CheckLimit(root, rig, bakes.Length);
                    changed = true;
                    Set(wm, next);
                    if (cut) taken.Add(w);
                    repaired++;
                }
                catch (Exception e)
                {
                    refused[c] = (cut ? "Couldn't take over the cut mesh" : "Couldn't follow Scale Adjuster") + $" ({e.Message}).";
                    if (changed) try { Set(cm, cb); }
                    catch (Exception restore) { Debug.LogWarning("[Portal] Could not restore a copy: " + restore.Message); }
                    for (int i = made.Count - 1; i >= 0; i--)
                        try { if (made[i]) UnityEngine.Object.DestroyImmediate(made[i].gameObject); }
                        catch (Exception remove) { Debug.LogWarning("[Portal] Could not remove a copied bone: " + remove.Message); }
                    copies = null;
                }
            }
        }
        return repaired;
    }

    static void CheckLimit(Transform root, Transform rig, int bakes)
    {
        int all = root.GetComponentsInChildren<UnityEngine.Animations.IConstraint>(true).Length;
        if (!PortalBuilder.Frame(rig.Find("PortalA")).GetComponent<VRCParentConstraint>()) all++;
        // Allow for the SPS root relays and, conservatively, a copy of every wearer constraint per bake.
        if (bakes > 0) all += 2 + bakes * root.GetComponentsInChildren<VRCConstraintBase>(true).Count(c => !c.transform.IsChildOf(rig));
        PortalBoneTrim.Apply(root.gameObject, null, projected: n => all += n);
        if (all > PortalPlanner.ConstraintCap) throw new Exception($"following them could bring the avatar to {all} constraints, over the limit of {PortalPlanner.ConstraintCap}");
    }

    // vertices that hang on a bone the copy doesn't have, unless the wearer had none there either (or Echo's own frame)
    static int Affected(SkinnedMeshRenderer w, SkinnedMeshRenderer c, Transform skeleton, Transform rig)
    {
        var mesh = c.sharedMesh;
        var bones = c.bones;
        if (Application.isPlaying && !mesh.isReadable || bones.Length >= mesh.bindposeCount && !bones.Any(b => !b || b == skeleton)) return 0;
        bool Fine(Transform[] on, int i) => on != null && on.Length == bones.Length && i < on.Length && (ReferenceEquals(on[i], null) || on[i] && on[i].IsChildOf(rig));
        var original = PortalRootBones.Original(w).bones;
        var now = w.sharedMesh.vertexCount == mesh.vertexCount ? w.bones : null;
        var counts = mesh.GetBonesPerVertex();
        var weights = mesh.GetAllBoneWeights();
        int affected = 0;
        for (int v = 0, start = 0; v < counts.Length; start += counts[v], v++)
            for (int i = start; i < start + counts[v]; i++)
            {
                var x = weights[i];
                if (x.weight > 0 && (x.boneIndex >= bones.Length || !bones[x.boneIndex] || bones[x.boneIndex] == skeleton)
                    && !Fine(original, x.boneIndex) && !Fine(now, x.boneIndex)) { affected++; break; }
            }
        return affected;
    }

    internal sealed class Spaces
    {
        internal readonly Dictionary<Transform, Transform> inputs = new();
        internal readonly Dictionary<Transform, Dictionary<Transform, Transform>> maps = new();
        internal int reserve, automatic, skipped, chosen;
    }

    // One transaction for automatic repairs, then one per choice. A rollback leaves only dead entries to rebuild.
    internal static int Outside(GameObject avatar, Transform rig, int before, out int skipped, Spaces spaces = null, Transform pivot = null)
    {
        skipped = 0;
        spaces ??= new Spaces();
        var scales = new List<VRCScaleConstraint>();
        var existing = new List<VRCParentConstraint>();
        var made = new List<Transform>();
        var undo = new List<(SkinnedMeshRenderer skin, Transform[] bones, Mesh mesh)>();
        var parts = new SortedSet<string>(StringComparer.Ordinal);
        try
        {
            var root = avatar.transform;
            var pairs = PortalRootBones.RecordedCopies(root);
            var anim = avatar.GetComponent<Animator>();
            var hips = anim && anim.isHuman ? anim.GetBoneTransform(HumanBodyBones.Hips) : null;
            if (pairs == null || !hips) return 0;
            var inputs = spaces.inputs;
            var links = new List<VRCParentConstraint>();
            // VRCFury may already have replaced the plug component with a bake (see PortalSps).
            var plugs = new HashSet<Transform>();
            foreach (var t in root.GetComponentsInChildren<Transform>(true))
                if (t.name == "BakedSpsPlug" && !t.IsChildOf(rig))
                    for (var p = t; p && p != root && !p.IsChildOf(hips); p = p.parent) plugs.Add(p);
            Transform Relay(Transform parent, Transform src, bool local)
            {
                if (!parent || !src) throw new Exception("a portal or clone is missing");
                var t = new GameObject(local ? "PropRoot" : "PropInput").transform;
                made.Add(t);
                t.SetParent(parent, false);    // inherit avatar scale exactly once
                if (local) t.SetLocalPositionAndRotation(src.localPosition, src.localRotation);
                else t.SetPositionAndRotation(src.position, src.rotation);
                Follow(t, src, local);
                return t;
            }
            Transform Space(Transform skeleton)
            {
                if (skeleton.name == "Body") return skeleton;
                string exit = skeleton.parent.name;
                bool clone = exit.StartsWith("CloneB", StringComparison.Ordinal);
                string index = clone ? exit.Substring("CloneB".Length) : "";
                var entry = rig.Find(clone ? "CloneA" + index : exit == "Rev" ? "PortalB" : "PortalA");
                if (!entry) throw new Exception($"the entry for {exit} is missing");
                if (!inputs.TryGetValue(entry, out var input) || !input)
                    inputs[entry] = input = Relay(entry, clone ? rig.Find("Clone" + index + "/Body") : root, false);
                return Relay(skeleton, input, true);
            }
            foreach (var container in PortalExits.Copies(rig))
            {
                var exit = container.parent;
                if (exit.name == "Twin") continue;
                var skeleton = exit.Find("Flip") ?? exit.Find("Body");
                if (!skeleton) continue;
                if (!spaces.maps.TryGetValue(skeleton, out var map)) spaces.maps[skeleton] = map = new();
                Transform Copy(Transform b)
                {
                    bool body = b.IsChildOf(hips);
                    if (!body && (!map.TryGetValue(root, out var space) || !space)) map[root] = Space(skeleton);
                    return Ensure(b, body ? hips : root, map, (_, t) => links.Add(t.GetComponent<VRCParentConstraint>()), made.Add);
                }
                if (pivot)
                {
                    if (plugs.Contains(pivot)) throw new Exception("SPS toy");
                    var bone = Copy(pivot);
                    if (!bone || !bone.IsChildOf(pivot.IsChildOf(hips) ? map[hips] : map[root])) throw new Exception("missing copied bone");
                    if (pivot.IsChildOf(hips))
                        for (var t = bone; t != map[hips]; t = t.parent)
                            if (t.TryGetComponent<VRCParentConstraint>(out var c) && !links.Contains(c)) existing.Add(c);
                    continue;
                }
                foreach (var pair in pairs)
                {
                    var w = pair.Key;
                    if (!w || PortalRigid.Wearer(w) || !w.transform.IsChildOf(root) || w.transform.IsChildOf(rig)) continue;
                    var c = pair.Value.FirstOrDefault(x => x && x.transform.IsChildOf(container));
                    if (!c) continue;
                    var cb = c.bones;
                    if (!cb.Contains(skeleton)) continue;
                    var wb = w.bones; var wm = w.sharedMesh; var cm = c.sharedMesh;
                    if (wb.Length != cb.Length || !wm || !cm) continue;
                    if (wm != cm && (!PortalRootBones.SameRecordedMesh(root, w, c) || !Refit(wm, cm))) continue;
                    if (wb.Any(plugs.Contains) || PortalBuilder.IsSpsPlug(w.transform, root) || w.sharedMaterials.Any(m => m && m.HasProperty("_SPS_Bake"))) continue;
                    bool changed = false;
                    for (int i = 0; i < wb.Length; i++)
                    {
                        var b = wb[i];
                        if (cb[i] != skeleton || !b || b == root || !b.IsChildOf(root) || b.IsChildOf(hips) || b.IsChildOf(rig)) continue;
                        parts.Add(w.name);
                        cb[i] = Copy(b);
                        changed = true;
                    }
                    if (!changed) continue;
                    undo.Add((c, c.bones, cm));
                    c.bones = cb;
                    if (wm != cm && !BindposesEqual(wm, cm)) c.sharedMesh = wm;
                }
            }
            if (!pivot && undo.Count == 0) return 0;
            PortalBoneTrim.Apply(avatar, links, existing, scales);
            int total = avatar.GetComponentsInChildren<VRCConstraintBase>(true).Length;
            int all = total + spaces.reserve + avatar.GetComponentsInChildren<UnityEngine.Animations.IConstraint>(true).Length;
            if (all <= PortalPlanner.ConstraintCap)
            {
                foreach (var c in existing) c.transform.localScale = c.Sources[0].SourceTransform.localScale;
                return total - before;
            }
            skipped = total - before;
            throw new Exception($"following them would bring the avatar to {all} constraints, over the limit of {PortalPlanner.ConstraintCap}");
        }
        catch (Exception e)
        {
            foreach (var scale in scales) if (scale) UnityEngine.Object.DestroyImmediate(scale);
            foreach (var (skin, bones, mesh) in undo)
                try { if (skin) { skin.bones = bones; if (skin.sharedMesh != mesh) skin.sharedMesh = mesh; } }
                catch (Exception restore) { Debug.LogWarning("[Portal] Could not restore a copy: " + restore.Message); }
            for (int i = made.Count - 1; i >= 0; i--)
                try { if (made[i]) UnityEngine.Object.DestroyImmediate(made[i].gameObject); }
                catch (Exception remove) { Debug.LogWarning("[Portal] Could not remove a copied bone: " + remove.Message); }
            if (pivot) throw;
            Debug.LogWarning($"[Portal] These copies stay at the ring ({e.Message}): {string.Join(", ", parts)}");
            return 0;
        }
    }

    // After Outside (including any rollback). A cutter can change the wearer's mesh, so count on the copy alone.
    internal static void WarnLoose(Transform root, Transform rig)
    {
        var wearers = PortalBuilder.Wearers(root, rig);
        var menu = new HashSet<SkinnedMeshRenderer>();
        foreach (var container in PortalExits.Copies(rig))
        {
            var exit = container.parent;
            var skeleton = exit.Find("Flip") ?? exit.Find("Body");
            if (!skeleton && exit.name != "Twin") continue;
            foreach (var pair in PortalBuilder.CopyPairs(container, wearers, root))
            {
                var w = pair.Key;
                var c = pair.Value;
                if (PortalRigid.Wearer(w) || !w.sharedMesh || !c.sharedMesh) continue;
                try
                {
                    var mesh = c.sharedMesh;
                    if (MenuCut(w.bones) && menu.Add(w))
                        Debug.LogWarning($"[Portal] A menu removes part of '{w.name}' (Modular Avatar Mesh Cutter or Shape Changer with Delete). The portal copy may keep showing that part.");
                    int affected = Affected(w, c, skeleton, rig);
                    if (affected == 0) continue;
                    var path = UnityEditor.AnimationUtility.CalculateTransformPath(c.transform, root);
                    Debug.LogWarning($"[Portal] '{path}' may stretch at the ring. Loose bones affect {affected}/{mesh.vertexCount} vertices " +
                        $"({100.0 * affected / mesh.vertexCount:0.###}%). {(refused.TryGetValue(c, out var reason) ? reason + " " : "")}If it does: remove Echo Portals from the avatar and install it again. " +
                        "If that doesn't help and you use Modular Avatar: remove Echo Portals, right-click the avatar > Modular Avatar > Manual Bake Avatar, then install Echo Portals on the baked copy.");
                }
                catch (Exception e) { Debug.LogWarning($"[Portal] Couldn't check the bones of '{c.name}': " + e.Message); }
            }
        }
    }

    static bool Refit(Mesh wm, Mesh cm) => wm.vertexCount == cm.vertexCount && wm.bindposes.Length == cm.bindposes.Length
        && wm.blendShapeCount == cm.blendShapeCount && SameWeights(wm, cm);

    // every vertex follows the same bone slots with the same weights. A mesh play mode can't read counts as the same (its
    // counts already match; the upload build can read every mesh)
    static bool SameWeights(Mesh a, Mesh b)
    {
        if (Application.isPlaying && !(a.isReadable && b.isReadable)) return true;
        var na = a.GetBonesPerVertex(); var nb = b.GetBonesPerVertex();
        var wa = a.GetAllBoneWeights(); var wb = b.GetAllBoneWeights();
        if (na.Length != nb.Length || wa.Length != wb.Length) return false;
        for (int i = 0; i < na.Length; i++) if (na[i] != nb[i]) return false;
        for (int v = 0, start = 0; v < na.Length; start += na[v], v++)
            for (int i = start; i < start + na[v]; i++)
            {
                // Unity sorts a vertex's bones by weight; equal weights can come in any order
                bool found = false;
                for (int j = start; j < start + na[v] && !found; j++)
                    found = wa[i].boneIndex == wb[j].boneIndex && Mathf.Abs(wa[i].weight - wb[j].weight) <= 1e-4f;
                if (!found) return false;
            }
        return true;
    }

    // the wearer bodies (their root bone is portal A's frame)
    static List<SkinnedMeshRenderer> Bodies(Transform root, Transform rig) => root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
        .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();

    static bool BindposesEqual(Mesh a, Mesh b)
    {
        var x = a.bindposes; var y = b.bindposes;
        for (int i = 0; i < x.Length; i++)
            for (int j = 0; j < 16; j++)
                if (Mathf.Abs(x[i][j] - y[i][j]) > 1e-5f) return false;
        return true;
    }

    static int Depth(Transform t) { int d = 0; for (var x = t; x; x = x.parent) d++; return d; }

    // from (inclusive) up to ancestor (exclusive): none can move at runtime, and together they don't offset `from` from the
    // ancestor (VRCFury's link wrappers come in pairs whose offsets cancel: "[VF..] Head from X" and its "Original Object")
    static bool StillBetween(Transform from, Transform ancestor, HashSet<Transform> moving)
    {
        for (var x = from; x && x != ancestor; x = x.parent) if (moving.Contains(x)) return false;
        if (from == ancestor) return true;
        var s = (ancestor.worldToLocalMatrix * from.localToWorldMatrix).lossyScale;
        return (from.position - ancestor.position).magnitude < 1e-4f   // 0.1 mm in the world
            && AngleDeg(Quaternion.Inverse(ancestor.rotation) * from.rotation) < 0.01f
            && Mathf.Abs(s.x - 1) < 1e-4f && Mathf.Abs(s.y - 1) < 1e-4f && Mathf.Abs(s.z - 1) < 1e-4f;
    }

    // a rotation's angle, exact near zero (Quaternion.Angle's acos can't tell anything under about 0.1 deg from 0)
    static float AngleDeg(Quaternion q) =>
        2f * Mathf.Atan2(new Vector3(q.x, q.y, q.z).magnitude, Mathf.Abs(q.w)) * Mathf.Rad2Deg;

    // transforms that can move at runtime: as PortalBoneTrim counts them (humanoid bones, eye-look, eyelid and jaw-flap bones,
    // PhysBone chains, constraint targets, transforms animated by a clip of the built controllers), with one difference on
    // purpose: a PhysBone's ignored transforms don't count, since VRCFury keeps its link wrappers out of PhysBones that way
    static HashSet<Transform> Moving(GameObject avatar, Transform rig)
    {
        var root = avatar.transform;
        var moving = new HashSet<Transform>();
        var anim = avatar.GetComponent<Animator>();
        if (anim && anim.isHuman)
            foreach (HumanBodyBones b in Enum.GetValues(typeof(HumanBodyBones)))
                if (b != HumanBodyBones.LastBone && anim.GetBoneTransform(b) is Transform t) moving.Add(t);
        var desc = avatar.GetComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>();
        if (desc && desc.enableEyeLook)
        {
            var e = desc.customEyeLookSettings;
            moving.Add(e.leftEye); moving.Add(e.rightEye);
            if (e.eyelidType == VRC.SDK3.Avatars.Components.VRCAvatarDescriptor.EyelidType.Bones)
                foreach (var t in new[] { e.upperLeftEyelid, e.upperRightEyelid, e.lowerLeftEyelid, e.lowerRightEyelid }) moving.Add(t);
        }
        if (desc && desc.lipSync == VRC.SDKBase.VRC_AvatarDescriptor.LipSyncStyle.JawFlapBone) moving.Add(desc.lipSyncJawBone);
        foreach (var pb in avatar.GetComponentsInChildren<VRCPhysBoneBase>(true))
        {
            if (pb.transform.IsChildOf(rig)) continue;
            var ignored = pb.ignoreTransforms != null ? pb.ignoreTransforms.Where(x => x).ToList() : new List<Transform>();
            foreach (var t in (pb.rootTransform ? pb.rootTransform : pb.transform).GetComponentsInChildren<Transform>(true))
                if (!ignored.Any(x => t.IsChildOf(x))) moving.Add(t);
        }
        foreach (var c in avatar.GetComponentsInChildren<VRCConstraintBase>(true))
            if (!c.transform.IsChildOf(rig)) moving.Add(c.TargetTransform ? c.TargetTransform : c.transform);
        foreach (var c in avatar.GetComponentsInChildren<Component>(true).OfType<UnityEngine.Animations.IConstraint>()) moving.Add(((Component)c).transform);
        if (desc)
            foreach (var clip in PortalBuildClips.Clips(desc))
                foreach (var b in UnityEditor.AnimationUtility.GetCurveBindings(clip))
                    if (b.type == typeof(Transform) && (b.path.Length == 0 ? root : root.Find(b.path)) is Transform t) moving.Add(t);
        moving.Remove(null);
        return moving;
    }
}

public sealed class PortalBoneParentsBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99770;   // after VRCFury (-10000), NDMF (-11000 / -1025) and optimizers; before Echo's own steps (99780+)
    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        if (PortalRigid.Get(avatar)?.spaces != null) return true;
        try { var r = PortalBoneParents.Apply(avatar); if (r != null) Debug.Log(r); }
        catch (Exception e)
        {
            if (PortalRigid.Active(avatar)) { PortalLog.Failed("rigid bone parents", e); return false; }
            Debug.LogWarning("[Portal] WARNING bone parents stopped partway (some copied bones may already be moved): " + e);
        }
        return true;
    }
}
