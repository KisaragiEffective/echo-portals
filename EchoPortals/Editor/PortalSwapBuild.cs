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
// material on a portal body and the shader patch step stopped the build ("reinstall" never fixed those).
// This step runs after VRCFury / NDMF built the controllers and before Thry locks the materials (100). For every portal
// body it:
//   - converts supported uncut materials in material-swap keys AND in the resting slots (a default-on toggle or VRCFury's
//     Apply During Upload puts its material on the renderer itself) into cut build copies in Assets/_PortalPatched/Swaps;
//   - keeps every copy body in step: resting slots and swap curves get the copy body's version of what the wearer wears
//     (inverted copy variant; the twin and clone bodies wear your cut material; slots that can't be cut are blanked);
//     a copy curve already in the clip (installer-converted Full Controllers) is kept only if it matches.
// The user's materials and clips are never edited: clips go through PortalBuildClips (build clones + rewire), and
// materials are copied in memory first (so Thry's duplicate-material bookkeeping never sees a copy of a locked original).
// A swapped-in supported material that can't be cut stops the build here, with the reason; slots the installer already
// couldn't cut stay as they were (uncut on you, blank on the copy), as before.
public static class PortalSwapBuild
{
    const string Folder = PortalPaths.BuildCache + "/Swaps";
    internal static readonly Regex SlotRx = new Regex(@"^m_Materials\.Array\.data\[(\d+)\]$");

    // per build
    static readonly Dictionary<Material, Material> cuts = new Dictionary<Material, Material>();
    static readonly Dictionary<Material, Material> uncuts = new Dictionary<Material, Material>();
    // Save only unlocked swap variants. At the shader step go back to VRCFury's actual material for the bake.
    static readonly Dictionary<Material, Material> spsSources = new Dictionary<Material, Material>();
    internal static Material SpsSource(Material m)
    {
        if (!spsSources.TryGetValue(m, out var src)) return m;
        if (!PortalPoiyomi.BinarySps(src)) throw new Exception($"'{m.name}': the original SPS 3 material or shader disappeared during the build");
        return src;
    }
    static readonly Dictionary<Material, Material> copyVariants = new Dictionary<Material, Material>();
    static readonly Dictionary<string, Material> pathOwner = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);   // cache file -> its source this build (Windows: "Body" and "body" are one file)
    static readonly Dictionary<Material, string> why = new Dictionary<Material, string>();

    // why a material couldn't be cut in the last build (for the shader patch step's error), or null
    public static string Why(Material m) => m != null && why.TryGetValue(m, out var w) ? w : null;

    static bool Cut(Material m, out Material c) => (c = CutCopy(m)) != null;
    static bool Blank(Material m) => m && m.shader && m.shader.name.StartsWith("PortalLab/", StringComparison.Ordinal);

    // does copy material c belong with wearer material w? (installer and PortalSwaps keep the file name for copy variants)
    static bool Matches(Material w, Material c, bool wearerLike)
    {
        if (!w) return !c;
        if (!c) return false;
        // Even two same-named variants can have different SPS 3 bake textures.
        if (spsSources.ContainsKey(w) || PortalPoiyomi.BinarySps(w) || spsSources.ContainsKey(c) || PortalPoiyomi.BinarySps(c))
            return wearerLike && c == w;
        var wearer = PortalShaders.Cut(w);
        var copy = PortalShaders.Cut(c);
        // VRCFury hands each renderer its own same-named build clone of a material, so wearer-like bodies match by name too
        if (wearerLike) return c == w || (wearer == null && Blank(c))
                               || (c.name == w.name && copy == wearer && (wearer == null || copy.Inverted(c) == wearer.Inverted(w)) && SpsAlike(w, c));
        if (wearer != null) return wearer.Inverted(w) ? c == w : copy == wearer && copy.Inverted(c) && c.name == w.name && SpsAlike(w, c);
        return Blank(c);
    }

    // a lilToon portal body that is also an SPS plug: VRCFury patched only the wearer's material, so the installed copy
    // variant (same name) would leave the copy's plug straight. Its copy variant is made from the patched material instead.
    static bool SpsAlike(Material w, Material c) => PortalShaders.Cut(w) != PortalShaders.LilToon || w.HasProperty(SpsBake) == c.HasProperty(SpsBake);
    const string SpsBake = "_SPS_Bake";

    // Restoration runs before NDMF. Keep the same asset for later default-on toggles and swap keys.
    internal static void Begin()
    {
        uncuts.Clear(); kept.Clear(); pathOwner.Clear();
    }

    static bool NeedsUncut(Material m) => m && (PortalShaders.Cut(m) != null || PortalPoiyomi.LockedLegacy(m)
        || m.shader && m.shader.name.StartsWith("Hidden/Locked/PortalPatched/", StringComparison.Ordinal));

    static Material Uncut(Material m)
    {
        if (!NeedsUncut(m)) return m;
        if (uncuts.TryGetValue(m, out var saved) && saved) return saved;
        bool legacy = PortalPoiyomi.LegacyCut(m) || PortalPoiyomi.LockedLegacy(m);
        // Flatten variants and unlock even a cached patched shader. Never save a locked copy.
        var tmp = PortalShaders.Poiyomi.NewBuildCopy(m);
        try
        {
            tmp.SetOverrideTag(PortalPoiyomi.CutTag, "");
            if (legacy || PortalPoiyomi.LegacyCut(tmp))
            {
                tmp.SetFloat("_EnableDissolve", 0);
                tmp.SetFloat("_SphericalDissolveRadius", 0);
                tmp.DisableKeyword("DISTORT");
            }
            PortalLilToon.RestoreShader(tmp);
            if (!tmp.shader || NeedsUncut(tmp)) throw new Exception($"Couldn't remove the portal cut from '{m.name}'.");
            saved = Save(tmp, m, Folder + "/Whole", $"{Safe(m.name)} {PortalBuildClips.Key(m)}");
            if (!EditorUtility.IsPersistent(saved)) throw new Exception($"Couldn't save the uncut copy of '{m.name}'.");
            return uncuts[m] = saved;
        }
        finally { if (!EditorUtility.IsPersistent(tmp)) UnityEngine.Object.DestroyImmediate(tmp); }
    }

    // A locked material whose Poiyomi is gone can't be unlocked: a whole part keeps it, and the shader step leaves it alone.
    static readonly HashSet<Material> kept = new HashSet<Material>();
    internal static Material UncutOrKeep(Material m, string path)
    {
        if (kept.Contains(m)) return m;
        try { return Uncut(m); }
        catch (Exception e)
        {
            kept.Add(m);
            Debug.LogWarning($"[Portal] '{path}' stays whole with '{m.name}' as it is: {e.Message}");
            return m;
        }
    }

    public static string Apply(GameObject avatar)
    {
        cuts.Clear(); copyVariants.Clear(); why.Clear(); spsSources.Clear();
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        if (!rig || !d) return "[Portal] swaps: no rig";
        var rigid = PortalRigid.ForBuild(avatar);
        PortalThry.ValidateIfPresent();
        PortalMirror.PrepareGates(d, rig);
        // an install from 0.2.5 or older: its Poiyomi copies are cut by Dissolve; give them their own values back first
        // (same step: two callbacks at one order have no fixed order), so everything below sees upgraded materials
        var legacy = PortalLegacy.UpgradeForBuild(avatar, rigid == null ? null : rigid.Prepare);
        if (legacy != null) { if (legacy.Contains("WARNING")) Debug.LogWarning(legacy); else Debug.Log(legacy); }
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);

        rigid?.Convert(d);
        var copyRoots = PortalExits.Copies(rig);
        // bodies that wear YOUR materials (cut like you): the full-portaling twin and each clone body (as in PortalSwaps)
        var wearerLikeRoots = rig.Cast<Transform>().Where(t => t.name == "Twin" || Regex.IsMatch(t.name, @"^Clone\d+$")).ToList();
        var wearer = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA" && s.rootBone.IsChildOf(rig))
            .GroupBy(s => P(s.transform)).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
        // copies paired by name (PortalBuilder.CopyPairs: a qualified "Back (Hair B)" next to a plain "Back")
        var copiesOf = PortalBuilder.CopiesByWearer(copyRoots, wearer.Values.ToList(), root).ToDictionary(kv => kv.Key, kv => kv.Value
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
            var backend = PortalShaders.Cut(w);
            if (backend == null) return PortalBuilder.Nothing();   // can't be cut: hidden on every copy
            if (wearerLike) return w;
            return backend.Inverted(w) ? w : CopyVariant(w, backend);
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
                if (PortalShaders.NeedsCut(wm))
                {
                    if (Cut(wm, out var c)) { mats[i] = wm = c; changed = true; restSlots++; }
                    // A puppet keeps its uncut extra. Only its former exit copy had a blank here.
                    else if (!PortalRigid.Wearer(s) && !PortalPoiyomi.BinarySps(wm) && PortalShaders.Named(wm) == PortalShaders.Poiyomi &&
                             (exit1 && i < exit1.sharedMaterials.Length && Blank(exit1.sharedMaterials[i]) ||
                              PortalBuilder.EchoPuppet(s.transform, root) && PortalCutGuard.AcceptedExtra(wm))) continue;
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
        // Old Full Controllers already contain cut materials, even after their wearer leaves FrameA.
        var parts = PortalBuilder.WholeParts(avatar, rig);
        foreach (var s in parts.Where(s => s.sharedMaterials.Any(NeedsUncut)))
            s.sharedMaterials = s.sharedMaterials.Select(m => UncutOrKeep(m, P(s.transform))).ToArray();
        var whole = new HashSet<string>(parts.Select(s => P(s.transform)));
        var off = PortalBuilder.RetiredPaths(root);
        HashSet<AnimationClip> locked = null;
        int keys = 0, copyCurves = 0, clipsTouched = 0;
        foreach (var clip in PortalBuildClips.Clips(d))
        {
            var binds = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            var byKey = binds.GroupBy(b => b.path + "|" + b.propertyName).ToDictionary(g => g.Key, g => g.First());
            var writes = new List<(EditorCurveBinding b, ObjectReferenceKeyframe[] f)>();
            foreach (var b in binds)
            {
                if (off.Contains(b.path)) continue;
                var mt = SlotRx.Match(b.propertyName);
                if (mt.Success && whole.Contains(b.path) && !wearer.ContainsKey(b.path))
                {
                    var old = AnimationUtility.GetObjectReferenceCurve(clip, b);
                    if (!old.Any(k => k.value is Material m && NeedsUncut(m)) || (locked ??= PortalBuildClips.Unwirable(d)).Contains(clip)) continue;
                    var now = old.Select(k => { if (k.value is Material m) k.value = UncutOrKeep(m, b.path); return k; }).ToArray();
                    if (!now.Select(k => k.value).SequenceEqual(old.Select(k => k.value))) writes.Add((b, now));
                    continue;
                }
                if (!mt.Success || !wearer.TryGetValue(b.path, out var s)) continue;
                int slot = int.Parse(mt.Groups[1].Value);
                var frames = AnimationUtility.GetObjectReferenceCurve(clip, b);
                bool changed = false;
                var wear = frames.Select(k =>
                {
                    if (!(k.value is Material m) || !PortalShaders.NeedsCut(m)) return k;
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
            throw new Exception("a portal part uses a material that couldn't be converted. Check the material and its swaps. " +
                $"The cut needs {PortalShaders.Names}. " + string.Join("; ", failed.Distinct().Take(6)) + (failed.Distinct().Count() > 6 ? $" (+{failed.Distinct().Count() - 6} more)" : ""));
        int rewired = PortalBuildClips.Rewire(d, map);
        AssetDatabase.SaveAssets();
        return $"[Portal] swaps: {restSlots} resting slots + {keys} swap keys converted to cut materials ({cuts.Values.Count(c => c)} materials), " +
               $"{copySlots} copy slots + {copyCurves} copy swap curves set in {clipsTouched} clips, {rewired} motions rewired" +
               (synced.Count > 0 ? "\n  copy slots set: " + string.Join("\n  ", synced) : "");
    }

    static string Name(Material m)
    {
        if (!m) return "null";
        var backend = PortalShaders.Cut(m);
        return $"{m.name}#{m.GetInstanceID()}{(backend != null ? (backend.Inverted(m) ? " cut-inv" : " cut") : "")}";
    }

    // cut build copy of an uncut material (null = can't be cut; the reason goes to why)
    static Material CutCopy(Material m)
    {
        if (cuts.TryGetValue(m, out var c)) return c;
        return cuts[m] = Fresh(PortalShaders.For(m), m, $"{Safe(m.name)} {PortalBuildClips.Key(m)}");
    }

    // the copy body's version of a cut material: same look, inverted cut, hidden for viewers with shaders blocked
    static Material CopyVariant(Material w, IPortalShaderBackend backend)
    {
        if (copyVariants.TryGetValue(w, out var v) && v) return v;
        // same file name in a Copy folder, like the installer's copy variants (Matches() pairs them by name)
        return copyVariants[w] = Fresh(backend, w, Safe(w.name), variant: true);
    }

    // Let the backend prepare the copy in memory before import. Same file every build; two different
    // sources with one name in one build get their own files.
    static Material Fresh(IPortalShaderBackend backend, Material src, string fileName, bool variant = false)
    {
        // Unlock failures are fatal even when a blank exit would normally allow an uncut slot.
        var tmp = backend.NewBuildCopy(src);
        try
        {
            if (variant) backend.MakeCopyVariant(src, tmp, atBuild: true);
            else if (!PortalShaders.TryEnableCut(backend, tmp, new CutContext(CutStage.BuildSwap, src)) || !backend.IsCut(tmp))
                throw new Exception("the cut settings didn't stick");

            var saved = Save(tmp, src, variant ? Folder + "/Copy" : Folder, fileName);
            var original = SpsSource(src);
            if (backend == PortalShaders.Poiyomi && PortalPoiyomi.BinarySps(original)) spsSources[saved] = original;
            return saved;
        }
        catch (Exception e) when (!variant)
        {
            why[src] = e.Message;
            return null;
        }
        finally { if (!EditorUtility.IsPersistent(tmp)) UnityEngine.Object.DestroyImmediate(tmp); }
    }

    static Material Save(Material tmp, Material src, string folder, string fileName)
    {
        PortalPaths.Ensure(folder);
        var path = $"{folder}/{fileName}.mat";
        for (int n = 2; pathOwner.TryGetValue(path, out var owner) && owner != src; n++) path = $"{folder}/{fileName} {n}.mat";
        pathOwner[path] = src;
        return PortalShaders.SaveCopy(tmp, path, AssetDatabase.LoadAssetAtPath<Material>(path));
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
}

public sealed class PortalSwapBuildStep : IVRCSDKPreprocessAvatarCallback
{
    // after VRCFury (-10000) and NDMF (-1025) built the controllers; before Thry's packed textures (99) and lock-on-upload
    // (100), so Thry locks the converted materials like any other
    public int callbackOrder => 90;
    // Record and Apply are public. Only this callback can authorize a renderer replacement.
    internal static GameObject Building { get; private set; }

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        // the first Echo step that finds portal bodies by their frame: put back any a tool moved after NDMF (PortalRootBones)
        try { PortalRootBones.Verify(avatar, "between NDMF and Echo's build steps (VRCFury, NDMF's optimizing phase or another tool)"); }
        catch (Exception e) { Debug.LogWarning("[Portal] WARNING: couldn't check the portal renderers: " + e.Message); }
        try { Building = avatar; Debug.Log(PortalSwapBuild.Apply(avatar)); return true; }
        catch (Exception e)
        {
            PortalLog.Failed("material swaps", e);
            return false;
        }
        finally { Building = null; }
    }
}
