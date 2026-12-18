using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

// Menu animations that SWAP materials on a portal body (e.g. hair colour presets) put the
// avatar's original, uncut materials back: in VRChat the wearer's hair then stays visible past ring A.
// Fix: give each such VRCFury Full Controller a portal copy of its controller + clips where every swapped-in material is a
// portal (dissolve) version, and the same swaps also drive the copy body with copy-variant materials.
// Swaps anywhere else (VRCFury Toggles, the avatar's own FX, other tools) are converted at build time by PortalSwapBuild.
public static class PortalSwaps
{
    // set per Apply: where the controller copies and the swapped-in portal materials go
    static string Folder;
    static string MatFolder;

    public static string Apply(GameObject root, string matFolder, string swapFolder)
    {
        PortalThry.ValidateIfPresent();
        Folder = swapFolder; MatFolder = matFolder + "/Swap";
        var log = new System.Text.StringBuilder();
        var unsupported = new HashSet<string>();
        var rig = root.transform.Find(PortalBuilder.RigName);
        var copyRoots = PortalExits.Copies(rig);
        // bodies that wear YOUR materials (cut like you): the twin and each clone body; every other copy wears copy variants
        var wearerBodies = rig.Cast<Transform>().Where(t => t.name == "Twin" || System.Text.RegularExpressions.Regex.IsMatch(t.name, @"^Clone\d+$")).ToList();
        // wearer portal bodies by avatar path
        var wearer = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA" && s.rootBone.IsChildOf(rig))
            .ToDictionary(s => AnimationUtility.CalculateTransformPath(s.transform, root.transform), s => s);
        var pairsIn = copyRoots.Distinct().ToDictionary(c => c, c => PortalBuilder.CopyPairs(c, wearer.Values, root.transform));

        var vfType = Type.GetType("VF.Model.VRCFury, VRCFury");
        foreach (var comp in root.GetComponentsInChildren(vfType, true))
        {
            var so = new SerializedObject(comp);
            var content = so.FindProperty("content");
            if (content == null || !content.managedReferenceFullTypename.EndsWith("FullController")) continue;
            var list = content.FindPropertyRelative("controllers");
            for (int i = 0; i < list.arraySize; i++)
            {
                var wrap = list.GetArrayElementAtIndex(i).FindPropertyRelative("controller");
                var objRef = wrap.FindPropertyRelative("objRef");
                var ctrl = objRef.objectReferenceValue as AnimatorController;
                if (!ctrl) continue;
                if (!ctrl.animationClips.Any(c => SwapBindings(c, wearer).Any())) continue;
                // already our portal copy (an earlier install): update it in place, so bodies added since then get their
                // swaps converted too (e.g. a second hairstyle in the same hair controller)
                bool isClone = AssetDatabase.GetAssetPath(ctrl).StartsWith(Folder, StringComparison.Ordinal);
                int clips = 0;
                var clone = isClone ? ctrl : CloneController(ctrl, out clips);
                int keys = 0, copyCurves = 0;
                foreach (var clip in clone.animationClips.Distinct())
                    foreach (var b in SwapBindings(clip, wearer).ToArray())
                    {
                        var skin = wearer[b.path];
                        var frames = AnimationUtility.GetObjectReferenceCurve(clip, b);
                        foreach (var k in frames)
                            if (k.value is Material m && PortalShaders.LilToon.Unsupported(m) && unsupported.Add(m.shader.name))
                                log.AppendLine($"WARNING {skin.name}: lilToon variant {m.shader.name} in a swap can't be cut yet");
                        var wear = frames.Select(k => new ObjectReferenceKeyframe { time = k.time, value = Wearer(k.value as Material) ?? k.value }).ToArray();
                        AnimationUtility.SetObjectReferenceCurve(clip, b, wear);
                        keys += wear.Length;
                        var cf = wear.Select(k => new ObjectReferenceKeyframe { time = k.time, value = CopyOf(k.value as Material) }).ToArray();
                        foreach (var copyRoot in copyRoots)   // every exit's copy (phase 4a) + clone bodies / clone exits (4b)
                        {
                            // paired by name: a qualified "Back (Lovely Long Hair)" next to a plain "Back"
                            var copy = pairsIn[copyRoot].TryGetValue(skin, out var cr) ? cr.transform : null;
                            if (!copy) continue;
                            // a clone body / the full-portaling twin is cut like the wearer: it wears the wearer's portal materials
                            // (copy variants live in a "Copy" folder), so its swaps keep the wearer's materials too
                            var csk = copy.GetComponent<SkinnedMeshRenderer>();
                            bool wearerLike = csk && wearerBodies.Any(t => csk.transform.IsChildOf(t));   // the twin and clone bodies wear your materials
                            var cb = EditorCurveBinding.PPtrCurve(AnimationUtility.CalculateTransformPath(copy, root.transform), typeof(SkinnedMeshRenderer), b.propertyName);
                            // wearer-like bodies keep your materials, except slots the portal can't cut (blank there, like the body itself)
                            var wl = wear.Select(k => new ObjectReferenceKeyframe { time = k.time, value = k.value is Material wm && PortalShaders.Named(wm) == null ? PortalBuilder.Nothing() : k.value }).ToArray();
                            AnimationUtility.SetObjectReferenceCurve(clip, cb, wearerLike ? wl : cf);
                            copyCurves++;
                        }
                    }
                var path = AssetDatabase.GetAssetPath(clone);
                objRef.objectReferenceValue = clone;
                wrap.FindPropertyRelative("id").stringValue = AssetDatabase.AssetPathToGUID(path) + "|" + path;
                so.ApplyModifiedPropertiesWithoutUndo();
                log.AppendLine($"{comp.name}: {ctrl.name} -> {path} ({clips} clips, {keys} swap keys to portal materials, {copyCurves} copy curves)");
            }
        }
        AssetDatabase.SaveAssets();
        return log.Length == 0 ? "no material swaps on portal bodies" : log.ToString();
    }

    static IEnumerable<EditorCurveBinding> SwapBindings(AnimationClip clip, Dictionary<string, SkinnedMeshRenderer> wearer) =>
        AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal) && wearer.ContainsKey(b.path));

    // portal (cut) version of a swapped-in material; null = can't be cut (stencil / custom shader): the wearer keeps it
    static readonly Dictionary<Material, Material> wearerMats = new Dictionary<Material, Material>();
    static Material Wearer(Material m)
    {
        if (!m || PortalShaders.LilToon.Unsupported(m)) return null;
        var src = AssetDatabase.GetAssetPath(m);
        if (PortalShaders.Cut(m) != null) return m;
        if (wearerMats.TryGetValue(m, out var c) && (c || ReferenceEquals(c, null))) return c;   // a destroyed cache entry is re-made
        c = null;
        // a material inside a model file (FBX) has no .mat of its own: named after the material, copied in memory
        bool own = src.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);
        var guid = AssetDatabase.AssetPathToGUID(src);
        var path = $"{MatFolder}/{(own ? System.IO.Path.GetFileNameWithoutExtension(src) : string.Concat(m.name.Split(System.IO.Path.GetInvalidFileNameChars())))} {(guid.Length >= 6 ? guid.Substring(0, 6) : "mem")}.mat";   // guid: two sources with one name
        var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (existing) c = existing;
        else
        {
            var backend = PortalShaders.ForInstall(m);
            if (PortalShaders.CopyForInstall(backend, m, own ? src : null, path))
            {
                c = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (!PortalShaders.TryEnableCut(backend, c, new CutContext(CutStage.InstallSwap, m)))
                { AssetDatabase.DeleteAsset(path); c = null; }
            }
        }
        return wearerMats[m] = c;
    }

    // what the copy body shows for a swapped-in material: its copy variant, or nothing if it can't be cut
    static Material CopyOf(Material wearerMat)
    {
        var backend = PortalShaders.Cut(wearerMat);
        if (backend != null)
            return backend.Inverted(wearerMat, checkProperty: false) ? wearerMat : PortalBuilder.CopyVariant(wearerMat);
        return PortalBuilder.Nothing();
    }

    // controller copy whose states / blend trees use copied clips (the originals stay untouched)
    static AnimatorController CloneController(AnimatorController src, out int clipCount)
    {
        EnsureFolder(Folder);
        var srcPath = AssetDatabase.GetAssetPath(src);
        var name = $"{src.name} (portal {AssetDatabase.AssetPathToGUID(srcPath).Substring(0, 6)})";   // guid: two controllers with one name
        var path = $"{Folder}/{name}.controller";
        // shared by every scene that uses it: reuse, never recreate (a new asset = new GUID = broken references elsewhere) -
        // unless the source controller was edited after the clone was made: then a fresh clone next to it
        var existing = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
        if (existing && System.IO.File.GetLastWriteTimeUtc(path) >= System.IO.File.GetLastWriteTimeUtc(srcPath)) { clipCount = 0; return existing; }
        if (existing) { path = AssetDatabase.GenerateUniqueAssetPath(path); name = System.IO.Path.GetFileNameWithoutExtension(path); }
        var clipFolder = $"{Folder}/{name} clips";
        if (!AssetDatabase.IsValidFolder(clipFolder)) AssetDatabase.CreateFolder(Folder, name + " clips");
        AssetDatabase.CopyAsset(srcPath, path);
        var ctrl = AssetDatabase.LoadAssetAtPath<AnimatorController>(path);
        var map = new Dictionary<AnimationClip, AnimationClip>();
        AnimationClip Clip(AnimationClip c)
        {
            if (!c) return c;
            if (map.TryGetValue(c, out var n)) return n;
            n = UnityEngine.Object.Instantiate(c); n.name = c.name;
            AssetDatabase.CreateAsset(n, AssetDatabase.GenerateUniqueAssetPath($"{clipFolder}/{Safe(c.name)}.anim"));
            return map[c] = n;
        }
        var trees = new Dictionary<BlendTree, BlendTree>();
        Motion M(Motion m)
        {
            if (m is AnimationClip c) return Clip(c);
            if (m is BlendTree t)
            {
                if (trees.TryGetValue(t, out var done)) return done;
                // a blend tree saved as its own asset is the user's: clone it (sub-assets came along with the controller copy)
                var w = t;
                if (AssetDatabase.GetAssetPath(t) != path)
                {
                    w = UnityEngine.Object.Instantiate(t); w.name = t.name;
                    AssetDatabase.CreateAsset(w, AssetDatabase.GenerateUniqueAssetPath($"{clipFolder}/{Safe(t.name)}.asset"));
                }
                trees[t] = w;
                var ch = w.children;
                for (int i = 0; i < ch.Length; i++) ch[i].motion = M(ch[i].motion);
                w.children = ch; EditorUtility.SetDirty(w);
                return w;
            }
            return m;
        }
        PortalBuildClips.RewireController(ctrl, M);
        EditorUtility.SetDirty(ctrl);
        clipCount = map.Count;
        return ctrl;
    }

    static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        var parent = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(path));
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
}
