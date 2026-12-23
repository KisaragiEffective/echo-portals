using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;

// Portal rig. Whatever part of the wearer passes portal A's plane is cut away and shown on a live copy
// at portal B. The cut runs in LOCAL space, which follows a skinned renderer's root bone:
// each body's root bone is a frame D local units behind its portal, so one material set serves the wearer and the copy and
// ordinary renderers (root bone near the hips) never reach the cut plane at D times the avatar scale in metres.
public static class PortalBuilder
{
    public const float D = 5f;
    public const string RigName = "Portal";
    public const float RingRadius = 0.3f;   // PortalRing mesh radius; the cut stops here
    // Bounds of every portal body, in its frame's space: a cube centred on the portal plane (frame z = D). VRChat ignores
    // Update When Offscreen for remote players and culls by these bounds, so they must hold the body wherever it is: with the
    // portal on, a cube BoundsSize wide holds you up to BoundsSize / 2 from your frozen blue portal (and a copy, clone or twin
    // as far from its own ring); with it off, the frame rides your head (PortalMenu.Follow), so you sit D from the centre.
    // Bigger means nearby viewers cull you less (you're drawn while behind them), so it isn't bigger than this.
    public const float BoundsSize = 10 * D;

    // a portal's cut frame: directly under the portal, or under its Size wrapper (PortalSize)
    // active in the avatar's own hierarchy, whatever the avatar root itself is (an inactive avatar still gets enabled copies)
    public static bool ActiveUnder(Transform t, Transform root)
    {
        for (; t && t != root; t = t.parent) if (!t.gameObject.activeSelf) return false;
        return true;
    }

    public static Transform Frame(Transform portal) =>
        portal.Find("FrameA") ?? portal.Find("FrameB") ?? portal.Find("Size/FrameA") ?? portal.Find("Size/FrameB");

    // Copy renderers are named after their wearer skin; the mirror, check, swaps, clone, full portaling and face links find
    // them by that name. When another skin already holds the name (two outfits with a mesh called "Back"), the copy gets a
    // qualified name, the skin's name plus its parent path: "Back (Hair B)" when two hair prefabs both have a mesh named
    // "Back" (parent path parts joined with " - "). The first holder keeps the plain name,
    // as before (until 0.2.3 the second skin was left out). No '/' (Transform.Find and clip paths would split it).
    public static string QualifiedName(Transform skin, Transform root)
    {
        var parents = new List<string>();
        for (var x = skin.parent; x && x != root; x = x.parent) parents.Insert(0, x.name);
        return $"{skin.name} ({(parents.Count == 0 ? "root" : string.Join(" - ", parents))})".Replace('/', '_');
    }

    // the copy name for a new portal body; taken = copy names already in use (null = none free: same path as another skin)
    internal static string NewCopyName(Renderer s, Transform root, HashSet<string> taken)
    {
        if (taken.Add(s.name)) return s.name;
        var q = QualifiedName(s.transform, root);
        return taken.Add(q) ? q : null;
    }

    // Pair renderers by identity first. Even below duplicate siblings a complete clip path
    // may identify just one body. Only a collision at that full path loses the direct binding.
    internal static Dictionary<string, SkinnedMeshRenderer> ByPath(Transform root, IEnumerable<SkinnedMeshRenderer> skins) =>
        skins.GroupBy(s => AnimationUtility.CalculateTransformPath(s.transform, root))
            .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());

    // Echo Easy 0.2.4/5, including saved settings up to 10 and the swap-in live body.
    // Only the Puppet subtree belongs to the clone. An Echo-named outfit is still yours.
    internal static Transform EchoPuppet(Transform t, Transform root)
    {
        for (; t && t != root; t = t.parent)
        {
            if (t.name != "Puppet") continue;
            var holder = t.parent;
            var anchor = holder ? holder.parent : null;
            if (!anchor || !anchor.parent || !(anchor.parent == root ||
                anchor.parent.parent == root && anchor.parent.name == "OCEchoRig")) continue;
            if (System.Text.RegularExpressions.Regex.IsMatch(anchor.name, @"\AEcho(0[1-9]|10|Live)_Anchor\z")
                && holder.name == anchor.name.Replace("_Anchor", "_PuppetAnchor")
                && anchor.GetComponent<VRCParentConstraint>()) return t;
        }
        return null;
    }

    internal const string NoCloneCopies = "NoCloneCopies";

    internal static List<SkinnedMeshRenderer> Wearers(Transform root, Transform rig) =>
        root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA" && s.rootBone.IsChildOf(rig)).ToList();

    // The outer gate reserves the installed copy name. Each ancestor owns one activeSelf,
    // leaving the leaf's GameObject and renderer switches independent.
    internal static Transform ParentGates(Transform container, string name,
        IEnumerable<Transform> sources, Action<Transform, Transform> record, int sibling = -1)
    {
        var parent = container;
        foreach (var source in sources)
        {
            var gate = new GameObject(parent == container ? name : "Parent");
            gate.transform.SetParent(parent, false);
            if (parent == container && sibling >= 0) gate.transform.SetSiblingIndex(sibling);
            gate.SetActive(source.gameObject.activeSelf);
            record(source, gate.transform);
            parent = gate.transform;
        }
        return parent;
    }

    // Also works after build records expire. A gated copy has a single branch ending in the same name.
    internal static SkinnedMeshRenderer CopySkin(Transform t)
    {
        if (!t) return null;
        var skin = t.GetComponentInChildren<SkinnedMeshRenderer>(true);
        return skin && (skin.sharedMesh || !skin.forceRenderingOff) && skin.name == t.name ? skin : null;
    }

    // wearer portal body -> its copy renderer in one copy container (an exit's, clone's, twin's or reverse copy's "Copy").
    // During a build the pairs recorded before any tool ran are used (PortalRootBones.Record: MA Bone Proxy can't break
    // them). Otherwise by name: the qualified name first, then the plain name if the wearer shares the copy's mesh, then
    // an unclaimed copy of that name and mesh, then the plain name whatever the mesh (a build tool gave the wearer and its
    // copy different meshes). Ties (two copies of one prefab: same name, same mesh, one parent renamed after install) go
    // in hierarchy order, the order the installer made the copies in: the first wearer gets the first copy.
    // A copy belongs to one wearer only; anything still unmatched is left out (the check reports it).
    public static Dictionary<SkinnedMeshRenderer, SkinnedMeshRenderer> CopyPairs(Transform copyRoot, IEnumerable<SkinnedMeshRenderer> wearers, Transform root)
    {
        var pairs = new Dictionary<SkinnedMeshRenderer, SkinnedMeshRenderer>();
        if (!copyRoot) return pairs;
        var claimed = new HashSet<SkinnedMeshRenderer>();
        var order = new Dictionary<SkinnedMeshRenderer, int>();
        foreach (var s in root.GetComponentsInChildren<SkinnedMeshRenderer>(true)) order[s] = order.Count;
        var list = wearers.Where(w => w).Distinct().OrderBy(w => order.TryGetValue(w, out var i) ? i : int.MaxValue).ToList();
        // Before Record, legacy rigs must pair in the original hierarchy order, clones included.
        // After Record their copies are retired. Never let them claim a second copy via fallback.
        var recorded = PortalRootBones.RecordedCopies(root);
        if (recorded != null || PortalRootBones.Marked(root.Find(RigName)))
            list.RemoveAll(w => EchoPuppet(w.transform, root));
        if (recorded != null)
            foreach (var w in list)
            {
                if (!recorded.TryGetValue(w, out var cs)) continue;
                var c = cs.FirstOrDefault(x => x && x.transform.IsChildOf(copyRoot));
                if (c && claimed.Add(c)) pairs[w] = c;
            }
        // A rigid copy can sit below several independent parent switches.
        foreach (var w in list.Where(w => !pairs.ContainsKey(w)))
        {
            var c = PortalRigid.Copy(w, copyRoot);
            if (c && claimed.Add(c)) pairs[w] = c;
        }
        // Match a literal child name, never interpret a slash as a path into another copy.
        var free = copyRoot.Cast<Transform>().Select(CopySkin).Where(c => c).ToList();
        SkinnedMeshRenderer At(string n) => free.FirstOrDefault(c => c.name == n && !claimed.Contains(c));
        foreach (var w in list.Where(w => !pairs.ContainsKey(w)))
        {
            var c = At(QualifiedName(w.transform, root));
            if (c && claimed.Add(c)) pairs[w] = c;
        }
        // the plain-named copy: to the (first) unmatched wearer of that name that shares its mesh
        foreach (var g in list.Where(w => !pairs.ContainsKey(w)).GroupBy(w => w.name))
        {
            var c = At(g.Key);
            if (!c) continue;
            var w = g.FirstOrDefault(x => x.sharedMesh && x.sharedMesh == c.sharedMesh);
            if (w && claimed.Add(c)) pairs[w] = c;
        }
        // an unclaimed copy of that name (plain or qualified) and mesh, in sibling order
        foreach (var w in list.Where(w => !pairs.ContainsKey(w) && w.sharedMesh))
        {
            var c = free.FirstOrDefault(x => !claimed.Contains(x) && x.sharedMesh == w.sharedMesh && (x.name == w.name || x.name.StartsWith(w.name + " (", StringComparison.Ordinal)));
            if (c && claimed.Add(c)) pairs[w] = c;
        }
        // the only unmatched wearer of a name takes the plain-named copy even when their meshes differ
        foreach (var g in list.Where(w => !pairs.ContainsKey(w)).GroupBy(w => w.name))
        {
            if (g.Count() != 1) continue;
            var c = At(g.Key);
            if (c && claimed.Add(c)) pairs[g.First()] = c;
        }
        return pairs;
    }

    // every copy of each wearer body across several copy containers (exits, clone bodies / exits, twin, reverse copy)
    public static Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> CopiesByWearer(IEnumerable<Transform> copyRoots, IList<SkinnedMeshRenderer> wearers, Transform root)
    {
        var all = wearers.Where(w => w).Distinct().ToDictionary(w => w, w => new List<SkinnedMeshRenderer>());
        foreach (var cr in copyRoots)
            foreach (var kv in CopyPairs(cr, all.Keys, root)) all[kv.Key].Add(kv.Value);
        return all;
    }

    // VRCFury's BlendShape Link finds its base skin by NAME: the shortest path among ALL skins with that name, Echo's own
    // copies included. That can be another of the avatar's skins (two meshes named "Back"), or the wearer's own copy when
    // the wearer's parent path is longer than a copy folder's ("Portal/Twin/Copy/" 17, "Portal/Clone1/Copy/" 19,
    // "Portal/PortalB/Copy/" 20; at equal length the hierarchy order decides; the copy would then link to itself). Then the
    // face link is skipped and the build mirrors the wearer's blendshape animations onto its copies instead (PortalMirror;
    // decided per copy, PortalRootBones.DecideLinks). Like VRCFury, skins under EditorOnly or under a VRCFury "Delete During
    // Upload" don't count: VRCFury deletes them before it looks.
    public static bool LinkFindsOtherSkin(SkinnedMeshRenderer wearer, Transform root, Transform rig)
    {
        bool EditorOnly(Transform t) { for (var x = t; x && x != root; x = x.parent) if (x.CompareTag("EditorOnly") || DeletedDuringUpload(x)) return true; return false; }
        var first = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => s.name == wearer.name && (s == wearer || !EditorOnly(s.transform)))
            .OrderBy(s => AnimationUtility.CalculateTransformPath(s.transform, root).Length).FirstOrDefault();
        return first && first != wearer;
    }

    // a VRCFury component on this object holds a "Delete During Upload" feature (its current single feature, or one in the
    // older feature list); found by type name, so nothing matches without VRCFury
    static bool DeletedDuringUpload(Transform t)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        bool Deletes(object f) => f != null && f.GetType().FullName == "VF.Model.Feature.DeleteDuringUpload";
        foreach (var c in t.GetComponents<Component>())
        {
            if (!c || c.GetType().FullName != "VF.Model.VRCFury") continue;
            var type = c.GetType();
            if (Deletes(type.GetField("content", F)?.GetValue(c))) return true;
            var config = type.GetField("config", F)?.GetValue(c);
            if (config?.GetType().GetField("features", F)?.GetValue(config) is System.Collections.IEnumerable list)
                foreach (var f in list) if (Deletes(f)) return true;
        }
        return false;
    }

    public static string Build(GameObject root, string matFolder)
    {
        var report = new StringBuilder();
        var anim = root.GetComponent<Animator>();
        var hips = anim.GetBoneTransform(HumanBodyBones.Hips);
        var rightHand = anim.GetBoneTransform(HumanBodyBones.RightHand);
        var leftHand = anim.GetBoneTransform(HumanBodyBones.LeftHand);
        var chest = anim.GetBoneTransform(HumanBodyBones.Chest);
        if (root.transform.Find(RigName)) throw new InvalidOperationException("portal rig already built");

        // materials: cut-capable copies
        PortalThry.ValidateIfPresent();
        EnsureFolder(matFolder);
        var copies = new Dictionary<Material, Material>();
        Material PortalMat(Material m) => PortalMatCopy(m, matFolder, copies);

        var skins = CandidateSkins(root).OrderBy(Whole).ToList();
        bool marked = root.GetComponentsInChildren<Transform>(true).Any(t => t.name == "Puppet" && EchoPuppet(t, root.transform));
        bool onlyBoneless = false;
        var portalSkins = new List<(SkinnedMeshRenderer skin, Material[] mats, string copyName)>();
        var names = new HashSet<string>();
        var sdf = new Dictionary<Material, Quaternion>();
        foreach (var s in skins)
        {
            if (Whole(s) && !onlyBoneless)
            {
                if (portalSkins.Count > 0) break;
                onlyBoneless = true;
                var cant = skins.Where(x => Whole(x) && !IsSpsPlug(x.transform, root.transform))
                    .SelectMany(x => x.sharedMaterials).Where(m => m).Distinct().Select(PortalPoiyomi.CantLock).FirstOrDefault(w => w != null);
                if (cant != null) throw new InvalidOperationException(cant);
            }
            // copies are found by name (mirror, check, swaps): a second skin with the same name gets a qualified copy name
            if (IsSpsPlug(s.transform, root.transform)) { report.AppendLine($"skip {s.name}: SPS toy (the build sends it through the portal together with its plug)"); continue; }
            ReportUnsupported(report, s);
            var mats = s.sharedMaterials.Select(PortalMat).ToArray();
            if (!mats.Any(m => m)) { report.AppendLine($"skip {s.name}: no slot can be cut"); continue; }
            // Prepare the original skin as usual. Only copies consume names.
            bool puppet = marked && EchoPuppet(s.transform, root.transform);
            var copyName = puppet ? null : NewCopyName(s, root.transform, names);
            if (!puppet && copyName == null) { report.AppendLine($"skip {AnimationUtility.CalculateTransformPath(s.transform, root.transform)}: another skin at the same place is already called '{s.name}' (rename one of them)"); continue; }
            if (!puppet && copyName != s.name) report.AppendLine($"{AnimationUtility.CalculateTransformPath(s.transform, root.transform)}: another skin is already called '{s.name}', so its copy is '{copyName}'");
            var odd = s.sharedMaterials.Where(m => m && !copies[m]).ToArray();
            if (odd.Length > 0) report.AppendLine($"{s.name}: {odd.Length} slot(s) stay uncut on the wearer and hidden on the copy: " + string.Join(", ", odd.Select(m => m.name)));
            AlignSdf(s, mats, root.transform, sdf, report);
            portalSkins.Add((s, mats, copyName));
        }
        // nothing to cut: stop before the rig, so the avatar is left as it was
        if (portalSkins.Count == 0)
        {
            var shaders = skins.SelectMany(s => s.sharedMaterials).Where(m => m).Distinct()
                .GroupBy(m => m.shader ? m.shader.name : "(no shader)").Select(g => $"{g.Key} ({g.Count()})");
            throw new InvalidOperationException("None of this avatar's meshes can be cut, so Echo Portals wasn't installed. The portal " +
                $"cut needs {PortalShaders.Names} on the parts that should go through.\n" +
                $"Shaders on this avatar's meshes: {string.Join(", ", shaders)}\n" + report.ToString().Trim());
        }

        var rigid = RigidParts(root).Select(r => AnimationUtility.CalculateTransformPath(r.transform, root.transform) + (ActiveUnder(r.transform, root.transform) && r.enabled ? "" : " (off)")).ToList();
        if (onlyBoneless) report.AppendLine("WARNING Only parts without bones can be cut. Installed as portal bodies: " +
            string.Join(", ", portalSkins.Select(p => AnimationUtility.CalculateTransformPath(p.skin.transform, root.transform))));
        else rigid.AddRange(WholeParts(root, null).Select(s => AnimationUtility.CalculateTransformPath(s.transform, root.transform)));
        if (rigid.Count > 0) report.AppendLine($"WARNING {PortalRigid.Help} Left whole by default ({rigid.Count}): " +
            string.Join(", ", rigid.Take(8)) + (rigid.Count > 8 ? $" (+{rigid.Count - 8} more)" : ""));

        // rig
        var rig = Child(root.transform, RigName);
        if (marked) Child(rig, NoCloneCopies);
        var portalA = Portal(rig, "PortalA", rightHand);
        var portalB = Portal(rig, "PortalB", leftHand);
        var frameA = Child(portalA, "FrameA"); frameA.localPosition = new Vector3(0, 0, -D);
        var frameB = Child(portalB, "FrameB"); frameB.localPosition = new Vector3(0, 0, -D);
        var inA = Child(portalA, "InA");
        Source(Add<VRCParentConstraint>(inA, false), hips);
        var flip = Child(portalB, "Flip"); flip.localRotation = Quaternion.Euler(0, 180, 0);

        // copied bones: only what the copied skins use, plus their parents up to the hips
        var needed = new HashSet<Transform>();
        foreach (var (s, _, _) in portalSkins.Where(p => p.copyName != null))
            foreach (var b in s.bones.Where(b => b))
                for (var t = b; t && t != hips.parent; t = t.parent) { if (!t.IsChildOf(hips)) break; needed.Add(t); }
        needed.Add(hips);
        var map = new Dictionary<Transform, Transform>();
        Transform Copy(Transform src)
        {
            if (map.TryGetValue(src, out var c)) return c;
            var parent = src == hips ? flip : Copy(src.parent);
            c = Child(parent, src.name);
            c.localPosition = src.localPosition; c.localRotation = src.localRotation; c.localScale = src.localScale;
            map[src] = c;
            return c;
        }
        foreach (var t in needed) Copy(t);
        Source(Add<VRCParentConstraint>(map[hips], true), inA);
        foreach (var kv in map.Where(kv => kv.Key != hips)) Source(Add<VRCParentConstraint>(kv.Value, true), kv.Key);
        report.AppendLine($"bones copied {map.Count} (constraints {map.Count + 1} + 2 placement)");

        // renderers
        var copyRoot = Child(portalB, "Copy");
        int extraBones = 0;
        foreach (var (s, mats, copyName) in portalSkins)
        {
            void Prepare() => Setup(s, mats.Select((m, i) => m ? m : s.sharedMaterials[i]).ToArray(), frameA, hips);
            if (copyName == null) { Prepare(); continue; }
            var cgo = Child(copyRoot, copyName).gameObject;
            // resting state = the wearer's: own GameObject switch -> copy GameObject; renderer AND parents -> copy renderer
            // (the mirror maps own toggles / parent toggles onto those same two properties)
            cgo.SetActive(s.gameObject.activeSelf);
            var c = cgo.AddComponent<SkinnedMeshRenderer>();
            EditorUtility.CopySerialized(s, c);
            c.sharedMesh = s.sharedMesh;
            c.enabled = s.enabled && ActiveUnder(s.transform.parent, root.transform);
            c.bones = s.bones.Select(b => { if (!b) return flip; int made = 0; var x = CopyBone(b, root.transform, hips, map[hips], map, ref made); extraBones += made; return x ? x : flip; }).ToArray();   // separate armatures too
            for (int i = 0; i < s.sharedMesh.blendShapeCount; i++) c.SetBlendShapeWeight(i, s.GetBlendShapeWeight(i));
            Setup(c, mats.Select((m, i) => m ? CopyVariant(m) : Nothing()).ToArray(), frameB, map[hips]);
            Prepare();
        }
        if (extraBones > 0) report.AppendLine($"bones of separate armatures copied: {extraBones}");
        report.AppendLine($"portal skins {portalSkins.Count}: " + string.Join(", ", portalSkins.Select(p => p.skin.name + (p.skin.gameObject.activeInHierarchy && p.skin.enabled ? "" : " (off)"))));

        // first placement: A at arm's length to the right, B to the left, both facing out (+z = into the portal)
        portalA.position = chest.position + root.transform.right * 0.9f; portalA.rotation = Quaternion.LookRotation(root.transform.right);
        portalB.position = chest.position - root.transform.right * 1.6f; portalB.rotation = Quaternion.LookRotation(-root.transform.right);
        // arrows + level gauge + copy face link
        report.Append(PortalGuides.Apply(root.gameObject));
        // menu material swaps (hair colour etc.) must swap in portal materials, or the wearer's part stops being cut
        report.AppendLine(PortalSwaps.Apply(root.gameObject, matFolder, System.IO.Path.GetDirectoryName(matFolder).Replace('\\', '/') + "/Swaps"));
        AssetDatabase.SaveAssets();
        return report.ToString();
    }

    // Keep the original public Poiyomi helpers available to editor scripts.
    [Obsolete("0.2.6: the Poiyomi cut no longer uses Dissolve, so the material keeps its own Dissolve")]
    public static string OwnDissolveWarning(IEnumerable<string> mats) => PortalPoiyomi.OwnDissolveWarning(mats);
    public static void KeepRenameSuffix(Material src, Material dst) => PortalPoiyomi.KeepRenameSuffix(src, dst);
    [Obsolete("0.2.6: the Poiyomi cut no longer uses Dissolve (the build adds Echo's own cut to the locked shader)")]
    public static void Dissolve(Material c) => PortalPoiyomi.Dissolve(c);

    static void ReportUnsupported(StringBuilder report, SkinnedMeshRenderer skin)
    {
        var variants = skin.sharedMaterials.Where(PortalShaders.LilToon.Unsupported)
            .Select(m => m.shader.name).Distinct().ToArray();
        if (variants.Length > 0)
            report.AppendLine($"WARNING {skin.name}: these lilToon variants can't be cut yet: {string.Join(", ", variants)}");
    }

    // Cut copy of a body material (null = this slot can't be cut).
    static Material PortalMatCopy(Material m, string matFolder, Dictionary<Material, Material> copies)
    {
        if (!m) return null;
        if (copies.TryGetValue(m, out var c)) return c;
        c = null;
        if (PortalShaders.LilToon.Unsupported(m)) return copies[m] = null;
        string path = AssetDatabase.GenerateUniqueAssetPath($"{matFolder}/{Safe(m.name)}.mat");
        var backend = PortalShaders.ForInstall(m);
        var src = AssetDatabase.GetAssetPath(m);
        bool own = src.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);
        if (PortalShaders.CopyForInstall(backend, m, own ? src : null, path))
        {
            c = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (!PortalShaders.TryEnableCut(backend, c, new CutContext(CutStage.Body, m)))
            { AssetDatabase.DeleteAsset(path); c = null; }   // our own just-made copy of something that can't be cut
        }
        copies[m] = c;
        return c;
    }

    // SPS toys (VRCFury Haptic Plug): VRCFury deforms them in their own shader at runtime; a copy can't follow that, so they
    // stay normal skins on the wearer
    static readonly Type SpsPlug = Type.GetType("VF.Component.VRCFuryHapticPlug, VRCFury");
    // skins the installer considers for portal bodies: hidden ones too (wardrobe that's off by default can be switched on by
    // a menu), not EditorOnly (never ships), not without a mesh
    static bool EditorOnly(Transform t) { for (var x = t; x; x = x.parent) if (x.CompareTag("EditorOnly")) return true; return false; }
    internal static IEnumerable<SkinnedMeshRenderer> CandidateSkins(GameObject root) =>
        root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => s.sharedMesh && !EditorOnly(s.transform));
    // An optimized Animator can still skin a mesh with an empty bones array.
    internal static bool Whole(SkinnedMeshRenderer s) => s.sharedMesh &&
        (s.bones.Length == 0 || !s.sharedMesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.BlendWeight) &&
            !s.sharedMesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.BlendIndices)) &&   // one bone per vertex: Unity stores the indices alone
        s.GetComponentInParent<Animator>(true)?.hasTransformHierarchy != false;

    // Modular Avatar may have added a bone since we disabled the old copies.
    internal static List<SkinnedMeshRenderer> WholeParts(GameObject avatar, Transform rig) =>
        CandidateSkins(avatar).Where(s => (!rig || !s.transform.IsChildOf(rig) && (!s.rootBone || !s.rootBone.IsChildOf(rig))) &&
            (Whole(s) || PortalRootBones.RecordedWhole(avatar.transform, s))).ToList();

    internal static HashSet<string> RetiredPaths(Transform root)
    {
        var rig = root.Find(RigName);
        if (!rig) return new();
        return new HashSet<string>(PortalExits.Copies(rig).SelectMany(t => t.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            .Where(c => !c.sharedMesh && c.forceRenderingOff).Select(c => AnimationUtility.CalculateTransformPath(c.transform, root)));
    }
    // ... minus SPS toys, which stay normal skins on the wearer
    internal static IEnumerable<SkinnedMeshRenderer> BodySkins(GameObject root) => CandidateSkins(root).Where(s => !Whole(s) && !IsSpsPlug(s.transform, root.transform));

    // Planner lists even unsupported parts. Keep the shorter list for install and check warnings.
    internal static List<MeshRenderer> RigidParts(GameObject root, bool all = false)
    {
        var rig = root.transform.Find(RigName);
        return root.GetComponentsInChildren<MeshRenderer>(true).Where(r => !(rig && r.transform.IsChildOf(rig)) && !EditorOnly(r.transform)
            && r.GetComponent<MeshFilter>() is MeshFilter f && f && f.sharedMesh && (all || !IsSpsPlug(r.transform, root.transform)
            && r.sharedMaterials.Any(m => PortalShaders.Named(m) != null))).ToList();
    }

    internal static bool IsSpsPlug(Transform t, Transform root)
    {
        if (SpsPlug == null) return false;
        for (var x = t; x && x != root; x = x.parent) if (x.GetComponent(SpsPlug)) return true;
        // the plug often sits in the toy's own armature next to the mesh (Toy/Armature/.../Haptic Plug + Toy/Mesh)
        var scope = t.parent && t.parent != root ? t.parent : t;
        return scope.GetComponentsInChildren(SpsPlug, true).Length > 0;
    }

    // copy of a skin bone under the copied skeleton. Bones under the avatar's hips mirror their path; bones of a separate
    // armature (vendor hair/props merged by VRCFury Armature Link at build) attach below the copy of the first ancestor that
    // shares a name with an avatar bone (e.g. their "Head"). null = no anchor found (caller falls back to Flip).
    static readonly HashSet<Transform> resolving = new HashSet<Transform>();
    static bool Follows(Transform copy, Transform src) =>
        copy.GetComponent<VRCParentConstraint>() is VRCParentConstraint k && k.Sources.Count == 1 && k.Sources[0].SourceTransform == src;
    static Transform CopyBone(Transform src, Transform root, Transform hips, Transform hipsCopy, Dictionary<Transform, Transform> map, ref int created)
    {
        bool outfitBone = false;
        if (!src || src == root || !src.IsChildOf(root)) return null;
        if (map.TryGetValue(src, out var done)) return done;
        if (src == hips) return map[src] = hipsCopy;
        if (!src.IsChildOf(hips))
        {
            // a Modular Avatar outfit (Merge Armature): its bones go where Modular Avatar merges them (the avatar bone at the
            // same path, prefix and suffix taken off), never to some other bone that happens to share a name
            if (PortalMergeArmature.Resolve(src, root, out var merged))
            {
                outfitBone = true;
                if (merged && !resolving.Add(src)) return null;   // merge targets that lead back into each other
                if (merged)
                try
                {
                    if (PortalMergeArmature.SamePose(src, merged)) return map[src] = CopyBone(merged, root, hips, hipsCopy, map, ref created);
                    // fitted (moved, turned or scaled against the avatar bone): Modular Avatar keeps it below that bone, so the
                    // copy gets its own bone below the avatar bone's copy, following it in local space
                    var under = CopyBone(merged, root, hips, hipsCopy, map, ref created);
                    if (!under) return null;
                    var f = under.Cast<Transform>().FirstOrDefault(t => t.name == src.name && Follows(t, src));
                    if (!f)
                    {
                        f = Child(under, src.name);
                        var m = merged.worldToLocalMatrix * src.localToWorldMatrix;
                        f.localPosition = m.GetColumn(3); f.localRotation = m.rotation; f.localScale = m.lossyScale;
                        Source(Add<VRCParentConstraint>(f, true), src);
                        created++;
                    }
                    return map[src] = f;
                }
                finally { resolving.Remove(src); }
                // an outfit-only bone: below the copy of its outfit parent (below)
            }
            else
            {
                var twin = hips.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == src.name);
                if (twin) return map[src] = CopyBone(twin, root, hips, hipsCopy, map, ref created);
            }
        }
        var parent = CopyBone(src.parent, root, hips, hipsCopy, map, ref created);
        if (!parent) return null;
        // an outfit's own bone only reuses a copy that follows it (two outfits can have chains with the same names)
        var c = outfitBone ? parent.Cast<Transform>().FirstOrDefault(t => t.name == src.name && Follows(t, src)) : parent.Find(src.name);
        if (!c)
        {
            c = Child(parent, src.name);
            c.localPosition = src.localPosition; c.localRotation = src.localRotation; c.localScale = src.localScale;
            Source(Add<VRCParentConstraint>(c, true), src);
            created++;
        }
        return map[src] = c;
    }

    // Add bodies to an EXISTING rig (avatars built before hidden wardrobe was covered, or a new outfit): every skin with a
    // cuttable slot that isn't a portal body yet gets cut materials, copied bones (only the missing ones) and a copy
    // renderer; then face links and menu material swaps are brought up to date. names = only these skins (null = all).
    public static string AddBodies(GameObject root, string matFolder, string swapFolder, string[] names = null)
    {
        var report = new StringBuilder();
        var anim = root.GetComponent<Animator>();
        var hips = anim.GetBoneTransform(HumanBodyBones.Hips);
        var rig = root.transform.Find(RigName) ?? throw new InvalidOperationException("no portal rig: install first");
        var frameA = Frame(rig.Find("PortalA"));
        var exits = PortalExits.All(rig);   // phase 4a: every orange exit gets the new bodies
        var copyRoot = exits[0].Find("Copy");
        foreach (var e in exits) if (!e.Find($"Flip/{hips.name}")) throw new InvalidOperationException($"copied hips not found under {e.name}/Flip");
        PortalThry.ValidateIfPresent();
        EnsureFolder(matFolder);
        var copies = new Dictionary<Material, Material>();
        bool EditorOnly(Transform t) { for (var x = t; x; x = x.parent) if (x.CompareTag("EditorOnly")) return true; return false; }
        bool marked = PortalRootBones.Marked(rig);
        var taken = new HashSet<string>(copyRoot.Cast<Transform>().Select(t => t.name));
        var add = new List<(SkinnedMeshRenderer skin, Material[] mats, string copyName)>();
        var sdf = new Dictionary<Material, Quaternion>();
        foreach (var s in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (!s.sharedMesh || s.transform.IsChildOf(rig) || EditorOnly(s.transform) || s.rootBone == frameA || Whole(s)) continue;
            var path = AnimationUtility.CalculateTransformPath(s.transform, root.transform);
            if (names != null && !names.Contains(s.name) && !names.Contains(path)) continue;
            if (IsSpsPlug(s.transform, root.transform)) { report.AppendLine($"skip {s.name}: SPS toy (the build sends it through the portal together with its plug)"); continue; }
            // an existing copy keeps its name; a second skin with a taken name gets a qualified copy name
            bool puppet = marked && EchoPuppet(s.transform, root.transform);
            var copyName = puppet ? null : NewCopyName(s, root.transform, taken);
            if (!puppet && copyName == null) { report.AppendLine($"skip {path}: a copy for that name and place already exists"); continue; }
            ReportUnsupported(report, s);
            var mats = s.sharedMaterials.Select(m => PortalMatCopy(m, matFolder, copies)).ToArray();
            if (!mats.Any(m => m)) { report.AppendLine($"skip {s.name}: no slot can be cut"); if (!puppet) taken.Remove(copyName); continue; }
            if (!puppet && copyName != s.name) report.AppendLine($"{path}: another skin is already called '{s.name}', so its copy is '{copyName}'");
            AlignSdf(s, mats, root.transform, sdf, report);
            add.Add((s, mats, copyName));
        }
        // bones: reuse copies that exist (same path under the copied hips), add the rest with their constraints
        int newBones = 0; var unanchored = new HashSet<string>();
        foreach (var exit in exits)
        {
            var flip = exit.Find("Flip"); var frameB = Frame(exit); var exitCopies = exit.Find("Copy");
            var hipsCopy = flip.Find(hips.name);
            var bmap = new Dictionary<Transform, Transform>();
            foreach (var (s, mats, copyName) in add.Where(p => p.copyName != null))
            {
                var bones = s.bones.Select(b => { if (!b) return flip; var x = CopyBone(b, root.transform, hips, hipsCopy, bmap, ref newBones); if (!x) unanchored.Add(s.name); return x ? x : flip; }).ToArray();
                var cgo = Child(exitCopies, copyName).gameObject;
                cgo.SetActive(s.gameObject.activeSelf);
                var c = cgo.AddComponent<SkinnedMeshRenderer>();
                EditorUtility.CopySerialized(s, c);
                c.sharedMesh = s.sharedMesh;
                c.enabled = s.enabled && ActiveUnder(s.transform.parent, root.transform);
                c.bones = bones;
                for (int i = 0; i < s.sharedMesh.blendShapeCount; i++) c.SetBlendShapeWeight(i, s.GetBlendShapeWeight(i));
                Setup(c, mats.Select(m => m ? CopyVariant(m) : Nothing()).ToArray(), frameB, hipsCopy);
            }
        }
        foreach (var (s, mats, _) in add)
        {
            Setup(s, mats.Select((m, i) => m ? m : s.sharedMaterials[i]).ToArray(), frameA, hips);
            EditorUtility.SetDirty(s);
        }
        report.AppendLine($"added {add.Count} bodies on {exits.Count} exit(s): {string.Join(", ", add.Select(a => a.skin.name + (a.skin.gameObject.activeInHierarchy && a.skin.enabled ? "" : " (off)")))}; {newBones} new copied bones" + (unanchored.Count > 0 ? $"; NO ANCHOR for some bones of {string.Join(", ", unanchored)} (they stay at the portal)" : ""));
        report.AppendLine(PortalGuides.LinkFace(root));
        report.AppendLine(PortalSwaps.Apply(root, matFolder, swapFolder));
        AssetDatabase.SaveAssets();
        return report.ToString();
    }

    // the copy body needs its own materials: same look, but outside the ring it is hidden (the wearer is shown there)
    static readonly Dictionary<Material, Material> copyVariants = new Dictionary<Material, Material>();

    public static Material CopyVariant(Material wearer)
    {
        if (copyVariants.TryGetValue(wearer, out var v) && v) return v;
        var src = AssetDatabase.GetAssetPath(wearer);
        var folder = System.IO.Path.GetDirectoryName(src).Replace('\\', '/') + "/Copy";
        var path = $"{folder}/{System.IO.Path.GetFileName(src)}";
        var backend = PortalShaders.ForInstall(wearer);
        v = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (!PortalShaders.CopyForInstall(backend, wearer, src, path, v)) return Nothing();
        if (!v) v = AssetDatabase.LoadAssetAtPath<Material>(path);
        backend.MakeCopyVariant(wearer, v, atBuild: false);
        return copyVariants[wearer] = v;
    }

    // fix-up for a rig built before copy variants existed
    public static int SplitCopyMaterials(GameObject root)
    {
        int n = 0;
        foreach (var r in root.transform.Find($"{RigName}/PortalB/Copy").GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            r.sharedMaterials = r.sharedMaterials.Select(m => m && m != Nothing() && !AssetDatabase.GetAssetPath(m).Contains("/Copy/") ? CopyVariant(m) : m).ToArray();
            EditorUtility.SetDirty(r); n++;
        }
        AssetDatabase.SaveAssets();
        return n;
    }

    static Material nothing;
    public static Material Nothing()
    {
        if (nothing) return nothing;
        string path = PortalPaths.Shared + "/PortalNothing.mat";
        nothing = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (!nothing) { PortalPaths.Ensure(PortalPaths.Shared); nothing = new Material(Shader.Find("PortalLab/Nothing")); AssetDatabase.CreateAsset(nothing, path); }
        return nothing;
    }

    public static Bounds Bounds() => new Bounds(new Vector3(0, 0, D), Vector3.one * BoundsSize);

    // Poiyomi SDF face shading (_LightingMode 8) reads its forward / left directions in object space, which for a skinned
    // mesh is its root bone. The portal body's root bone becomes the frame, which (portal off) rides your head turned like the
    // avatar root at install (PortalMenu.Follow). So the portal copy of the material gets the original directions re-expressed
    // in that space: while the portal is off the face is shaded as before install in the install pose, and the shading then
    // turns with the head (before install it turned with the mesh's own root bone). skin = the wearer with its ORIGINAL root bone.
    // done: portal material -> the rotation it got (a material shared by skins with differently turned root bones keeps the
    // first and is reported).
    public static void AlignSdf(SkinnedMeshRenderer skin, Material[] portalMats, Transform root, Dictionary<Material, Quaternion> done, StringBuilder report)
    {
        var space = skin.rootBone ? skin.rootBone : skin.transform;
        var q = Quaternion.Inverse(root.rotation) * space.rotation;
        foreach (var m in portalMats.Where(m => m && PortalPoiyomi.SdfFace(m)).Distinct())
        {
            if (done.TryGetValue(m, out var first))
            {
                if (Quaternion.Angle(first, q) > 0.5f) report.AppendLine($"WARNING {skin.name}: material {m.name} is shared with a mesh whose root bone is turned differently; its SDF face shading follows the first one");
                continue;
            }
            done[m] = q;
            if (Quaternion.Angle(q, Quaternion.identity) < 0.01f) continue;
            foreach (var prop in PortalPoiyomi.SdfDirections)
            {
                var v = m.GetVector(prop);
                var r = q * new Vector3(v.x, v.y, v.z);
                m.SetVector(prop, new Vector4(r.x, r.y, r.z, v.w));
            }
            EditorUtility.SetDirty(m);
            report.AppendLine($"{skin.name}: SDF face directions of {m.name} turned into the portal frame's space");
        }
    }

    internal static void Setup(SkinnedMeshRenderer r, Material[] mats, Transform frame, Transform probe)
    {
        r.sharedMaterials = mats;
        r.rootBone = frame;
        r.probeAnchor = probe;
        r.updateWhenOffscreen = true;    // the frame can be metres away from the body (only your own client honours this)
        r.localBounds = Bounds();
    }

    static Transform Portal(Transform rig, string name, Transform hand)
    {
        var p = Child(rig, name);
        // placement: follows the hand while placing, frozen in the world otherwise (the menu animates FreezeToWorld)
        var c = Add<VRCParentConstraint>(p, false);
        Source(c, hand);
        c.FreezeToWorld = true;
        var ring = new GameObject("Ring", typeof(MeshFilter), typeof(MeshRenderer));
        ring.GetComponent<MeshFilter>().sharedMesh = PortalRing.Mesh();
        ring.transform.SetParent(p, false);
        // A = cyan, B = orange, so you can tell them apart
        // material is an asset with the level gauge (PortalGuides); in-scene materials may not survive the upload
        ring.GetComponent<Renderer>().sharedMaterial = PortalGuides.RingMat(name);
        return p;
    }

    static T Add<T>(Transform t, bool local) where T : VRCConstraintBase
    {
        var c = t.gameObject.AddComponent<T>();
        c.GlobalWeight = 1; c.SolveInLocalSpace = local; c.Locked = true; c.RebakeOffsetsWhenUnfrozen = false; c.FreezeToWorld = false; c.IsActive = true;
        return c;
    }

    static void Source(VRCConstraintBase c, Transform src) => c.Sources.Add(new VRCConstraintSource(src, 1f, Vector3.zero, Vector3.zero));

    static Transform Child(Transform p, string n) { var t = new GameObject(n).transform; t.SetParent(p, false); return t; }

    static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        var parent = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(path));
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
}
