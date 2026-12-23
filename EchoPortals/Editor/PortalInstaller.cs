using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

// Echo Portals: one-click install / remove on any humanoid avatar.
// Install records everything it changes outside its own rig (renderer materials / root bones / bounds, Full Controller
// controllers) in <work>/install-record.json, so Remove puts the avatar back exactly as it was.
public static class PortalInstaller
{
    public const string WorkRoot = PortalPaths.Generated;

    [Serializable] class SkinRecord { public string path; public string[] mats; public string rootBone; public string probe; public bool explicitAnchors, rootIsAvatar, probeIsAvatar; public bool offscreen; public Vector3 boundsCenter, boundsSize; }
    [Serializable] class ControllerRecord { public string path; public int component; public int slot; public string controller; }
    [Serializable] class InstallRecord { public string avatar; public List<SkinRecord> skins = new List<SkinRecord>(); public List<ControllerRecord> controllers = new List<ControllerRecord>(); }

    static GameObject Selected()
    {
        var go = Selection.activeGameObject;
        var d = go ? go.GetComponentInParent<VRCAvatarDescriptor>(true) : null;
        return d ? d.gameObject : null;
    }

    public static string WorkFolder(GameObject root) => $"{WorkRoot}/{Safe(root.name)}";

    [MenuItem("Tools/Echo Portals/Install on selected avatar")]
    static void InstallMenu()
    {
        var root = Selected();
        if (!root) { EditorUtility.DisplayDialog("Echo Portals", "Select your avatar (the object with the VRC Avatar Descriptor) first.", "OK"); return; }
        try
        {
            var report = Install(root);
            Debug.Log(report);
            var warnings = string.Join("\n\n", report.Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("WARNING")));
            EditorUtility.DisplayDialog("Echo Portals", "Installed. Menu: Portal." + (warnings.Length > 0 ? "\n\n" + warnings : ""), "OK");
        }
        catch (Exception e) { Debug.LogError("[Echo Portals] " + e); EditorUtility.DisplayDialog("Echo Portals", e.Message, "OK"); }
    }

    [MenuItem("Tools/Echo Portals/Remove from selected avatar")]
    static void RemoveMenu()
    {
        var root = Selected();
        if (!root) return;
        Debug.Log(Remove(root));
    }

    [MenuItem("Tools/Echo Portals/Add another orange exit")]
    static void AddExitMenu()
    {
        var root = Selected();
        var rig = root ? root.transform.Find(PortalBuilder.RigName) : null;
        if (!rig) { EditorUtility.DisplayDialog("Echo Portals", "Select an avatar that has Echo Portals installed.", "OK"); return; }
        int n = PortalExits.All(rig).Count + 1;
        if (n > PortalExits.Max) { EditorUtility.DisplayDialog("Echo Portals", $"{PortalExits.Max} orange exits is the most (each one is a full body copy).", "OK"); return; }
        if (PortalExits.BodyCopies(rig) + 1 > PortalExits.MaxCopies) { EditorUtility.DisplayDialog("Echo Portals", $"No room: {PortalExits.MaxCopies} body copies in all is the most (each orange exit is one, the clone is two, full portaling is one). Tools > Echo Portals > Planner shows what fits.", "OK"); return; }
        try { var f = PortalPlanner.Folders(root, rig); Debug.Log("[Echo Portals] " + PortalExits.Add(root, n, f.clips, f.mats, f.swaps)); EditorUtility.DisplayDialog("Echo Portals", $"Orange exit {n} added. Menu: Portal > Place B{n}.", "OK"); }
        catch (Exception e) { Debug.LogError("[Echo Portals] " + e); EditorUtility.DisplayDialog("Echo Portals", e.Message, "OK"); }
        UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(root.scene);
    }

    [MenuItem("Tools/Echo Portals/Add a clone with its own portals")]
    static void AddCloneMenu()
    {
        var root = Selected();
        var rig = root ? root.transform.Find(PortalBuilder.RigName) : null;
        if (!rig) { EditorUtility.DisplayDialog("Echo Portals", "Select an avatar that has Echo Portals installed.", "OK"); return; }
        if (rig.Find("Clone1")) { EditorUtility.DisplayDialog("Echo Portals", $"{PortalClone.Max} clone is the most (each one is two full body copies).", "OK"); return; }
        if (PortalExits.BodyCopies(rig) + 2 > PortalExits.MaxCopies) { EditorUtility.DisplayDialog("Echo Portals", $"No room: {PortalExits.MaxCopies} body copies in all is the most (each orange exit is one, the clone is two, full portaling is one). Use Tools > Echo Portals > Planner to drop an orange exit first.", "OK"); return; }
        try { var f = PortalPlanner.Folders(root, rig); Debug.Log("[Echo Portals] " + PortalClone.Add(root, 1, f.clips, f.mats, f.swaps)); EditorUtility.DisplayDialog("Echo Portals", "Clone added. Menu: Portal > Clone 1.", "OK"); }
        catch (Exception e) { Debug.LogError("[Echo Portals] " + e); EditorUtility.DisplayDialog("Echo Portals", e.Message, "OK"); }
        UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(root.scene);
    }

    [MenuItem("Tools/Echo Portals/Add full portaling (the way back too)")]
    static void AddFullMenu()
    {
        var root = Selected();
        var rig = root ? root.transform.Find(PortalBuilder.RigName) : null;
        if (!rig) { EditorUtility.DisplayDialog("Echo Portals", "Select an avatar that has Echo Portals installed.", "OK"); return; }
        if (PortalFull.Installed(rig)) { EditorUtility.DisplayDialog("Echo Portals", "Full portaling is already on this avatar.", "OK"); return; }
        if (PortalExits.BodyCopies(rig) + 1 > PortalExits.MaxCopies) { EditorUtility.DisplayDialog("Echo Portals", $"No room: {PortalExits.MaxCopies} body copies in all is the most (each orange exit is one, the clone is two, full portaling is one). Use Tools > Echo Portals > Planner to drop an orange exit first.", "OK"); return; }
        try { var f = PortalPlanner.Folders(root, rig); Debug.Log("[Echo Portals] " + PortalFull.Add(root, f.clips, f.mats, f.swaps)); EditorUtility.DisplayDialog("Echo Portals", "Full portaling added. Menu: Portal > Full portaling.\nOne ring at a time: while something of yours is in orange, blue doesn't cut you.", "OK"); }
        catch (Exception e) { Debug.LogError("[Echo Portals] " + e); EditorUtility.DisplayDialog("Echo Portals", e.Message, "OK"); }
        UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(root.scene);
    }

    [MenuItem("Tools/Echo Portals/Check selected avatar (play mode)")]
    static void CheckMenu()
    {
        var root = Selected();
        if (!root || !EditorApplication.isPlaying)
        {
            var warning = root && root.transform.Find(PortalBuilder.RigName) ? PortalCheck.AaoWarning(root) : null;
            EditorUtility.DisplayDialog("Echo Portals", (warning != null ? warning + "\n\n" : "") + "Enter play mode (so VRCFury builds the avatar), then select it.", "OK");
            return;
        }
        Debug.Log("[Echo Portals] check\n" + PortalCheck.Run(root));
    }

    // bones the rig, the hand placement and the window use
    static readonly HumanBodyBones[] Needed =
    {
        HumanBodyBones.Hips, HumanBodyBones.Chest, HumanBodyBones.Head, HumanBodyBones.LeftHand, HumanBodyBones.RightHand,
        HumanBodyBones.LeftIndexProximal, HumanBodyBones.LeftMiddleProximal, HumanBodyBones.LeftLittleProximal,
        HumanBodyBones.RightIndexProximal, HumanBodyBones.RightMiddleProximal, HumanBodyBones.RightLittleProximal,
    };

    public static string Install(GameObject root)
    {
        var anim = root.GetComponent<Animator>();
        if (!anim || !anim.isHuman) throw new Exception("the avatar needs a humanoid Animator");
        if (Type.GetType("VF.Model.VRCFury, VRCFury") == null) throw new Exception("VRCFury isn't installed in this project");
        if (root.transform.Find(PortalBuilder.RigName)) throw new Exception("Echo Portals is already installed on this avatar");
        var missing = Needed.Where(b => !anim.GetBoneTransform(b)).ToArray();
        if (missing.Length > 0) throw new Exception("the avatar's humanoid rig needs these bones mapped (Rig tab of the model's import settings): " + string.Join(", ", missing));
        // a Poiyomi body that 0.2.5 and older cut but Thry can't lock: refuse before anything changes (never leave it uncut in silence)
        // (only skins the builder can make portal bodies: not EditorOnly, not without a mesh, not SPS toys)
        var cant = PortalBuilder.BodySkins(root).SelectMany(s => s.sharedMaterials).Where(m => m).Distinct()
            .Select(PortalPoiyomi.CantLock).Where(w => w != null).ToList();
        if (cant.Count > 0) throw new Exception(string.Join("; ", cant.Take(6)) + (cant.Count > 6 ? $" (+{cant.Count - 6} more)" : ""));
        var work = WorkFolder(root);
        PortalThry.ValidateIfPresent();
        var record = new InstallRecord { avatar = root.name };

        foreach (var s in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            record.skins.Add(new SkinRecord
            {
                path = AnimationUtility.CalculateTransformPath(s.transform, root.transform),
                mats = s.sharedMaterials.Select(Ref).ToArray(),
                rootBone = s.rootBone ? AnimationUtility.CalculateTransformPath(s.rootBone, root.transform) : null,
                explicitAnchors = true, rootIsAvatar = s.rootBone == root.transform, probeIsAvatar = s.probeAnchor == root.transform,
                probe = s.probeAnchor ? AnimationUtility.CalculateTransformPath(s.probeAnchor, root.transform) : null,
                offscreen = s.updateWhenOffscreen, boundsCenter = s.localBounds.center, boundsSize = s.localBounds.size,
            });
        foreach (var (comp, index, slot, ctrl) in FullControllers(root))
            record.controllers.Add(new ControllerRecord { path = AnimationUtility.CalculateTransformPath(comp.transform, root.transform), component = index, slot = slot, controller = Ref(ctrl) });
        Save(work, record);   // saved first: a failed install can still be removed

        var log = new System.Text.StringBuilder();
        log.AppendLine(PortalBuilder.Build(root, work + "/Mats"));
        log.AppendLine(PortalMenu.Add(root, work + "/Clips"));
        log.AppendLine(PortalGuides.ArrowsToggle(root, work + "/Clips"));
        log.AppendLine(PortalPlacement.Apply(root, 0.12f, work + "/Clips"));
        log.AppendLine(PortalWindow.Build(root));
        log.AppendLine(PortalCloneView.Build(root, work + "/Clips"));
        log.AppendLine(PortalDirection.Apply(root, work + "/Clips"));
        log.AppendLine(PortalSize.Apply(root, work + "/Clips"));
        EditorUtility.SetDirty(root);
        UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(root.scene);
        AssetDatabase.SaveAssets();
        foreach (var w in log.ToString().Split('\n').Select(l => l.Trim()).Where(l => l.StartsWith("WARNING"))) Debug.LogWarning("[Echo Portals] " + w);
        return "[Echo Portals] installed on " + root.name + "\n" + log;
    }

    static (Transform bone, Transform probe) Anchors(Transform root, SkinnedMeshRenderer s, SkinRecord r)
    {
        // Old JSON wrote both null and the avatar root as "". Only trust a matching prefab source.
        var source = r.explicitAnchors ? null : PrefabUtility.GetCorrespondingObjectFromSource(s);
        var original = source ? PrefabUtility.GetCorrespondingObjectFromSource(root) : null;
        Transform Resolve(string path, bool avatar, Transform prefab) => !string.IsNullOrEmpty(path) ? root.Find(path)
            : avatar || original && prefab == original ? root : null;
        return (Resolve(r.rootBone, r.rootIsAvatar, source ? source.rootBone : null),
                Resolve(r.probe, r.probeIsAvatar, source ? source.probeAnchor : null));
    }

    // For a build: the original only where the slot still has Echo's install copy (its exit copy has the same name).
    // A material you set later stays, also a duplicate of Echo's.
    static Material[] BuildMaterials(SkinnedMeshRenderer s, SkinRecord r, List<(Transform container, SkinnedMeshRenderer wearer, SkinnedMeshRenderer copy)> copies)
    {
        var mats = s.sharedMaterials;
        var paired = copies.Where(c => c.wearer == s).Select(c => c.copy.sharedMaterials).ToList();
        bool Installed(int i) => !mats[i] || AssetDatabase.GetAssetPath(mats[i]).StartsWith(WorkRoot + "/", StringComparison.Ordinal) &&
            (paired.Count == 0 || paired.Any(c => i < c.Length && c[i] && c[i].name == mats[i].name));
        for (int i = 0; i < mats.Length && i < (r?.mats?.Length ?? 0); i++)
            if (Installed(i) && Load<Material>(r.mats[i]) is Material saved && saved) mats[i] = saved;
        return mats;
    }

    static Material[] Materials(SkinnedMeshRenderer s, SkinRecord r)
    {
        var mats = s.sharedMaterials;
        if (r?.mats == null) return mats;
        if (mats.Length < r.mats.Length) Array.Resize(ref mats, r.mats.Length);
        for (int i = 0; i < r.mats.Length; i++)
        {
            var saved = Load<Material>(r.mats[i]);
            if (saved) mats[i] = saved; // keep later assignments, including new slots and deleted originals
        }
        return mats;
    }

    static void Restore(Transform root, SkinnedMeshRenderer s, SkinRecord r, Material[] mats = null)
    {
        (s.rootBone, s.probeAnchor) = Anchors(root, s, r);
        s.updateWhenOffscreen = r.offscreen; s.localBounds = new Bounds(r.boundsCenter, r.boundsSize);
        s.sharedMaterials = mats ?? Materials(s, r);
    }

    static bool CopyName(string path, string name)
    {
        if (string.IsNullOrEmpty(path)) return false;
        int i = path.LastIndexOf('/');
        var leaf = path.Substring(i + 1);
        return name == leaf || name == $"{leaf} ({(i < 0 ? "root" : path.Substring(0, i).Replace("/", " - "))})";
    }

    // The avatar's own record first. Its toggle clip only helps after a rename (avatars can share clips).
    static string RecordFile(GameObject avatar)
    {
        var file = $"{WorkRoot}/{Safe(avatar.name.Replace("(Clone)", "").Trim())}/install-record.json";
        var on = System.IO.File.Exists(file) ? null : PortalMenu.ToggleClip(avatar, "Portal/Portal On");
        return on ? System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(on))) + "/install-record.json" : file;
    }

    static List<SkinRecord> SkinRecords(GameObject avatar)
    {
        var records = new List<SkinRecord>();
        try
        {
            var file = RecordFile(avatar);
            if (System.IO.File.Exists(file)) records = JsonUtility.FromJson<InstallRecord>(System.IO.File.ReadAllText(file)).skins ?? records;
        }
        catch (Exception) { }
        return records;
    }

    static List<SkinnedMeshRenderer> WholeCandidates(Transform root, Transform rig)
    {
        var wearers = PortalBuilder.Wearers(root, rig);
        if (PortalRootBones.Marked(rig)) wearers.RemoveAll(w => PortalBuilder.EchoPuppet(w.transform, root));
        return wearers;
    }

    static Dictionary<SkinnedMeshRenderer, SkinRecord> WholeRecords(GameObject avatar, Transform rig,
        out List<(Transform container, SkinnedMeshRenderer wearer, SkinnedMeshRenderer copy)> retire)
    {
        retire = new();
        var rows = new Dictionary<SkinnedMeshRenderer, SkinRecord>();
        var root = avatar.transform;
        var wearers = WholeCandidates(root, rig);
        var whole = wearers.Where(PortalBuilder.Whole).ToList();
        var containers = PortalExits.Copies(rig);
        bool Orphan(SkinnedMeshRenderer c) => PortalBuilder.Whole(c) && !wearers.Any(w => w.sharedMesh == c.sharedMesh);
        if (whole.Count == 0 && !containers.Any(t => t.GetComponentsInChildren<SkinnedMeshRenderer>(true).Any(Orphan))) return rows;
        var records = SkinRecords(avatar);
        var copies = retire;
        foreach (var container in containers)
        {
            var pairs = PortalBuilder.CopyPairs(container, wearers, root);
            foreach (var p in pairs) if (whole.Contains(p.Key)) copies.Add((container, p.Key, p.Value));
            // A rename loses the path. Only a unique spare copy can tell us the old name.
            var free = container.GetComponentsInChildren<SkinnedMeshRenderer>(true).Except(pairs.Values).ToList();
            var missing = whole.Where(w => !pairs.ContainsKey(w)).ToLookup(w => w.sharedMesh);
            foreach (var g in free.GroupBy(c => c.sharedMesh))
            {
                var owner = g.Count() == 1 && missing[g.Key].Count() == 1 ? missing[g.Key].First() : null;
                foreach (var c in g.Where(c => Orphan(c) || whole.Any(w => w.sharedMesh == c.sharedMesh)))
                    copies.Add((container, owner, c));
            }
        }
        foreach (var s in whole)
        {
            var path = AnimationUtility.CalculateTransformPath(s.transform, root);
            rows[s] = null;
            try
            {
                rows[s] = records.SingleOrDefault(r => r.path == path)
                    ?? records.SingleOrDefault(r => copies.Any(n => n.wearer == s && CopyName(r.path, n.copy.name)));
            }
            catch (Exception) { } // ambiguous or damaged record
        }
        return rows;
    }

    internal static Dictionary<SkinnedMeshRenderer, (Transform pivot, Material[] mats)> PreviewWhole(Transform rig)
    {
        var root = rig.parent;
        var preview = new Dictionary<SkinnedMeshRenderer, (Transform, Material[])>();
        foreach (var pair in WholeRecords(root.gameObject, rig, out var copies))
        {
            var s = pair.Key;
            var row = pair.Value;
            preview[s] = default;
            if (row == null) continue;
            try
            {
                var bone = Anchors(root, s, row).bone;
                if (bone ? bone.IsChildOf(rig) || !PortalRigid.Unique(bone, root) : !string.IsNullOrEmpty(row.rootBone)) continue;
                preview[s] = (bone ? bone : s.transform, BuildMaterials(s, row, copies));
            }
            catch (Exception) { }
        }
        return preview;
    }

    static void Retire(Transform container, List<SkinnedMeshRenderer> hide)
    {
        if (hide.Count == 0) return;
        foreach (var c in hide)
        {
            c.gameObject.SetActive(false); c.forceRenderingOff = true;
            c.sharedMesh = null; c.rootBone = null; c.sharedMaterials = Array.Empty<Material>();
        }
        try { PortalGuides.Unlink(container, hide, false); }
        catch (Exception e) { Debug.LogWarning("[Portal] Could not clear old face links: " + e.Message); }
    }

    const string Anchor = @"(?:OCEchoRig{0})?(Echo(?:0[1-9]|10|Live))_Anchor{0}\1_PuppetAnchor";
    static readonly Regex PuppetRow = new Regex(@"\A" + string.Format(Anchor, "/") + @"/Puppet(?:/|\z)");
    static readonly Regex PuppetName = new Regex(@" \(" + string.Format(Anchor, " - ") + @" - Puppet(?: - .*)?\)\z");
    static readonly Regex PuppetRoot = new Regex(@"\APuppet \(" + string.Format(Anchor, " - ") + @"\)\z");

    // Pair first, exactly as on older rigs. Only look at names for leftover copies.
    internal static HashSet<SkinnedMeshRenderer> RetirePuppets(Transform rig, List<Transform> containers,
        Dictionary<SkinnedMeshRenderer, List<SkinnedMeshRenderer>> pairs)
    {
        var root = rig.parent;
        var paired = new HashSet<SkinnedMeshRenderer>(pairs.Values.SelectMany(cs => cs));
        var retired = new HashSet<SkinnedMeshRenderer>();
        var clones = pairs.Keys.Where(w => PortalBuilder.EchoPuppet(w.transform, root)).ToList();
        var wearers = pairs.Keys.Except(clones).ToList();
        foreach (var w in clones)
        {
            retired.UnionWith(pairs[w]);
            pairs[w].Clear();
        }
        var uncertain = new HashSet<string>();
        List<SkinRecord> rows = null;
        foreach (var container in containers)
        {
            var copies = container.Cast<Transform>().Select(PortalBuilder.CopySkin).Where(c => c).ToList();
            // A missing marker can let a puppet claim the wearer's only plain copy.
            // Fill a gap in this container only, leaving every existing wearer pair intact.
            foreach (var c in copies.Where(c => retired.Contains(c) && c.sharedMesh))
            {
                var wearer = wearers.FirstOrDefault(w => w.name == c.name && w.sharedMesh == c.sharedMesh &&
                    !pairs[w].Any(other => other.transform.IsChildOf(container)));
                if (!wearer) continue;
                pairs[wearer].Add(c);
                retired.Remove(c);
            }
            foreach (var c in copies.Where(c => !paired.Contains(c)))
            {
                rows ??= SkinRecords(root.gameObject);
                if (OrphanPuppet(c, copies, root, rig, rows, clones, uncertain)) retired.Add(c);
            }
            Retire(container, copies.Where(retired.Contains).ToList());
        }
        if (retired.Count > 0) Debug.Log($"[Portal] Ignored {retired.Count} old copies of Echo Easy puppets on this build.");
        foreach (var name in uncertain)
            Debug.LogWarning($"[Portal] Kept '{name}' because its original owner is unclear. Remove Echo Portals, then install it again.");
        return retired;
    }

    static bool OrphanPuppet(SkinnedMeshRenderer copy, List<SkinnedMeshRenderer> copies, Transform root, Transform rig,
        List<SkinRecord> rows, List<SkinnedMeshRenderer> clones, HashSet<string> uncertain)
    {
        var name = copy.name;
        bool qualified = PuppetName.IsMatch(name) || PuppetRoot.IsMatch(name);
        bool Clone(SkinRecord r) => PuppetRow.IsMatch(r.path);
        string Leaf(SkinRecord r) => r.path.Substring(r.path.LastIndexOf('/') + 1);
        var group = rows.Where(r => r?.path != null && r.mats?.Length != 0 && Leaf(r) == name).ToList();
        if (!qualified && !group.Any(Clone) && !(rows.Count == 0 && clones.Any(w => w.name == name))) return false;

        // Protect literal names and real paths that flatten to the same string.
        var real = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && !PortalBuilder.EchoPuppet(s.transform, root)).ToList();
        bool collision = real.Any(s => PortalBuilder.QualifiedName(s.transform, root) == name) ||
            rows.Any(r => r?.path != null && !Clone(r) && CopyName(r.path, name) && !group.Contains(r));
        if (qualified) return !collision && !real.Any(s => s.name == name) && !group.Any(r => !Clone(r));

        // The record includes skipped skins. A lone row cannot prove the copy
        // predates AddBodies. Require a later qualification and account for every
        // possible wearer of the plain name, without changing any recorded pair.
        string Qualified(SkinRecord r) => name + " (" + (r.path.Contains("/") ?
            r.path.Substring(0, r.path.LastIndexOf('/')).Replace("/", " - ") : "root") + ")";
        var names = copies.Select(c => c.name).ToList();
        if (group.Any(Clone) && group.Where(Clone).All(r => names.Contains(Qualified(r)))) return false;
        bool Proven()
        {
            if (collision || rows.Any(r => r?.path == null || r.mats == null) || group.Count < 2 ||
                !Clone(group[0]) || names.Contains(Qualified(group[0])) || names.Count(n => n == name) != 1 ||
                group.Select(Qualified).Distinct().Count() != group.Count) return false;
            var owners = real.Where(s => s.name == name).Select(s => PortalBuilder.QualifiedName(s.transform, root)).ToList();
            int index = names.IndexOf(name), first = index;
            foreach (var row in group.Skip(1))
            {
                var q = Qualified(row);
                int next = names.IndexOf(q);
                if (next < 0 && Clone(row)) continue;
                if (next <= index || names.Count(n => n == q) != 1 || rows.Any(r => Leaf(r) == q) || real.Any(s => s.name == q)) return false;
                if (!Clone(row)) owners.Remove(q);
                index = next;
            }
            return index > first && owners.Count == 0;
        }
        if (Proven()) return true;
        uncertain.Add(name);
        return false;
    }

    internal static void RestoreWhole(GameObject avatar, Transform rig)
    {
        var root = avatar.transform;
        var rows = WholeRecords(avatar, rig, out var retire);
        var whole = new List<SkinnedMeshRenderer>();
        var candidates = rows.Keys.ToList();
        if (rows.Count > 0 && rows.Count == WholeCandidates(root, rig).Count)
        {
            var selected = new HashSet<Renderer>(PortalRigid.Selected(rig));
            var keep = candidates.Where(s => !selected.Contains(s)).ToList();
            if (keep.Count > 0) Debug.LogWarning("[Portal] Kept the only available portal bodies (parts without bones): " +
                string.Join(", ", keep.Select(s => AnimationUtility.CalculateTransformPath(s.transform, root))));
            candidates.RemoveAll(s => !selected.Contains(s));
            if (candidates.Count == 0) return;
        }
        foreach (var s in candidates)
        {
            var path = AnimationUtility.CalculateTransformPath(s.transform, root);
            var mats = BuildMaterials(s, rows[s], retire).Select(m => PortalSwapBuild.UncutOrKeep(m, path)).ToArray();
            if (rows[s] != null) Restore(root, s, rows[s], mats);
            else
            {
                s.rootBone = null;
                s.sharedMaterials = mats;
                Debug.LogWarning($"[Portal] Echo has no install record for '{path}'. If it's in the wrong place, set its Root Bone again (Skinned Mesh Renderer), then build again.");
            }
            whole.Add(s);
        }
        var kept = rows.Keys.Except(whole).ToList();
        foreach (var entry in retire.GroupBy(x => x.container))
        {
            var hide = entry.Where(p => p.wearer ? !kept.Contains(p.wearer) :
                !kept.Any(s => s.sharedMesh == p.copy.sharedMesh)).Select(p => p.copy).ToList();
            Retire(entry.Key, hide);
        }
        if (whole.Count > 0) Debug.LogWarning("[Portal] " + PortalRigid.Help + " Left whole by default: " +
            string.Join(", ", whole.Select(s => AnimationUtility.CalculateTransformPath(s.transform, root))));
    }

    public static string Remove(GameObject root)
    {
        var work = WorkFolder(root);
        var path = work + "/install-record.json";
        var text = System.IO.File.Exists(path) ? System.IO.File.ReadAllText(path) : null;
        int skins = 0, ctrls = 0;
        if (text != null)
        {
            var record = JsonUtility.FromJson<InstallRecord>(text);
            foreach (var r in record.skins)
            {
                var t = root.transform.Find(r.path); var s = t ? t.GetComponent<SkinnedMeshRenderer>() : null;
                if (!s) continue;
                Restore(root.transform, s, r);
                EditorUtility.SetDirty(s); skins++;
            }
            var list = FullControllers(root).ToList();
            foreach (var c in record.controllers)
            {
                var hit = list.FirstOrDefault(x => AnimationUtility.CalculateTransformPath(x.comp.transform, root.transform) == c.path && x.index == c.component && x.slot == c.slot);
                if (hit.comp == null) continue;
                var ctrl = Load<RuntimeAnimatorController>(c.controller);
                var so = new SerializedObject(hit.comp);
                var wrap = so.FindProperty("content").FindPropertyRelative("controllers").GetArrayElementAtIndex(c.slot).FindPropertyRelative("controller");
                wrap.FindPropertyRelative("objRef").objectReferenceValue = ctrl;
                var p = AssetDatabase.GetAssetPath(ctrl);
                wrap.FindPropertyRelative("id").stringValue = AssetDatabase.AssetPathToGUID(p) + "|" + p;
                so.ApplyModifiedPropertiesWithoutUndo(); ctrls++;
            }
        }
        var rig = root.transform.Find(PortalBuilder.RigName);
        if (rig) UnityEngine.Object.DestroyImmediate(rig.gameObject);
        UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(root.scene);
        return $"[Echo Portals] removed from {root.name}: rig deleted, {skins} renderers and {ctrls} controllers restored" + (text == null ? " (no install record found: renderers NOT restored)" : "") +
               $". Generated files stay in {work} (delete the folder yourself if you don't reinstall).";
    }

    static IEnumerable<(Component comp, int index, int slot, RuntimeAnimatorController ctrl)> FullControllers(GameObject root)
    {
        var vfType = Type.GetType("VF.Model.VRCFury, VRCFury");
        if (vfType == null) yield break;
        foreach (var t in root.GetComponentsInChildren<Transform>(true))
        {
            var comps = t.GetComponents(vfType);
            for (int i = 0; i < comps.Length; i++)
            {
                var so = new SerializedObject(comps[i]);
                var content = so.FindProperty("content");
                if (content == null || !content.managedReferenceFullTypename.EndsWith("FullController")) continue;
                var list = content.FindPropertyRelative("controllers");
                for (int k = 0; k < list.arraySize; k++)
                    yield return (comps[i], i, k, list.GetArrayElementAtIndex(k).FindPropertyRelative("controller").FindPropertyRelative("objRef").objectReferenceValue as RuntimeAnimatorController);
            }
        }
    }

    // "guid:localId" so sub-asset materials (e.g. inside an FBX) come back too
    static string Ref(UnityEngine.Object o)
    {
        if (!o) return "";
        return AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string guid, out long id) ? guid + ":" + id : "";
    }

    static T Load<T>(string r) where T : UnityEngine.Object
    {
        if (string.IsNullOrEmpty(r)) return null;
        var parts = r.Split(':');
        var path = AssetDatabase.GUIDToAssetPath(parts[0]);
        if (string.IsNullOrEmpty(path) || parts.Length < 2) return null;
        foreach (var o in AssetDatabase.LoadAllAssetsAtPath(path))
            if (o is T t && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string _, out long id) && id.ToString() == parts[1]) return t;
        // a reimported FBX can renumber its materials: only a single one is sure to be the right one
        if (typeof(T) == typeof(Material) && AssetDatabase.LoadAllAssetsAtPath(path).Count(o => o is Material) != 1) return null;
        return AssetDatabase.LoadAssetAtPath<T>(path);
    }

    static void Save(string work, InstallRecord record)
    {
        EnsureFolder(work);
        System.IO.File.WriteAllText(work + "/install-record.json", JsonUtility.ToJson(record, true));
        AssetDatabase.ImportAsset(work + "/install-record.json");
    }

    static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        var parent = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(path));
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) || ch == '[' || ch == ']' ? '_' : ch));
}
