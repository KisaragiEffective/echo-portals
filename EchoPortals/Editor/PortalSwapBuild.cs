using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// Build-time material swap conversion (0.2.1). The installer converts swaps only inside VRCFury Full Controllers
// (PortalSwaps); a VRCFury Toggle's Material Swap, the avatar's own FX layer or another tool's swaps would put an UNCUT
// Poiyomi material on a portal body and the shader patch step stopped the build ("reinstall" never fixed those).
// This step runs after VRCFury / NDMF built the controllers and before Thry locks the materials (100). For every portal
// body it:
//   - converts uncut Poiyomi materials in material-swap keys AND in the resting slots (a default-on toggle or VRCFury's
//     Apply During Upload puts its material on the renderer itself) into cut build copies in Assets/_PortalPatched/Swaps;
//   - keeps every copy body in step: resting slots and swap curves get the copy body's version of what the wearer wears
//     (inverted copy variant; the twin and clone bodies wear your cut material; slots that can't be cut are blanked);
//     a copy curve already in the clip (installer-converted Full Controllers) is kept only if it matches.
// The user's materials and clips are never edited: clips go through PortalBuildClips (build clones + rewire), and
// materials are copied in memory first (so Thry's duplicate-material bookkeeping never sees a copy of a locked original).
// A swapped-in Poiyomi material that can't be cut stops the build here, with the reason; slots the installer already
// couldn't cut stay as they were (uncut on you, blank on the copy), as before.
public static class PortalSwapBuild
{
    const string Folder = "Assets/_PortalPatched/Swaps";
    const string LockedGuids = "AllLockedGUIDS";   // Thry: the materials sharing a locked shader
    static readonly Regex SlotRx = new Regex(@"^m_Materials\.Array\.data\[(\d+)\]$");

    // per build
    static readonly Dictionary<Material, Material> cuts = new Dictionary<Material, Material>();
    static readonly Dictionary<Material, Material> copyVariants = new Dictionary<Material, Material>();
    static readonly Dictionary<string, Material> pathOwner = new Dictionary<string, Material>();   // cache file -> its source this build
    static readonly Dictionary<Material, string> why = new Dictionary<Material, string>();
    static readonly List<string> ownDissolve = new List<string>();

    // why a material couldn't be cut in the last build (for the shader patch step's error), or null
    public static string Why(Material m) => m != null && why.TryGetValue(m, out var w) ? w : null;

    static bool Cut(Material m, out Material c) => (c = CutCopy(m)) != null;
    static bool IsCut(Material m) => PortalShaderPatch.IsPortalMaterial(m);
    static bool NeedsCut(Material m) => m && !IsCut(m) && PortalCheck.IsPoiyomi(m);
    static bool Locked(Material m) => m.shader && m.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal);
    static bool Inverted(Material m) => m.HasProperty("_SphericalDissolveInvert") && m.GetFloat("_SphericalDissolveInvert") > 0.5f;
    static bool Blank(Material m) => m && m.shader && m.shader.name.StartsWith("PortalLab/", StringComparison.Ordinal);

    // does copy material c belong with wearer material w? (installer and PortalSwaps keep the file name for copy variants)
    static bool Matches(Material w, Material c, bool wearerLike)
    {
        if (!w) return !c;
        if (!c) return false;
        // VRCFury hands each renderer its own same-named build clone of a material, so wearer-like bodies match by name too
        if (wearerLike) return c == w || (!IsCut(w) && Blank(c))
                               || (c.name == w.name && IsCut(c) == IsCut(w) && (!IsCut(w) || Inverted(c) == Inverted(w)));
        if (IsCut(w)) return Inverted(w) ? c == w : IsCut(c) && Inverted(c) && c.name == w.name;
        return Blank(c);
    }

    public static string Apply(GameObject avatar)
    {
        cuts.Clear(); copyVariants.Clear(); pathOwner.Clear(); why.Clear(); ownDissolve.Clear();
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        if (!rig || !d) return "[Portal] swaps: no rig";
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);

        var copyRoots = PortalExits.Copies(rig);
        // bodies that wear YOUR materials (cut like you): the full-portaling twin and each clone body (as in PortalSwaps)
        var wearerLikeRoots = rig.Cast<Transform>().Where(t => t.name == "Twin" || Regex.IsMatch(t.name, @"^Clone\d+$")).ToList();
        var wearer = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA" && s.rootBone.IsChildOf(rig))
            .GroupBy(s => P(s.transform)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
        var copiesOf = wearer.Values.ToDictionary(s => s, s => copyRoots.Select(c => c.Find(s.name)).Where(t => t)
            .Select(t => t.GetComponent<SkinnedMeshRenderer>()).Where(r => r)
            .Select(r => (r, wearerLike: wearerLikeRoots.Any(w => r.transform.IsChildOf(w)))).ToList());

        // the installed pairs (wearer material -> copy material per copy slot), only where they still belong together, so
        // swaps back to an installed material reuse the installer's own copy variant
        var rest = new Dictionary<(SkinnedMeshRenderer, int, Material), Material>();
        foreach (var s in wearer.Values)
        {
            var wm = s.sharedMaterials;
            foreach (var (r, wl) in copiesOf[s])
            {
                var cm = r.sharedMaterials;
                for (int i = 0; i < Math.Min(wm.Length, cm.Length); i++)
                    if (wm[i] && Matches(wm[i], cm[i], wl)) rest[(r, i, wm[i])] = cm[i];
            }
        }
        Material CopyFor(SkinnedMeshRenderer r, bool wearerLike, int slot, Material w)
        {
            if (!w) return w;
            if (rest.TryGetValue((r, slot, w), out var known)) return known;
            if (!IsCut(w)) return PortalBuilder.Nothing();   // can't be cut: hidden on every copy
            if (wearerLike) return w;
            return Inverted(w) ? w : CopyVariant(w);
        }

        var failed = new List<string>();
        var synced = new List<string>();
        // 1. resting slots: a default-on toggle / Apply During Upload may have put another material on the renderer
        int restSlots = 0, copySlots = 0;
        foreach (var s in wearer.Values)
        {
            var mats = s.sharedMaterials; bool changed = false;
            var exit1 = copiesOf[s].Where(x => !x.wearerLike).Select(x => x.r).FirstOrDefault();
            for (int i = 0; i < mats.Length; i++)
            {
                var wm = mats[i];
                if (NeedsCut(wm))
                {
                    if (Cut(wm, out var c)) { mats[i] = wm = c; changed = true; restSlots++; }
                    // the installer couldn't cut this slot either (blank on the copy): stays as it always was
                    else if (exit1 && i < exit1.sharedMaterials.Length && Blank(exit1.sharedMaterials[i])) continue;
                    else { failed.Add($"'{wm.name}' on {P(s.transform)}, slot {i}, resting (a toggle that's on by default?): {Why(wm)}"); continue; }
                }
                foreach (var (r, wl) in copiesOf[s])
                {
                    var cm = r.sharedMaterials;
                    if (i >= cm.Length || Matches(wm, cm[i], wl)) continue;
                    var was = cm[i];
                    cm[i] = CopyFor(r, wl, i, wm); r.sharedMaterials = cm; copySlots++;
                    if (synced.Count < 12) synced.Add($"{P(r.transform)}[{i}] {Name(was)} -> {Name(cm[i])} (you: {Name(wm)})");
                }
            }
            if (changed) s.sharedMaterials = mats;
        }

        // 2. material swap keys in every controller of the built avatar
        var map = PortalBuildClips.MapFor(avatar);
        int keys = 0, copyCurves = 0, clipsTouched = 0;
        foreach (var clip in PortalBuildClips.Clips(d))
        {
            var binds = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            var byKey = binds.GroupBy(b => b.path + "|" + b.propertyName).ToDictionary(g => g.Key, g => g.First());
            var writes = new List<(EditorCurveBinding b, ObjectReferenceKeyframe[] f)>();
            foreach (var b in binds)
            {
                var mt = SlotRx.Match(b.propertyName);
                if (!mt.Success || !wearer.TryGetValue(b.path, out var s)) continue;
                int slot = int.Parse(mt.Groups[1].Value);
                var frames = AnimationUtility.GetObjectReferenceCurve(clip, b);
                bool changed = false;
                var wear = frames.Select(k =>
                {
                    if (!(k.value is Material m) || !NeedsCut(m)) return k;
                    if (Cut(m, out var c)) { changed = true; keys++; return new ObjectReferenceKeyframe { time = k.time, value = c }; }
                    failed.Add($"'{m.name}' on {b.path}, slot {slot}, clip '{clip.name}': {Why(m)}");
                    return k;
                }).ToArray();
                if (changed) writes.Add((b, wear));
                foreach (var (r, wl) in copiesOf[s])
                {
                    var cp = P(r.transform);
                    if (slot >= r.sharedMaterials.Length) continue;
                    // a copy curve that's already there (installer-converted Full Controller) stays if it fits every key
                    if (byKey.TryGetValue(cp + "|" + b.propertyName, out var have))
                    {
                        var hk = AnimationUtility.GetObjectReferenceCurve(clip, have);
                        if (hk.Length == wear.Length && hk.Zip(wear, (h, w) => Mathf.Approximately(h.time, w.time) && Matches(w.value as Material, h.value as Material, wl)).All(x => x))
                            continue;
                    }
                    var cf = wear.Select(k => new ObjectReferenceKeyframe { time = k.time, value = CopyFor(r, wl, slot, k.value as Material) }).ToArray();
                    writes.Add((EditorCurveBinding.PPtrCurve(cp, typeof(SkinnedMeshRenderer), b.propertyName), cf));
                    copyCurves++;
                }
            }
            if (writes.Count == 0) continue;
            var target = PortalBuildClips.Writable(clip, map);   // never edit the user's own clip: build clone instead
            foreach (var (b, f) in writes) AnimationUtility.SetObjectReferenceCurve(target, b, f);
            clipsTouched++;
        }
        // stop before Thry locks anything: a part that can't be cut would stay visible past the blue ring
        if (failed.Count > 0)
            throw new Exception("a menu puts a Poiyomi material the portal can't cut on a part that goes through the portal. Switch that " +
                "material swap off, or use a Poiyomi material with Dissolve there (Toon 9.3, Toon 10, Pro 10 or 11); reinstalling Echo " +
                "Portals won't change this. " + string.Join("; ", failed.Distinct().Take(6)) + (failed.Distinct().Count() > 6 ? $" (+{failed.Distinct().Count() - 6} more)" : ""));
        int rewired = PortalBuildClips.Rewire(d, map);
        AssetDatabase.SaveAssets();
        if (ownDissolve.Count > 0) Debug.LogWarning("[Portal] " + PortalBuilder.OwnDissolveWarning(ownDissolve));
        return $"[Portal] swaps: {restSlots} resting slots + {keys} swap keys converted to cut materials ({cuts.Values.Count(c => c)} materials), " +
               $"{copySlots} copy slots + {copyCurves} copy swap curves set in {clipsTouched} clips, {rewired} motions rewired" +
               (synced.Count > 0 ? "\n  copy slots set: " + string.Join("\n  ", synced) : "");
    }

    static string Name(Material m) => m ? $"{m.name}#{m.GetInstanceID()}{(IsCut(m) ? (Inverted(m) ? " cut-inv" : " cut") : "")}" : "null";

    // cut build copy of an uncut Poiyomi material (null = can't be cut; the reason goes to why)
    static Material CutCopy(Material m)
    {
        if (cuts.TryGetValue(m, out var c)) return c;
        c = null;
        try
        {
            c = Fresh(m, $"{Safe(m.name)} {PortalBuildClips.Key(m)}");
            if (Locked(c))
            {
                PortalThry.Unlock(c);
                if (Locked(c)) throw new Exception("Poiyomi couldn't unlock a copy of it");
            }
            if (!c.HasProperty("_EnableDissolve") || !c.HasProperty("_DissolveP2PWorldLocal") || !c.HasProperty("_SphericalDissolveRadius"))
                throw new Exception($"its shader {c.shader.name} has no Poiyomi point-to-point Dissolve");
            if (c.GetFloat("_EnableDissolve") > 0.5f) ownDissolve.Add(m.name);
            PortalBuilder.Dissolve(c);
            if (c.HasProperty("_SphericalDissolveInvert")) c.SetFloat("_SphericalDissolveInvert", 0);   // wearer side
            EditorUtility.SetDirty(c);
            if (!IsCut(c)) throw new Exception("the cut settings didn't stick");
        }
        catch (Exception e)
        {
            why[m] = e.Message;
            c = null;   // a half-made cache file stays; the next build overwrites it
        }
        return cuts[m] = c;
    }

    // the copy body's version of a cut material: same look, inverted cut, hidden for viewers with shaders blocked
    static Material CopyVariant(Material w)
    {
        if (copyVariants.TryGetValue(w, out var v) && v) return v;
        // same file name in a Copy folder, like the installer's copy variants (Matches() pairs them by name)
        v = Fresh(w, Safe(w.name), Folder + "/Copy");
        if (Locked(v)) PortalThry.Unlock(v);
        if (v.HasProperty("_SphericalDissolveInvert")) v.SetFloat("_SphericalDissolveInvert", 1);
        v.SetOverrideTag("VRCFallback", "Hidden");
        EditorUtility.SetDirty(v);
        return copyVariants[w] = v;
    }

    // asset copy of a material in the swap cache, prepared IN MEMORY before it touches the asset database: a variant is
    // flattened (Thry skips variants) and Thry's shared-shader list is cleared (Thry's import hook would otherwise add the copy
    // to the original's list, and unlocking the copy would edit the original). Same file every build; two different
    // sources with one name in one build get their own files.
    static Material Fresh(Material src, string fileName, string folder = Folder)
    {
        if (!AssetDatabase.IsValidFolder("Assets/_PortalPatched")) AssetDatabase.CreateFolder("Assets", "_PortalPatched");
        if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets/_PortalPatched", "Swaps");
        if (!AssetDatabase.IsValidFolder(Folder + "/Copy")) AssetDatabase.CreateFolder(Folder, "Copy");
        var path = $"{folder}/{fileName}.mat";
        for (int n = 2; pathOwner.TryGetValue(path, out var owner) && owner != src; n++) path = $"{folder}/{fileName} {n}.mat";
        pathOwner[path] = src;
        var tmp = UnityEngine.Object.Instantiate(src);
        if (tmp.parent) tmp.parent = null;
        tmp.SetOverrideTag(LockedGuids, "");
        PortalBuilder.KeepRenameSuffix(src, tmp);   // the file name must not change Thry's renamed property names
        var existing = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (existing)
        {
            var keep = existing.name;
            EditorUtility.CopySerialized(tmp, existing);
            existing.name = keep;
            UnityEngine.Object.DestroyImmediate(tmp);
            EditorUtility.SetDirty(existing);
            return existing;
        }
        tmp.name = System.IO.Path.GetFileNameWithoutExtension(path);
        AssetDatabase.CreateAsset(tmp, path);
        return tmp;
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
}

public sealed class PortalSwapBuildStep : IVRCSDKPreprocessAvatarCallback
{
    // after VRCFury (-10000) and NDMF (-1025) built the controllers; before Thry's packed textures (99) and lock-on-upload
    // (100), so Thry locks the converted materials like any other
    public int callbackOrder => 90;

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        try { Debug.Log(PortalSwapBuild.Apply(avatar)); return true; }
        catch (Exception e)
        {
            PortalLog.Failed("material swaps", e);
            return false;
        }
    }
}
