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
// at portal B. The cut is Poiyomi's point-to-point dissolve in LOCAL space, which follows a skinned renderer's root bone:
// each body's root bone is a frame D metres behind its portal, so one material set serves the wearer and the copy and
// ordinary renderers (root bone near the hips) never reach the cut plane at local z = D.
public static class PortalBuilder
{
    public const float D = 5f;
    public const string RigName = "Portal";
    public const float RingRadius = 0.3f;   // PortalRing mesh radius; the cut stops here

    // a portal's cut frame: directly under the portal, or under its Size wrapper (PortalSize)
    // active in the avatar's own hierarchy, whatever the avatar root itself is (an inactive avatar still gets enabled copies)
    public static bool ActiveUnder(Transform t, Transform root)
    {
        for (; t && t != root; t = t.parent) if (!t.gameObject.activeSelf) return false;
        return true;
    }

    public static Transform Frame(Transform portal) =>
        portal.Find("FrameA") ?? portal.Find("FrameB") ?? portal.Find("Size/FrameA") ?? portal.Find("Size/FrameB");

    public static string Build(GameObject root, string matFolder)
    {
        var report = new StringBuilder();
        var anim = root.GetComponent<Animator>();
        var hips = anim.GetBoneTransform(HumanBodyBones.Hips);
        var rightHand = anim.GetBoneTransform(HumanBodyBones.RightHand);
        var leftHand = anim.GetBoneTransform(HumanBodyBones.LeftHand);
        var chest = anim.GetBoneTransform(HumanBodyBones.Chest);
        if (root.transform.Find(RigName)) throw new InvalidOperationException("portal rig already built");

        // materials: dissolve-capable copies
        EnsureFolder(matFolder);
        var copies = new Dictionary<Material, Material>();
        var ownDissolve = new List<string>();
        Material PortalMat(Material m) => PortalMatCopy(m, matFolder, copies, ownDissolve);

        // hidden skins too (wardrobe that's off by default can be switched on by a menu); EditorOnly never ships
        bool EditorOnly(Transform t) { for (var x = t; x; x = x.parent) if (x.CompareTag("EditorOnly")) return true; return false; }
        var skins = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => s.sharedMesh && !EditorOnly(s.transform)).ToList();
        var portalSkins = new List<(SkinnedMeshRenderer skin, Material[] mats)>();
        var names = new HashSet<string>();
        foreach (var s in skins)
        {
            // copies are found by name (mirror, check, swaps): a second skin with the same name stays a normal, uncut skin
            if (IsSpsPlug(s.transform, root.transform)) { report.AppendLine($"skip {s.name}: SPS toy (VRCFury deforms it at runtime; a copy can't follow)"); continue; }
            if (!names.Add(s.name)) { report.AppendLine($"skip {AnimationUtility.CalculateTransformPath(s.transform, root.transform)}: another skin is already called '{s.name}'"); continue; }
            var mats = s.sharedMaterials.Select(PortalMat).ToArray();
            if (!mats.Any(m => m)) { report.AppendLine($"skip {s.name}: no slot can be cut"); continue; }
            var odd = s.sharedMaterials.Where(m => m && !copies[m]).ToArray();
            if (odd.Length > 0) report.AppendLine($"{s.name}: {odd.Length} slot(s) stay uncut on the wearer and hidden on the copy: " + string.Join(", ", odd.Select(m => m.name)));
            portalSkins.Add((s, mats));
        }
        // nothing to cut (e.g. a lilToon avatar): stop before the rig, so the avatar is left as it was
        if (portalSkins.Count == 0)
        {
            var shaders = skins.SelectMany(s => s.sharedMaterials).Where(m => m).Distinct()
                .GroupBy(m => m.shader ? m.shader.name : "(no shader)").Select(g => $"{g.Key} ({g.Count()})");
            throw new InvalidOperationException("None of this avatar's meshes can be cut, so Echo Portals wasn't installed. The portal " +
                "cut needs Poiyomi (Toon 9.3, free Toon 10, Pro 10 or 11) on the parts that should go through.\n" +
                $"Shaders on this avatar's meshes: {string.Join(", ", shaders)}\n" + report.ToString().Trim());
        }

        // rig
        var rig = Child(root.transform, RigName);
        var portalA = Portal(rig, "PortalA", rightHand);
        var portalB = Portal(rig, "PortalB", leftHand);
        var frameA = Child(portalA, "FrameA"); frameA.localPosition = new Vector3(0, 0, -D);
        var frameB = Child(portalB, "FrameB"); frameB.localPosition = new Vector3(0, 0, -D);
        var inA = Child(portalA, "InA");
        Source(Add<VRCParentConstraint>(inA, false), hips);
        var flip = Child(portalB, "Flip"); flip.localRotation = Quaternion.Euler(0, 180, 0);

        // copied bones: only what the copied skins use, plus their parents up to the hips
        var needed = new HashSet<Transform>();
        foreach (var (s, _) in portalSkins)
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
        foreach (var (s, mats) in portalSkins)
        {
            var cgo = Child(copyRoot, s.name).gameObject;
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
            Setup(s, mats.Select((m, i) => m ? m : s.sharedMaterials[i]).ToArray(), frameA, hips);
        }
        if (extraBones > 0) report.AppendLine($"bones of separate armatures copied: {extraBones}");
        report.AppendLine($"portal skins {portalSkins.Count}: " + string.Join(", ", portalSkins.Select(p => p.skin.name + (p.skin.gameObject.activeInHierarchy && p.skin.enabled ? "" : " (off)"))));
        if (ownDissolve.Count > 0) report.AppendLine(OwnDissolveWarning(ownDissolve));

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

    // Poiyomi has one Dissolve per material and the portal cut is it: the material's own dissolve effect is gone on the portal copy
    public static string OwnDissolveWarning(IEnumerable<string> mats) =>
        "WARNING these materials used Poiyomi's Dissolve for their own effect; the portal cut replaces it on the portal " +
        "parts (Poiyomi has one Dissolve per material): " + string.Join(", ", mats.Distinct());

    // dissolve-capable copy of a body material (null = this slot can't be cut); ownDissolve collects materials whose own
    // Dissolve effect was on (it is replaced by the cut)
    static Material PortalMatCopy(Material m, string matFolder, Dictionary<Material, Material> copies, List<string> ownDissolve = null)
    {
        if (!m) return null;
        if (copies.TryGetValue(m, out var c)) return c;
        c = null;
        string path = AssetDatabase.GenerateUniqueAssetPath($"{matFolder}/{Safe(m.name)}.mat");
        // a material inside a model file (FBX) has no .mat of its own: copy it in memory instead of copying the model file
        var src = AssetDatabase.GetAssetPath(m);
        bool own = src.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);
        if (!own) AssetDatabase.CreateAsset(new Material(m), path);
        if (!own || AssetDatabase.CopyAsset(src, path))
        {
            c = AssetDatabase.LoadAssetAtPath<Material>(path);
            KeepRenameSuffix(m, c);
            if (c.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal)) PortalThry.Unlock(c);
            if (c.HasProperty("_EnableDissolve") && c.HasProperty("_DissolveP2PWorldLocal"))
            {
                if (ownDissolve != null && c.GetFloat("_EnableDissolve") > 0.5f) ownDissolve.Add(m.name);
                Dissolve(c);
            }
            else if (m.shader.name == "Unlit/Color" && (Shader.Find(".poiyomi/Old Versions/10.0/Poiyomi Pro") ?? Shader.Find(".poiyomi/Poiyomi Toon")) != null)
            {
                // e.g. an upper lash on plain Unlit colour can't be cut -> Poiyomi with Shading off (looks the same)
                var col = m.GetColor("_Color"); int q = m.renderQueue;
                c.shader = Shader.Find(".poiyomi/Old Versions/10.0/Poiyomi Pro") ?? Shader.Find(".poiyomi/Poiyomi Toon"); // free Toon fallback
                c.SetColor("_Color", col); c.SetFloat("_ShadingEnabled", 0);
                Dissolve(c); c.renderQueue = q;
            }
            else { AssetDatabase.DeleteAsset(path); c = null; }   // our own just-made copy of something that can't be cut
        }
        copies[m] = c;
        return c;
    }

    // SPS toys (VRCFury Haptic Plug): VRCFury deforms them in their own shader at runtime; a copy can't follow that, so they
    // stay normal skins on the wearer
    static readonly Type SpsPlug = Type.GetType("VF.Component.VRCFuryHapticPlug, VRCFury");
    static bool IsSpsPlug(Transform t, Transform root)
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
    static Transform CopyBone(Transform src, Transform root, Transform hips, Transform hipsCopy, Dictionary<Transform, Transform> map, ref int created)
    {
        if (!src || src == root || !src.IsChildOf(root)) return null;
        if (map.TryGetValue(src, out var done)) return done;
        if (src == hips) return map[src] = hipsCopy;
        if (!src.IsChildOf(hips))
        {
            var twin = hips.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == src.name);
            if (twin) return map[src] = CopyBone(twin, root, hips, hipsCopy, map, ref created);
        }
        var parent = CopyBone(src.parent, root, hips, hipsCopy, map, ref created);
        if (!parent) return null;
        var c = parent.Find(src.name);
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
    // cuttable Poiyomi slot that isn't a portal body yet gets cut materials, copied bones (only the missing ones) and a copy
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
        EnsureFolder(matFolder);
        var copies = new Dictionary<Material, Material>(); var ownDissolve = new List<string>();
        bool EditorOnly(Transform t) { for (var x = t; x; x = x.parent) if (x.CompareTag("EditorOnly")) return true; return false; }
        var taken = new HashSet<string>(copyRoot.Cast<Transform>().Select(t => t.name));
        var add = new List<(SkinnedMeshRenderer skin, Material[] mats)>();
        foreach (var s in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (!s.sharedMesh || s.transform.IsChildOf(rig) || EditorOnly(s.transform) || s.rootBone == frameA) continue;
            if (names != null && !names.Contains(s.name)) continue;
            if (IsSpsPlug(s.transform, root.transform)) { report.AppendLine($"skip {s.name}: SPS toy (VRCFury deforms it at runtime; a copy can't follow)"); continue; }
            if (!taken.Add(s.name)) { report.AppendLine($"skip {s.name}: a copy with that name already exists"); continue; }
            var mats = s.sharedMaterials.Select(m => PortalMatCopy(m, matFolder, copies, ownDissolve)).ToArray();
            if (!mats.Any(m => m)) { report.AppendLine($"skip {s.name}: no slot can be cut"); continue; }
            add.Add((s, mats));
        }
        // bones: reuse copies that exist (same path under the copied hips), add the rest with their constraints
        int newBones = 0; var unanchored = new HashSet<string>();
        foreach (var exit in exits)
        {
            var flip = exit.Find("Flip"); var frameB = Frame(exit); var exitCopies = exit.Find("Copy");
            var hipsCopy = flip.Find(hips.name);
            var bmap = new Dictionary<Transform, Transform>();
            foreach (var (s, mats) in add)
            {
                var bones = s.bones.Select(b => { if (!b) return flip; var x = CopyBone(b, root.transform, hips, hipsCopy, bmap, ref newBones); if (!x) unanchored.Add(s.name); return x ? x : flip; }).ToArray();
                var cgo = Child(exitCopies, s.name).gameObject;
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
        foreach (var (s, mats) in add)
        {
            Setup(s, mats.Select((m, i) => m ? m : s.sharedMaterials[i]).ToArray(), frameA, hips);
            EditorUtility.SetDirty(s);
        }
        report.AppendLine($"added {add.Count} bodies on {exits.Count} exit(s): {string.Join(", ", add.Select(a => a.skin.name + (a.skin.gameObject.activeInHierarchy && a.skin.enabled ? "" : " (off)")))}; {newBones} new copied bones" + (unanchored.Count > 0 ? $"; NO ANCHOR for some bones of {string.Join(", ", unanchored)} (they stay at the portal)" : ""));
        if (ownDissolve.Count > 0) report.AppendLine(OwnDissolveWarning(ownDissolve));
        report.AppendLine(PortalGuides.LinkFace(root));
        report.AppendLine(PortalSwaps.Apply(root, matFolder, swapFolder));
        AssetDatabase.SaveAssets();
        return report.ToString();
    }

    // the copy body needs its own materials: same look, but outside the ring it is hidden (the wearer is shown there)
    static readonly Dictionary<Material, Material> copyVariants = new Dictionary<Material, Material>();
    // Thry names "rename animated" properties <prop>_<suffix>, suffix = tag thry_rename_suffix or else the MATERIAL NAME; the
    // avatar's clips are written for the original name, so a copy called "Eyes 3" would silently break them: pin the suffix.
    public static void KeepRenameSuffix(Material src, Material dst)
    {
        if (!src || !dst) return;
        // a locked source: its renamed properties were made with the suffix Thry recorded at lock time (the material may have
        // been renamed since); unlocking a copy restores them with that one, so relocking must use it too
        var locked = src.shader && src.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal) ? src.GetTag("thry_locked_rename_suffix", false, "") : "";
        var suffix = !string.IsNullOrEmpty(locked) ? locked : src.GetTag("thry_rename_suffix", false, src.name);
        if (dst.GetTag("thry_rename_suffix", false, dst.name) != suffix) { dst.SetOverrideTag("thry_rename_suffix", suffix); EditorUtility.SetDirty(dst); }
    }

    public static Material CopyVariant(Material wearer)
    {
        if (copyVariants.TryGetValue(wearer, out var v) && v) return v;
        var src = AssetDatabase.GetAssetPath(wearer);
        var folder = System.IO.Path.GetDirectoryName(src).Replace('\\', '/') + "/Copy";
        EnsureFolder(folder);
        var path = $"{folder}/{System.IO.Path.GetFileName(src)}";
        v = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (!v)
        {
            AssetDatabase.CopyAsset(src, path);
            v = AssetDatabase.LoadAssetAtPath<Material>(path);
        }
        if (v.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal)) PortalThry.Unlock(v);
        KeepRenameSuffix(wearer, v);
        if (v.HasProperty("_SphericalDissolveInvert")) v.SetFloat("_SphericalDissolveInvert", 1);
        // viewers with shaders blocked get the fallback shader, which ignores the cut: hide the copy body for them
        v.SetOverrideTag("VRCFallback", "Hidden");
        EditorUtility.SetDirty(v);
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

    static void Setup(SkinnedMeshRenderer r, Material[] mats, Transform frame, Transform probe)
    {
        r.sharedMaterials = mats;
        r.rootBone = frame;
        r.probeAnchor = probe;
        r.updateWhenOffscreen = true;    // the frame can be metres away from the body
        r.localBounds = new Bounds(new Vector3(0, 0, D), Vector3.one * 4 * D);
    }

    public static void Dissolve(Material c)
    {
        // the avatar's own dissolve settings (detail noise, softness, waves, masks) would blur the cut: start from defaults
        var shader = c.shader;
        for (int i = 0; i < shader.GetPropertyCount(); i++)
        {
            string n = shader.GetPropertyName(i);
            if (!n.StartsWith("_Dissolve", StringComparison.Ordinal)) continue;
            switch (shader.GetPropertyType(i))
            {
                case UnityEngine.Rendering.ShaderPropertyType.Float:
                case UnityEngine.Rendering.ShaderPropertyType.Range: c.SetFloat(n, shader.GetPropertyDefaultFloatValue(i)); break;
                case UnityEngine.Rendering.ShaderPropertyType.Color: c.SetColor(n, shader.GetPropertyDefaultVectorValue(i)); break;
                case UnityEngine.Rendering.ShaderPropertyType.Vector: c.SetVector(n, shader.GetPropertyDefaultVectorValue(i)); break;
                case UnityEngine.Rendering.ShaderPropertyType.Texture: c.SetTexture(n, null); break;
            }
        }
        c.SetFloat("_EnableDissolve", 1);
        c.EnableKeyword("DISTORT");
        c.SetFloat("_DissolveType", 2);
        c.SetFloat("_DissolveP2PWorldLocal", 0);
        c.SetVector("_DissolveStartPoint", new Vector4(0, 0, D + 1, 0));
        c.SetVector("_DissolveEndPoint", new Vector4(0, 0, D - 1, 0));
        c.SetFloat("_DissolveAlpha", 0.5f);
        if (c.HasProperty("_DissolveP2PEdgeLength")) c.SetFloat("_DissolveP2PEdgeLength", 0.025f);
        // ring-limited cut (build-patched Poiyomi P2P code): a NEGATIVE spherical radius = ring radius; outside it nothing is cut
        if (c.HasProperty("_SphericalDissolveRadius")) c.SetFloat("_SphericalDissolveRadius", -RingRadius);
        c.SetColor("_DissolveEdgeColor", new Color(0.3f, 0.85f, 1f, 1f));
        c.SetFloat("_DissolveEdgeEmission", 5f);
        c.SetColor("_DissolveTextureColor", new Color(1, 1, 1, 0));
        if (c.HasProperty("_DissolveEdgeEnabled"))   // Pro 10/11 edge glow; width is in gradient units (start..end = 2 m)
        {
            c.SetFloat("_DissolveEdgeEnabled", 1);
            c.SetFloat("_DissolveEdgeWidth", 0.012f);
        }
        if (c.HasProperty("_Mode") && c.GetFloat("_Mode") == 0)
        {
            c.SetFloat("_Mode", 1);
            c.SetFloat("_AlphaForceOpaque", 0);
            c.SetFloat("_Cutoff", 0.5f);
            c.renderQueue = 2450;
            c.SetOverrideTag("RenderType", "TransparentCutout");
        }
        else if (c.HasProperty("_AlphaForceOpaque")) c.SetFloat("_AlphaForceOpaque", 0);
        EditorUtility.SetDirty(c);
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
