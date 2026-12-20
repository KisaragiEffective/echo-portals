using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

// Echo Portals: one-click install / remove on any humanoid avatar.
// Install records everything it changes outside its own rig (renderer materials / root bones / bounds, Full Controller
// controllers) in <work>/install-record.json, so Remove puts the avatar back exactly as it was.
public static class PortalInstaller
{
    public const string WorkRoot = PortalPaths.Generated;

    [Serializable] class SkinRecord { public string path; public string[] mats; public string rootBone; public string probe; public bool offscreen; public Vector3 boundsCenter, boundsSize; }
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
        if (!root || !EditorApplication.isPlaying) { EditorUtility.DisplayDialog("Echo Portals", "Enter play mode (so VRCFury builds the avatar), then select it.", "OK"); return; }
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
                s.sharedMaterials = r.mats.Select(Load<Material>).ToArray();
                s.rootBone = r.rootBone == null ? null : root.transform.Find(r.rootBone);
                s.probeAnchor = r.probe == null ? null : root.transform.Find(r.probe);
                s.updateWhenOffscreen = r.offscreen; s.localBounds = new Bounds(r.boundsCenter, r.boundsSize);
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
        foreach (var o in AssetDatabase.LoadAllAssetsAtPath(path))
            if (o is T t && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string _, out long id) && id.ToString() == parts[1]) return t;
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
