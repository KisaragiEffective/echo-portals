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
//   - converts uncut Poiyomi materials in material-swap keys AND in the resting slots (a default-on toggle applies its
//     swap to the renderer itself) into cut build copies in Assets/_PortalPatched/Swaps;
//   - gives every copy body the matching swap (copy variant; the twin and clone bodies wear your cut material; slots
//     that can't be cut are blanked there), unless the clip already swaps that copy slot (installer-converted).
// The user's materials and clips are never edited: clips go through PortalBuildClips (build clones + rewire).
// A swap that still can't be cut is left alone, and the shader patch step stops the build with the reason.
public static class PortalSwapBuild
{
    const string Folder = "Assets/_PortalPatched/Swaps";
    const string LockedGuids = "AllLockedGUIDS";   // Thry: the materials sharing a locked shader (copied along with a copy)
    static readonly Regex SlotRx = new Regex(@"^m_Materials\.Array\.data\[(\d+)\]$");

    // per build
    static readonly Dictionary<Material, Material> cuts = new Dictionary<Material, Material>();
    static readonly Dictionary<Material, Material> copyVariants = new Dictionary<Material, Material>();
    static readonly Dictionary<Material, string> why = new Dictionary<Material, string>();
    static readonly List<string> ownDissolve = new List<string>();

    // why a material couldn't be cut in the last build (for the shader patch step's error), or null
    public static string Why(Material m) => m != null && why.TryGetValue(m, out var w) ? w : null;

    static bool NeedsCut(Material m) => m && !PortalShaderPatch.IsPortalMaterial(m) && PortalCheck.IsPoiyomi(m);
    static bool Locked(Material m) => m.shader && m.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal);

    public static string Apply(GameObject avatar)
    {
        cuts.Clear(); copyVariants.Clear(); why.Clear(); ownDissolve.Clear();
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

        // what each copy slot wears for a given wearer material, from the installed resting state (keeps the installer's
        // own copy variants); only where the wearer's resting material is already the cut one
        var rest = new Dictionary<(SkinnedMeshRenderer, int, Material), Material>();
        foreach (var s in wearer.Values)
        {
            var wm = s.sharedMaterials;
            foreach (var (r, _) in copiesOf[s])
            {
                var cm = r.sharedMaterials;
                for (int i = 0; i < Math.Min(wm.Length, cm.Length); i++)
                    if (wm[i] && !NeedsCut(wm[i])) rest[(r, i, wm[i])] = cm[i];
            }
        }
        Material CopyFor(SkinnedMeshRenderer r, bool wearerLike, int slot, Material w)
        {
            if (!w) return w;
            if (rest.TryGetValue((r, slot, w), out var known)) return known;
            if (wearerLike) return PortalCheck.IsPoiyomi(w) ? w : PortalBuilder.Nothing();
            if (!PortalShaderPatch.IsPortalMaterial(w)) return PortalBuilder.Nothing();   // can't be cut: hidden on the copy
            return w.GetFloat("_SphericalDissolveInvert") > 0.5f ? w : CopyVariant(w);
        }

        // 1. resting slots (a default-on VRCFury toggle has already put its swapped material on the renderer)
        int restSlots = 0;
        foreach (var s in wearer.Values)
        {
            var mats = s.sharedMaterials; bool changed = false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (!NeedsCut(mats[i])) continue;
                var c = Cut(mats[i]);
                if (!c) continue;
                mats[i] = c; changed = true; restSlots++;
                foreach (var (r, wl) in copiesOf[s])
                {
                    var cm = r.sharedMaterials;
                    if (i >= cm.Length) continue;
                    cm[i] = CopyFor(r, wl, i, c);
                    r.sharedMaterials = cm;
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
            var have = new HashSet<string>(binds.Select(b => b.path + "|" + b.propertyName));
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
                    if (k.value is Material m && NeedsCut(m)) { var c = Cut(m); if (c) { changed = true; keys++; return new ObjectReferenceKeyframe { time = k.time, value = c }; } }
                    return k;
                }).ToArray();
                if (changed) writes.Add((b, wear));
                foreach (var (r, wl) in copiesOf[s])
                {
                    var cp = P(r.transform);
                    if (have.Contains(cp + "|" + b.propertyName)) continue;   // the clip already swaps this copy slot
                    if (slot >= r.sharedMaterials.Length) continue;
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
        int rewired = PortalBuildClips.Rewire(d, map);
        AssetDatabase.SaveAssets();
        if (ownDissolve.Count > 0) Debug.LogWarning("[Portal] " + PortalBuilder.OwnDissolveWarning(ownDissolve));
        var failed = why.Count == 0 ? "" : "; can't be cut: " + string.Join("; ", why.Select(kv => $"{kv.Key.name} ({kv.Value})"));
        return $"[Portal] swaps: {restSlots} resting slots + {keys} swap keys converted to cut materials ({cuts.Values.Count(c => c)} materials), " +
               $"{copyCurves} copy swap curves in {clipsTouched} clips, {rewired} motions rewired{failed}";
    }

    // cut build copy of an uncut Poiyomi material (null = can't be cut; the reason goes to why)
    static Material Cut(Material m)
    {
        if (cuts.TryGetValue(m, out var c)) return c;
        c = null;
        try
        {
            Folders();
            var path = $"{Folder}/{Safe(m.name)} {PortalBuildClips.Key(m)}.mat";   // same file every build
            c = PortalBuildClips.Reuse(m, path);
            if (c.parent) c.parent = null;   // a material variant: flatten (Thry doesn't lock or unlock variants itself)
            PortalBuilder.KeepRenameSuffix(m, c);   // the file name must not change Thry's renamed property names
            if (Locked(c))
            {
                // our copy carries the original's list of materials sharing its locked shader: clear it, so unlocking the
                // copy never edits the original's tags or deletes the shader the original still uses
                c.SetOverrideTag(LockedGuids, "");
                PortalThry.Unlock(c);
                if (Locked(c)) throw new Exception("Poiyomi couldn't unlock a copy of it");
            }
            if (!c.HasProperty("_EnableDissolve") || !c.HasProperty("_DissolveP2PWorldLocal") || !c.HasProperty("_SphericalDissolveRadius"))
                throw new Exception($"its shader {c.shader.name} has no Poiyomi point-to-point Dissolve");
            if (c.GetFloat("_EnableDissolve") > 0.5f) ownDissolve.Add(m.name);
            PortalBuilder.Dissolve(c);
            if (c.HasProperty("_SphericalDissolveInvert")) c.SetFloat("_SphericalDissolveInvert", 0);   // wearer side
            EditorUtility.SetDirty(c);
            if (!PortalShaderPatch.IsPortalMaterial(c)) throw new Exception("the cut settings didn't stick");
        }
        catch (Exception e)
        {
            why[m] = e.Message;
            if (c) AssetDatabase.DeleteAsset(AssetDatabase.GetAssetPath(c));
            c = null;
        }
        return cuts[m] = c;
    }

    // the copy body's version of a cut material: same look, inverted cut, hidden for viewers with shaders blocked
    static Material CopyVariant(Material w)
    {
        if (copyVariants.TryGetValue(w, out var v) && v) return v;
        Folders();
        v = PortalBuildClips.Reuse(w, $"{Folder}/{Safe(w.name)} {PortalBuildClips.Key(w)} copy.mat");
        if (v.parent) v.parent = null;
        PortalBuilder.KeepRenameSuffix(w, v);
        if (Locked(v)) { v.SetOverrideTag(LockedGuids, ""); PortalThry.Unlock(v); }
        if (v.HasProperty("_SphericalDissolveInvert")) v.SetFloat("_SphericalDissolveInvert", 1);
        v.SetOverrideTag("VRCFallback", "Hidden");
        EditorUtility.SetDirty(v);
        return copyVariants[w] = v;
    }

    static void Folders()
    {
        if (!AssetDatabase.IsValidFolder("Assets/_PortalPatched")) AssetDatabase.CreateFolder("Assets", "_PortalPatched");
        if (!AssetDatabase.IsValidFolder(Folder)) AssetDatabase.CreateFolder("Assets/_PortalPatched", "Swaps");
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
