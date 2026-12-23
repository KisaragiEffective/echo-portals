using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

internal sealed class PortalPoiyomi : IPortalShaderBackend
{
    public string Name => "Poiyomi";

    // by shader name: Thry-locked shaders drop the properties of features that are off (an uncut locked material has no _EnableDissolve)
    public bool Recognizes(Material m) => m && m.shader && (m.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0 || BinarySps(m));

    // A toggle's swap needn't carry Echo's tag yet. Thry's tags identify the family, not the lock.
    internal static bool BinarySps(Material m)
    {
        if (!m || !BinarySpsShader(m.shader)) return false;
        if (Tagged(m)) return true;
        var original = m.GetTag("OriginalShader", false, "");
        if (original.Length == 0) original = AssetDatabase.GUIDToAssetPath(m.GetTag("OriginalShaderGUID", false, ""));
        return !string.IsNullOrEmpty(original) && original.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    internal static bool BinarySpsShader(Shader s) => s && s.name.StartsWith("Hidden/Locked/SPSPatched/", StringComparison.Ordinal)
        && AssetDatabase.GetAssetPath(s).EndsWith(".asset", StringComparison.OrdinalIgnoreCase);

    // A cut material carries the override tag EchoPortalsCut = wearer | copy. Tags survive Instantiate, CopySerialized, Thry
    // lock / unlock and VRCFury's material clones, and they are part of a build copy's key (PortalBuildClips.MaterialId).
    public const string CutTag = "EchoPortalsCut";
    public const string WearerSide = "wearer", CopySide = "copy";
    static string Side(Material m) => m ? m.GetTag(CutTag, false, "") : "";
    // patched or SPS-patched shaders lose the family name; any locked or SPS-patched shader with the tag is Echo's (an
    // optimizer's lockdown names an SPS shader Hidden/SPSPatched/...: still Echo's, so the build stops instead of shipping it uncut)
    public static bool Tagged(Material m)
    {
        var side = Side(m);
        if (!(side == WearerSide || side == CopySide) || !m.shader) return false;
        var n = m.shader.name;
        return n.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0 || n.StartsWith("Hidden/Locked/", StringComparison.Ordinal) || n.Contains("SPSPatched/");
    }
    public static void SetSide(Material m, bool copy) { m.SetOverrideTag(CutTag, copy ? CopySide : WearerSide); EditorUtility.SetDirty(m); }

    // 0.2.5 and older: the cut was Poiyomi's own Dissolve (a negative spherical radius = ring-limited, which only Echo
    // sets). Migration only. A legacy copy that a later Echo tagged still counts: its dissolve still cuts.
    public static bool LegacyCut(Material m) => m && DissolveCut(m);
    // Thry can bake these values into the shader and hide them from HasProperty.
    internal static bool LockedLegacy(Material m) => Locked(m) && SavedFloat(m, "_SphericalDissolveRadius") < 0
        && SavedFloat(m, "_EnableDissolve") == 1;
    static bool DissolveCut(Material m) =>
        m.HasProperty("_SphericalDissolveRadius") && m.GetFloat("_SphericalDissolveRadius") < 0
        && m.HasProperty("_EnableDissolve") && m.GetFloat("_EnableDissolve") == 1;

    public bool IsCut(Material m) => Tagged(m) || LegacyCut(m);

    // Legacy install swap keys historically read the value even if the shader no longer lists it: the material's saved value
    // (read from the asset, since GetFloat on a name the shader lacks logs an error, e.g. after a Thry rename).
    public bool Inverted(Material m, bool checkProperty = true) =>
        Tagged(m) ? Side(m) == CopySide :
        m.HasProperty("_SphericalDissolveInvert") ? m.GetFloat("_SphericalDissolveInvert") > 0.5f : !checkProperty && SavedFloat(m, "_SphericalDissolveInvert") > 0.5f;

    static float SavedFloat(Material m, string property)
    {
        using (var so = new SerializedObject(m))
        {
            var floats = so.FindProperty("m_SavedProperties.m_Floats");
            for (int i = 0; floats != null && i < floats.arraySize; i++)
            {
                var pair = floats.GetArrayElementAtIndex(i);
                if (pair.FindPropertyRelative("first").stringValue == property) return pair.FindPropertyRelative("second").floatValue;
            }
        }
        return 0;
    }

    // SDF face shading (Lighting mode 8): its forward / left directions are in the mesh's object space (PortalBuilder.AlignSdf)
    public static readonly string[] SdfDirections = { "_SDFForward", "_SDFLeft" };
    public static bool SdfFace(Material m) => m && m.shader && m.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0
        && m.HasProperty("_LightingMode") && Mathf.Approximately(m.GetFloat("_LightingMode"), 8) && SdfDirections.All(m.HasProperty);

    internal static bool Locked(Material m) => m.shader && m.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal);

    public bool CopyAssetOnInstall => true;

    internal static string UnlockFailure(Material source) =>
        $"Can't cut '{source.name}': couldn't resolve the original shader from OriginalShaderGUID or OriginalShader. Restore the original shader or repair the material's shader tags.";

    // A detached locked material must never reach the asset database, even briefly.
    // On old Thry an empty user list can make a later folder unlock delete the source shader.
    internal static Material DetachedCopy(Material source, string installName = null)
    {
        var tmp = UnityEngine.Object.Instantiate(source);
        bool ready = false;
        try
        {
            if (tmp.parent) tmp.parent = null;
            // Install used to pin the suffix after import. Compare against the final name,
            // since Unity's temporary "(Clone)" would force an unnecessary override.
            if (installName != null) tmp.name = installName;
            KeepRenameSuffix(source, tmp);
            if (Locked(tmp) && !PortalThry.Unlock(tmp)) return null;
            tmp.SetOverrideTag("AllLockedGUIDS", "");
            ready = true;
            return tmp;
        }
        finally { if (!ready) UnityEngine.Object.DestroyImmediate(tmp); }
    }

    public Material NewBuildCopy(Material source) =>
        DetachedCopy(source) ?? throw new InvalidOperationException(UnlockFailure(source));

    public void PrepareCut(Material copy, CutContext context)
    {
        if (context.Stage != CutStage.BuildSwap) KeepRenameSuffix(context.Source, copy);
    }

    static Shader UnlitReplacement() => Shader.Find(".poiyomi/Old Versions/10.0/Poiyomi Pro") ?? Shader.Find(".poiyomi/Poiyomi Toon");

    // Any Poiyomi that Thry can lock (the build adds the cut to its locked shader). The material's own Dissolve, render mode
    // and queue stay. Poiyomi's Extras without Thry's optimizer (Fake Shadow, StencilInvis, MasterScanner) can't be locked, so
    // they stay uncut, as in 0.2.4: the wearer keeps them, the copy shows nothing there.
    public static bool Lockable(Material m) => m && m.shader && (Locked(m) || PortalThry.CanLock(m.shader));
    // 0.2.4's cut criterion: Poiyomi with point-to-point Dissolve (0.2.4 cut such a body even where Thry can't lock it,
    // e.g. Poiyomi 7.3 Patreon Tessellation / Wireframe / LocalParticles)
    public static bool HasP2PDissolve(Material m) => m && m.HasProperty("_EnableDissolve") && m.HasProperty("_DissolveP2PWorldLocal");
    // a Poiyomi body Echo can't cut although 0.2.4 did: never left uncut in silence (install refuses, the build stops)
    public static string CantLock(Material m) =>
        m && m.shader && !Locked(m) && m.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0 && !PortalThry.CanLock(m.shader) && HasP2PDissolve(m)
            ? $"Thry can't lock <{m.shader.name}> ('{m.name}'), so Echo Portals can't add its portal cut (0.2.5 and older cut it with Poiyomi's Dissolve). " +
              "Switch that material to a Poiyomi shader Thry can lock (Poiyomi Toon 9.3 or newer, or Pro 10 or newer)"
            : null;
    public bool CanCut(Material unlocked, CutContext context)
    {
        if (Locked(unlocked)) return false;
        if (context.Stage == CutStage.BuildSwap)
        {
            if (!Recognizes(unlocked)) throw new Exception($"its shader {unlocked.shader.name} isn't Poiyomi");
            if (!Lockable(unlocked)) throw new Exception($"its shader {unlocked.shader.name} has no Thry shader optimizer (a Poiyomi extra), so it can't be locked and cut");
            return true;
        }
        return Recognizes(unlocked) && Lockable(unlocked) || (context.Stage == CutStage.Body && context.Source.shader.name == "Unlit/Color" && UnlitReplacement() != null);
    }

    public void EnableCut(Material c, CutContext context)
    {
        var m = context.Source;
        if (context.Stage == CutStage.Body && !Recognizes(c))
        {
            // An upper lash on plain Unlit colour, for example: use Poiyomi with Shading off.
            var col = m.GetColor("_Color"); int q = m.renderQueue;
            c.shader = UnlitReplacement();
            c.SetColor("_Color", col); c.SetFloat("_ShadingEnabled", 0);
            c.renderQueue = q;
        }
        SetSide(c, copy: false);
    }

    public void MakeCopyVariant(Material wearer, Material copy, bool atBuild)
    {
        if (!atBuild) KeepRenameSuffix(wearer, copy);
        SetSide(copy, copy: true);
        // Viewers with shaders blocked get the fallback shader, which ignores the cut.
        copy.SetOverrideTag("VRCFallback", "Hidden");
        EditorUtility.SetDirty(copy);
    }

    // the locked material the cut is patched into: the material itself once Thry locked it (upload), else a locked build
    // copy, never the user's material (play mode, or a material Thry skipped). Made once per build (the rest-pose step,
    // 99840, reads the locked source too; BeginBuild clears it).
    static readonly Dictionary<Material, Material> lockedCopies = new Dictionary<Material, Material>();
    internal static void BeginBuild() => lockedCopies.Clear();
    internal static Material LockedSource(Material m)
    {
        m = PortalSwapBuild.SpsSource(m);
        if (Locked(m)) return m;
        if (lockedCopies.TryGetValue(m, out var done) && done && Locked(done)) return done;
        var sh = m.shader ? m.shader.name : "";
        if (sh.Contains("SPSPatched/"))
            throw new Exception($"'{m.name}' is SPS-patched on an unlocked shader <{sh}> (an optimizer's lockdown?): Echo can only add the portal cut to Thry-locked Poiyomi. " +
                                "Switch that optimizer's shader lockdown off for this avatar.");
        if (!PortalThry.CanLock(m.shader))
            throw new Exception($"Thry can't lock <{sh}> ('{m.name}'), so Echo Portals can't add its portal cut. Switch that material to a Poiyomi shader Thry can lock (Poiyomi Toon 9.3 or newer, or Pro 10 or newer).");
        var src = PortalBuildClips.Reuse(m, PortalShaderPatch.MaterialPath(m, " (locked)"));
        KeepRenameSuffix(m, src);   // the file name must not change Thry's renamed property names
        if (!PortalThry.Lock(src) || !Locked(src))
            throw new Exception($"couldn't lock a copy of '{m.name}' ({m.shader.name})");
        return lockedCopies[m] = src;
    }

    public Material PatchAtBuild(Material m, string path)
    {
        var src = LockedSource(m);
        var shader = PortalShaderPatch.PatchedShader(src, PortalRestPose.Wants(m));
        if (BinarySps(src)) return SpsBuildCopy(src, shader, Side(m) == CopySide, path);
        var c = PortalBuildClips.Reuse(src, path);
        if (shader == src.shader) return c;
        c.shader = shader;
        if (c.HasProperty(PortalShaderPatch.CopyProp))
        {
            // Echo's own cut: the side comes from the tag; the hide switch starts off (full portaling animates it)
            c.SetFloat(PortalShaderPatch.CopyProp, Side(m) == CopySide ? 1 : 0);
            c.SetFloat(PortalShaderPatch.HideProp, 0);
        }
        c.renderQueue = src.renderQueue;
        foreach (var kw in src.shaderKeywords) c.EnableKeyword(kw);
        KeepRenameSuffix(src, c);
        EditorUtility.SetDirty(c);
        return c;
    }

    // Only the finished build material goes into Echo's build cache. Never import a detached Thry lock.
    static Material SpsBuildCopy(Material src, Shader shader, bool copy, string path)
    {
        var tmp = UnityEngine.Object.Instantiate(src);
        try
        {
            if (tmp.parent) tmp.parent = null;
            tmp.shader = shader;
            tmp.shaderKeywords = src.shaderKeywords;
            tmp.renderQueue = src.renderQueue;
            KeepRenameSuffix(src, tmp);
            SetSide(tmp, copy);
            if (copy) tmp.SetOverrideTag("VRCFallback", "Hidden");
            var saved = PortalBuildClips.Reuse(tmp, path);
            // On the asset, like PatchAtBuild. No CopyPropertiesFromMaterial above: after it Unity never stores these two.
            saved.SetFloat(PortalShaderPatch.CopyProp, copy ? 1 : 0);
            saved.SetFloat(PortalShaderPatch.HideProp, 0);
            EditorUtility.SetDirty(saved);
            if (!PortalShaderPatch.CombinedSps(saved) || saved.GetTexture("_SPS_Bake") != src.GetTexture("_SPS_Bake")
                || SavedFloat(saved, PortalShaderPatch.CopyProp) != (copy ? 1 : 0) || saved.renderQueue != src.renderQueue
                || !new HashSet<string>(saved.shaderKeywords).SetEquals(src.shaderKeywords))
                throw new Exception($"'{src.name}': the SPS 3 bake, portal side, queue or keywords didn't survive the shader change ({path})");
            for (int i = 0; i < src.shader.GetPropertyCount(); i++)
            {
                var n = src.shader.GetPropertyName(i);
                if (n.StartsWith("_SPS_", StringComparison.Ordinal) && src.shader.GetPropertyType(i) == UnityEngine.Rendering.ShaderPropertyType.Float
                    && !saved.GetFloat(n).Equals(src.GetFloat(n)))
                    throw new Exception($"'{src.name}': SPS 3 value {n} changed while saving the build material ({path})");
            }
            return saved;
        }
        finally { UnityEngine.Object.DestroyImmediate(tmp); }
    }

    // the cut's own properties only (as lilToon): the material's Dissolve is the user's again, so its curves reach the copies
    public bool OwnsCurve(string property) => property == "material." + PortalShaderPatch.CopyProp || PortalShaders.SharedControl(property);

    public bool SuffixBroken(Material m, string p)
    {
        string Clean(string x) => System.Text.RegularExpressions.Regex.Replace(x, "[^A-Za-z0-9_]", "");
        for (int i = p.IndexOf('_', 1); i > 0; i = p.IndexOf('_', i + 1))
            if (m.GetTag(p.Substring(0, i) + "Animated", false, "") == "2")
                return Clean(p.Substring(i + 1)) != Clean(m.GetTag("thry_rename_suffix", false, m.name));
        return false;
    }

    public string Describe(Material m)
    {
        var name = m.shader ? m.shader.name : "(no shader)";
        return !Recognizes(m) && !name.StartsWith("Hidden/Locked") ? "  <- not Poiyomi: not cut" : "";
    }

    public string VersionInfo(Func<Type, string> version) =>
        "Poiyomi/Thry " + version(AppDomain.CurrentDomain.GetAssemblies()
            .Select(a => a.GetType("Thry.ThryEditor.ShaderOptimizer", false)).FirstOrDefault(t => t != null));

    // Poiyomi has one Dissolve per material and the portal cut is it: the material's own dissolve effect is gone on the portal copy
    public static string OwnDissolveWarning(IEnumerable<string> mats) =>
        "WARNING these materials used Poiyomi's Dissolve for their own effect; the portal cut replaces it on the portal " +
        "parts (Poiyomi has one Dissolve per material): " + string.Join(", ", mats.Distinct());

    // Thry names "rename animated" properties <prop>_<suffix>, suffix = tag thry_rename_suffix or else the MATERIAL NAME; the
    // avatar's clips are written for the original name, so a copy called "Eyes 3" would silently break them: pin the suffix.
    public static void KeepRenameSuffix(Material src, Material dst)
    {
        if (!src || !dst) return;
        // a locked source: its renamed properties were made with the suffix Thry recorded at lock time (the material may have
        // been renamed since); unlocking a copy restores them with that one, so relocking must use it too
        var locked = Locked(src) ? src.GetTag("thry_locked_rename_suffix", false, "") : "";
        var suffix = !string.IsNullOrEmpty(locked) ? locked : src.GetTag("thry_rename_suffix", false, src.name);
        if (dst.GetTag("thry_rename_suffix", false, dst.name) != suffix) { dst.SetOverrideTag("thry_rename_suffix", suffix); EditorUtility.SetDirty(dst); }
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
        c.SetVector("_DissolveStartPoint", new Vector4(0, 0, PortalBuilder.D + 1, 0));
        c.SetVector("_DissolveEndPoint", new Vector4(0, 0, PortalBuilder.D - 1, 0));
        c.SetFloat("_DissolveAlpha", 0.5f);
        if (c.HasProperty("_DissolveP2PEdgeLength")) c.SetFloat("_DissolveP2PEdgeLength", 0.025f);
        // ring-limited cut (build-patched Poiyomi P2P code): a NEGATIVE spherical radius = ring radius; outside it nothing is cut
        if (c.HasProperty("_SphericalDissolveRadius")) c.SetFloat("_SphericalDissolveRadius", -PortalBuilder.RingRadius);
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
            // Opaque -> cutout moves the material from the geometry queue (2000) to alpha test (2450). Keep its offset from
            // 2000 so materials that rely on their order (a face at 1998 drawn before a mask at 2000) keep it, and stay in
            // the opaque range (<= 2500) so depth and shadows still work. A material at the default 2000 still gets 2450.
            var q = c.renderQueue;
            c.renderQueue = q >= 2450 ? Mathf.Min(q, 2500) : Mathf.Clamp(q + 450, 2001, 2500);
            c.SetOverrideTag("RenderType", "TransparentCutout");
        }
        else if (c.HasProperty("_AlphaForceOpaque")) c.SetFloat("_AlphaForceOpaque", 0);
        EditorUtility.SetDirty(c);
    }
}

// Installs up to 0.2.5 made the Poiyomi cut out of Poiyomi's own Dissolve: Echo's copies of your materials had their
// Dissolve, render mode (opaque -> cutout) and queue changed, and the avatar's own Dissolve was gone on the portal parts.
// 0.2.6 cuts with its own code, so those copies get these values back from your original materials (which Echo never
// changed). Upgrade the install before other builders record defaults. Use build copies for remaining legacy materials.
public static class PortalLegacy
{
    [Serializable] class Skin { public string path; public string[] mats; public string rootBone; }
    [Serializable] class Record { public string avatar; public List<Skin> skins = new List<Skin>(); [NonSerialized] public List<Material> originals; }

    const string Folder = PortalPaths.BuildCache + "/Upgrade";

    public static bool IsLegacy(Material m) => PortalPoiyomi.LegacyCut(m);

    // what 0.2.4's install overwrote on its copies (PortalPoiyomi.Dissolve)
    static bool Overwritten(string n) => n.StartsWith("_Dissolve", StringComparison.Ordinal) || n.StartsWith("_SphericalDissolve", StringComparison.Ordinal)
        || n == "_EnableDissolve" || n == "_Mode" || n == "_Cutoff" || n == "_AlphaForceOpaque";

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));

    // ---- which original a legacy copy was made from ----
    sealed class Lookup
    {
        public readonly Dictionary<string, Record> records = new Dictionary<string, Record>();
        public readonly Dictionary<(string work, Material copy), Material> slots = new Dictionary<(string, Material), Material>();   // copy on a slot of that install's record -> the slot's original
        public readonly HashSet<string> worn = new HashSet<string>();   // also when the recorded original is gone
        string[] allMats;
        public string[] AllMaterialGuids => allMats ?? (allMats = AssetDatabase.FindAssets("t:Material"));
    }

    static Record RecordIn(Lookup l, string work)
    {
        if (l.records.TryGetValue(work, out var r)) return r;
        var path = work + "/install-record.json";
        try { r = System.IO.File.Exists(path) ? JsonUtility.FromJson<Record>(System.IO.File.ReadAllText(path)) : null; } catch { r = null; }
        return l.records[work] = r;
    }

    static Material Load(string reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var parts = reference.Split(':');
        var path = AssetDatabase.GUIDToAssetPath(parts[0]);
        if (string.IsNullOrEmpty(path)) return null;
        foreach (var o in AssetDatabase.LoadAllAssetsAtPath(path))
            if (o is Material m && parts.Length > 1 && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string _, out long id) && id.ToString() == parts[1]) return m;
        return AssetDatabase.LoadAssetAtPath<Material>(path);
    }

    static string WorkOf(string matPath)
    {
        int i = matPath.IndexOf("/Mats/", StringComparison.Ordinal);
        return matPath.StartsWith(PortalPaths.Generated + "/", StringComparison.Ordinal) && i > 0 ? matPath.Substring(0, i) : null;
    }

    // Can a file of that name be the copy of this original? Unity counts a taken name up from the number it already ends in
    // and never down: "Body 2.mat" can be from "Body", "Body 1" or "Body 2", "Body.mat" only from "Body".
    static bool Fits(Material original, string file)
    {
        var name = Safe(original.name);
        if (name == file) return true;
        var f = Regex.Match(file, @"^(.*) ([0-9]{1,9})\z");
        if (!f.Success) return false;
        if (name == f.Groups[1].Value) return true;
        var o = Regex.Match(name, @"^(.*) ([0-9]{1,9})\z");
        return o.Success && o.Groups[1].Value == f.Groups[1].Value && int.Parse(o.Groups[2].Value) < int.Parse(f.Groups[2].Value);
    }

    // the recorded originals a file of that name can come from
    static List<Material> Named(Record rec, string file) =>
        (rec.originals ?? (rec.originals = rec.skins.Where(s => s.mats != null).SelectMany(s => s.mats).Distinct().Select(Load)
            .Where(m => m && !IsLegacy(m)).Distinct().ToList())).Where(m => Fits(m, file)).ToList();

    static bool Own(Record rec, Transform root) => (rec.avatar ?? "").Replace("(Clone)", "") == root.name.Replace("(Clone)", "");

    // Another avatar can wear an install file where the record has a different part. There a slot counts only if its original
    // is the one that fits the file's name (none fits = renamed since); several that fit can't be told apart. Compare avatar
    // names: after VRCFury's step the materials no longer show which install they came from.
    // On the install's own avatar the slot decides, unless slots were added or removed since (moved = the others shifted).
    static bool Unsure(Record rec, Transform root, string file, string slot, bool moved)
    {
        bool own = Own(rec, root);
        if (own && !moved) return false;
        var named = Named(rec, file);
        if (own) return named.Count > 1;
        return named.Count > 1 || named.Count == 1 && Load(slot) != named[0];
    }

    // the record's slots on this avatar: what each portal body wears now -> what that slot had before install
    static void AddSlots(Lookup l, Transform root, string work)
    {
        var rec = RecordIn(l, work);
        if (rec == null || root == null) return;
        foreach (var s in rec.skins)
        {
            var t = root.Find(s.path); var r = t ? t.GetComponent<SkinnedMeshRenderer>() : null;
            if (!r || s.mats == null) continue;
            var now = r.sharedMaterials;
            for (int i = 0; i < Math.Min(now.Length, s.mats.Length); i++)
            {
                if (!IsLegacy(now[i]) || l.slots.ContainsKey((work, now[i]))) continue;
                // a part can wear a file from another avatar's install (shared hair): only that install's own record knows its original
                var path = AssetDatabase.GetAssetPath(now[i]); var of = WorkOf(path);
                if (of != null && of != work) continue;
                if (Unsure(rec, root, of != null ? Path.GetFileNameWithoutExtension(path) : now[i].name, s.mats[i], now.Length != s.mats.Length)) continue;
                l.worn.Add(path);
                if (Load(s.mats[i]) is Material o && o != now[i] && !IsLegacy(o)) l.slots[(work, now[i])] = o;
            }
        }
    }

    // VRCFury replaces the avatar's materials with same-named build clones before Echo's steps run: the install file a
    // legacy clone was made from (same name and side, in this avatar's install folders first), or null
    static Material InstallFileFor(Lookup l, Material clone, Transform root)
    {
        if (!AssetDatabase.IsValidFolder(PortalPaths.Generated)) return null;
        var name = root ? root.name.Replace("(Clone)", "").Trim() : "";
        bool copy = PortalShaders.Poiyomi.Inverted(clone, checkProperty: false);
        var works = AssetDatabase.GetSubFolders(PortalPaths.Generated).Where(w => AssetDatabase.IsValidFolder(w + "/Mats")).ToList();
        foreach (var group in new[] { works.Where(w => RecordIn(l, w)?.avatar == name).ToList(), works })
        {
            var hits = group.SelectMany(w => AssetDatabase.FindAssets("t:Material", new[] { w + "/Mats" }).Select(AssetDatabase.GUIDToAssetPath))
                .Where(p => System.IO.Path.GetFileNameWithoutExtension(p) == clone.name).Distinct()
                .Select(AssetDatabase.LoadAssetAtPath<Material>).Where(m => IsLegacy(m) && PortalShaders.Poiyomi.Inverted(m, checkProperty: false) == copy).ToList();
            if (hits.Count == 1) return hits[0];
            if (hits.Count > 1) return null;
        }
        return null;
    }

    // the user's original for one of Echo's legacy copies (or a build clone of one), or null; how = where it was found
    static Material SourceOf(Lookup l, Material legacy, Transform root, out string how)
    {
        var path = AssetDatabase.GetAssetPath(legacy);
        if (WorkOf(path) == null)
        {
            var inst = InstallFileFor(l, legacy, root);
            if (!inst) { how = "not one of Echo's install files, and no single install file of that name"; return null; }
            var s = SourceOf(l, inst, root, out how);
            var of = WorkOf(AssetDatabase.GetAssetPath(inst));
            AddSlots(l, root, of);
            if (!s && l.slots.TryGetValue((of, legacy), out var bySlot)) { how = "install record slot (build clone)"; return bySlot; }
            how = "build clone of " + AssetDatabase.GetAssetPath(inst) + ", " + how;
            return s;
        }
        var work = WorkOf(path);
        var dir = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        var file = System.IO.Path.GetFileName(path);
        // copy variants: <folder>/Copy/<file> was made from the wearer copy <folder>/<file>
        if (dir.EndsWith("/Copy", StringComparison.Ordinal))
        {
            var w = AssetDatabase.LoadAssetAtPath<Material>(dir.Substring(0, dir.Length - 5) + "/" + file);
            if (!w) { how = "its wearer copy is gone"; return null; }
            var s = SourceOf(l, w, root, out how);
            how = "via its wearer copy, " + how;
            return s;
        }
        // menu swap copies: Mats/Swap/<original file or material name> <first 6 of its GUID>.mat
        if (dir.EndsWith("/Mats/Swap", StringComparison.Ordinal))
        {
            var mt = System.Text.RegularExpressions.Regex.Match(System.IO.Path.GetFileNameWithoutExtension(file), @"^(.*) ([0-9a-f]{6})$");
            if (!mt.Success) { how = "swap copy without a source id"; return null; }
            string name = mt.Groups[1].Value, guid6 = mt.Groups[2].Value;
            foreach (var g in l.AllMaterialGuids.Where(g => g.StartsWith(guid6, StringComparison.Ordinal)))
            {
                var p = AssetDatabase.GUIDToAssetPath(g);
                if (p.StartsWith(PortalPaths.Generated + "/", StringComparison.Ordinal)) continue;
                var hit = p.EndsWith(".mat", StringComparison.OrdinalIgnoreCase)
                    ? (System.IO.Path.GetFileNameWithoutExtension(p) == name ? AssetDatabase.LoadAssetAtPath<Material>(p) : null)
                    : AssetDatabase.LoadAllAssetsAtPath(p).OfType<Material>().FirstOrDefault(m => Safe(m.name) == name);
                if (hit) { how = "swap source " + p; return hit; }
            }
            how = "the swapped-in original is gone";
            return null;
        }
        // body copies: the install record's slot, else the one recorded original with that name ("Body 2.mat" -> "Body")
        AddSlots(l, root, work);
        if (l.slots.TryGetValue((work, legacy), out var o)) { how = "install record slot"; return o; }
        var rec = RecordIn(l, work);
        if (rec == null) { how = "no install record"; return null; }
        var named = Named(rec, System.IO.Path.GetFileNameWithoutExtension(file));
        if (named.Count == 1) { how = "install record, by name"; return named[0]; }
        how = named.Count == 0 ? "no recorded original of that name" : $"{named.Count} recorded originals of that name";
        return null;
    }

    // ---- the upgrade ----
    // an unlocked in-memory copy of legacy with what 0.2.4 overwrote taken back from source, tagged with its side.
    // No source: Dissolve off (the old cut), everything else as it is.
    static Material Restore(Material legacy, Material source, bool inPlace = false, bool building = false)
    {
        bool copy = PortalShaders.Poiyomi.Inverted(legacy, checkProperty: false);
        var up = PortalPoiyomi.DetachedCopy(legacy, legacy.name) ?? throw new Exception(PortalPoiyomi.UnlockFailure(legacy));
        Material src = null; bool own = false;
        try
        {
            bool unlit = source && source.shader && source.shader.name == "Unlit/Color";   // 0.2.4 put such a slot on Poiyomi
            if (source && !unlit)
            {
                src = PortalPoiyomi.Locked(source) ? PortalPoiyomi.DetachedCopy(source, source.name) : source;
                own = src && src != source;
                if (inPlace && !src) throw new Exception(PortalPoiyomi.UnlockFailure(source));
            }
            var sh = up.shader;
            if (src || unlit)
            {
                for (int i = 0; i < sh.GetPropertyCount(); i++)
                {
                    var n = sh.GetPropertyName(i);
                    if (!Overwritten(n)) continue;
                    bool from = src && src.HasProperty(n);
                    switch (sh.GetPropertyType(i))
                    {
                        case UnityEngine.Rendering.ShaderPropertyType.Float:
                        case UnityEngine.Rendering.ShaderPropertyType.Range: up.SetFloat(n, from ? src.GetFloat(n) : sh.GetPropertyDefaultFloatValue(i)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Int: up.SetInteger(n, from ? src.GetInteger(n) : sh.GetPropertyDefaultIntValue(i)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Color: up.SetColor(n, from ? src.GetColor(n) : (Color)sh.GetPropertyDefaultVectorValue(i)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Vector: up.SetVector(n, from ? src.GetVector(n) : sh.GetPropertyDefaultVectorValue(i)); break;
                        case UnityEngine.Rendering.ShaderPropertyType.Texture:
                            up.SetTexture(n, from ? src.GetTexture(n) : null);
                            if (from) { up.SetTextureScale(n, src.GetTextureScale(n)); up.SetTextureOffset(n, src.GetTextureOffset(n)); }
                            break;
                    }
                }
                if (src && src.IsKeywordEnabled("DISTORT")) up.EnableKeyword("DISTORT"); else up.DisableKeyword("DISTORT");
                using (var so = new SerializedObject(source))
                {
                    up.renderQueue = so.FindProperty("m_CustomRenderQueue").intValue;
                    string renderType = "";
                    var tags = so.FindProperty("stringTagMap");
                    for (int i = 0; i < tags.arraySize; i++)
                        if (tags.GetArrayElementAtIndex(i).FindPropertyRelative("first").stringValue == "RenderType")
                            renderType = tags.GetArrayElementAtIndex(i).FindPropertyRelative("second").stringValue;
                    up.SetOverrideTag("RenderType", renderType);
                }
            }
            else
            {
                if (up.HasProperty("_EnableDissolve")) up.SetFloat("_EnableDissolve", 0);
                if (up.HasProperty("_SphericalDissolveRadius")) up.SetFloat("_SphericalDissolveRadius", 0);
                up.DisableKeyword("DISTORT");
            }
            if (inPlace && (IsLegacy(up) || !PortalPoiyomi.Lockable(up)))
                throw new Exception("can't safely restore the shader properties");
            // Unlocking before Apply During Upload can hide properties that its actions still need.
            bool hidesProperties = building && PortalPoiyomi.Locked(legacy) &&
                Enumerable.Range(0, legacy.shader.GetPropertyCount()).Any(i => !up.HasProperty(legacy.shader.GetPropertyName(i)));
            if (hidesProperties) throw new RenamedProperties();
            PortalPoiyomi.SetSide(up, copy);
            return up;
        }
        catch { UnityEngine.Object.DestroyImmediate(up); throw; }
        finally { if (own) UnityEngine.Object.DestroyImmediate(src); }
    }

    static string Summary(int restored, List<string> lost, string where) =>
        $"[Portal] legacy upgrade: {restored} material(s) cut by Poiyomi's Dissolve (Echo Portals 0.2.5 or older) got their own Dissolve, render mode and queue back{where}" +
        (lost.Count > 0 ? $"\nWARNING no original found for {lost.Count} of them, so their Dissolve is just switched off: {string.Join("; ", lost.Take(8))}" +
                          (lost.Count > 8 ? $" (+{lost.Count - 8} more)" : "") + ". Remove Echo Portals and install it again for the full fix." : "");

    // build step (90, before the material swap conversion and Thry's lock): every legacy copy on the avatar's renderers and
    // in its material swaps is replaced by an upgraded build copy; returns null if there were none
    public static string UpgradeForBuild(GameObject avatar) => UpgradeForBuild(avatar, null);

    internal static string UpgradeForBuild(GameObject avatar, Action<Func<Material, Material>> beforeClips)
    {
        var root = avatar.transform;
        var d = avatar.GetComponent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>();
        var renderers = avatar.GetComponentsInChildren<Renderer>(true);
        var clips = d ? PortalBuildClips.Clips(d) : new AnimationClip[0];
        var retired = PortalBuilder.RetiredPaths(root);
        bool IsSwap(EditorCurveBinding b) => b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal) && !retired.Contains(b.path);
        var found = new HashSet<Material>();
        var wears = new Dictionary<string, HashSet<Material>>();   // renderer path -> the legacy copies it wears or is swapped to
        void Wears(string path, Material m) { found.Add(m); if (!wears.TryGetValue(path, out var set)) wears[path] = set = new HashSet<Material>(); set.Add(m); }
        foreach (var r in renderers)
        {
            var old = r.sharedMaterials.Where(IsLegacy).ToList();
            if (old.Count == 0) continue;
            var path = AnimationUtility.CalculateTransformPath(r.transform, root);
            foreach (var m in old) Wears(path, m);
        }
        foreach (var clip in clips)
            foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(IsSwap))
                foreach (var k in AnimationUtility.GetObjectReferenceCurve(clip, b)) if (k.value is Material m && IsLegacy(m)) Wears(b.path, m);
        if (found.Count == 0) { beforeClips?.Invoke(null); return null; }

        var l = new Lookup(); var done = new Dictionary<Material, Material>(); var lost = new List<string>(); int sps = 0;
        foreach (var legacy in found.OrderBy(m => AssetDatabase.GetAssetPath(m), StringComparer.Ordinal))
        {
            var source = SourceOf(l, legacy, root, out var how);
            if (!source) lost.Add($"{legacy.name} ({how})");
            var up = Restore(legacy, source);
            try
            {
                // one folder per install file, so the copy variant keeps its wearer's name (the swap step pairs them by name)
                var folder = $"{Folder}/{PortalBuildClips.Key(legacy)}";
                PortalPaths.Ensure(folder);
                var path = $"{folder}/{Safe(legacy.name)}.mat";
                done[legacy] = PortalShaders.SaveCopy(up, path, AssetDatabase.LoadAssetAtPath<Material>(path));
            }
            finally { if (!EditorUtility.IsPersistent(up)) UnityEngine.Object.DestroyImmediate(up); }
            if (WasSps(legacy)) { RepatchSps(done[legacy], legacy); sps++; }
        }
        Material Up(Material m) => m && done.TryGetValue(m, out var u) ? u : m;
        int slots = 0, keys = 0;
        foreach (var r in renderers)
        {
            var mats = r.sharedMaterials;
            if (!mats.Any(m => m && done.ContainsKey(m))) continue;
            slots += mats.Count(m => m && done.ContainsKey(m));
            r.sharedMaterials = mats.Select(Up).ToArray();
        }
        // Rigid preflight needs the upgraded keys before this first possible write to the clip cache.
        beforeClips?.Invoke(Up);
        if (d)
        {
            var map = PortalBuildClips.MapFor(avatar);
            foreach (var clip in clips)
            {
                var writes = new List<(EditorCurveBinding, ObjectReferenceKeyframe[])>();
                foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(IsSwap))
                {
                    var frames = AnimationUtility.GetObjectReferenceCurve(clip, b);
                    if (!frames.Any(k => k.value is Material m && done.ContainsKey(m))) continue;
                    keys += frames.Count(k => k.value is Material m && done.ContainsKey(m));
                    writes.Add((b, frames.Select(k => new ObjectReferenceKeyframe { time = k.time, value = k.value is Material m ? Up(m) : k.value }).ToArray()));
                }
                if (writes.Count == 0) continue;
                var target = PortalBuildClips.Writable(clip, map);   // never the user's clip
                foreach (var (b, f) in writes) AnimationUtility.SetObjectReferenceCurve(target, b, f);
            }
            // the steps after this one read the built controllers: point them at the edited clips now
            PortalBuildClips.Rewire(d, map);
        }
        AssetDatabase.SaveAssets();
        return Summary(found.Count - lost.Count, lost, $" on build copies ({slots} renderer slots, {keys} swap keys{(sps > 0 ? $"; {sps} SPS plug material(s) SPS-patched again" : "")})") + Fading(wears, done, clips);
    }

    // VRCFury records resting values before this step runs. Where an animation uses a Dissolve property (or another one the old
    // cut overwrote), the recorded value is the old cut's (0.2.5 or older), and playing it onto an upgraded material can fade
    // the part out. A value animates the whole renderer, so a value recorded from one material reaches every material there.
    // Best effort, for a warning only: it looks for keys at a legacy copy's own value, or at the 0.5 the old cut always set (a
    // default-on toggle can have changed the material after VRCFury recorded it), where an upgraded material's value differs.
    static string Fading(Dictionary<string, HashSet<Material>> wears, Dictionary<Material, Material> done, IEnumerable<AnimationClip> clips)
    {
        const string fix = "select the avatar in edit mode and run Tools > Echo Portals > Upgrade materials once.";
        try
        {
            var fading = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var clip in clips)
                foreach (var b in AnimationUtility.GetCurveBindings(clip))
                {
                    if (!b.propertyName.StartsWith("material._", StringComparison.Ordinal) || !wears.TryGetValue(b.path, out var mats)) continue;
                    var name = b.propertyName.Substring("material.".Length); int dot = name.IndexOf('.');
                    char part = dot < 0 ? ' ' : name[name.Length - 1];
                    if (dot >= 0) name = name.Substring(0, dot);
                    var hits = mats.Select(m => (m, plain: PlainName(m, name))).Where(x => Overwritten(x.plain)).ToList();
                    if (hits.Count == 0) continue;
                    var keys = AnimationUtility.GetEditorCurve(clip, b)?.keys;
                    if (keys == null) continue;
                    float? Old(Material m, string plain) => Value(m, name, part) ?? Value(m, plain, part);
                    float? New(Material m, string plain) => done.TryGetValue(m, out var up) ? Value(up, name, part) ?? Value(up, plain, part) : null;
                    bool Differs(float? x, float y) => x.HasValue && Mathf.Abs(x.Value - y) >= 1e-4f;
                    foreach (var k in keys)
                        // an old value...
                        if (hits.Any(x => x.plain == "_DissolveAlpha" && Mathf.Abs(k.value - 0.5f) < 1e-4f || Old(x.m, x.plain) is float o && Mathf.Abs(o - k.value) < 1e-4f))
                            // ...reaches every upgraded material on this renderer
                            foreach (var x in hits) if (Differs(New(x.m, x.plain), k.value)) fading.Add(x.m.name);
                }
            return fading.Count == 0 ? "" : $"\nWARNING these parts may still fade out, because an animation may still use a value from the old portal cut: {string.Join(", ", fading)}. To fix them, " + fix;
        }
        catch (Exception e)
        {
            return $"\nWARNING couldn't check whether an animation still holds the old cut's Dissolve value ({e.Message}). If a part fades out, " + fix;
        }
    }

    // Thry's renamed animated properties are <property>_<suffix> on a locked material: the property's own name
    static string PlainName(Material m, string name)
    {
        foreach (var suffix in new[] { m.GetTag("thry_locked_rename_suffix", false, ""), m.GetTag("thry_rename_suffix", false, ""), m.name })
        {
            var end = "_" + Regex.Replace(suffix, "[^A-Za-z0-9_]", "");
            if (end.Length > 1 && name.Length > end.Length + 1 && name.EndsWith(end, StringComparison.Ordinal)) return name.Substring(0, name.Length - end.Length);
        }
        return name;
    }

    // one animated number of a material (part = the curve's x/y/z/w/r/g/b/a, or ' '), or null when its shader has no such property
    static float? Value(Material m, string prop, char part)
    {
        int i = m && m.shader ? m.shader.FindPropertyIndex(prop) : -1;
        if (i < 0) return null;
        int at = Math.Max("xyzw".IndexOf(part), "rgba".IndexOf(part));
        switch (m.shader.GetPropertyType(i))
        {
            case UnityEngine.Rendering.ShaderPropertyType.Float:
            case UnityEngine.Rendering.ShaderPropertyType.Range: return at < 0 ? m.GetFloat(prop) : (float?)null;
            case UnityEngine.Rendering.ShaderPropertyType.Int: return at < 0 ? m.GetInteger(prop) : (float?)null;
            case UnityEngine.Rendering.ShaderPropertyType.Color: return at < 0 ? (float?)null : m.GetColor(prop)[at];
            case UnityEngine.Rendering.ShaderPropertyType.Vector: return at < 0 ? (float?)null : m.GetVector(prop)[at];
            default: return null;
        }
    }

    // VRCFury (-10000, before this step) SPS-patched a plug material on its locked shader. Restore() unlocks it, which
    // takes the SPS patch away: lock it again and let VRCFury's own patcher put SPS back (its SPS values, the bake texture
    // and ids, stayed on the material). If that can't be done, stop: shipping the plug without SPS would be silent.
    static bool WasSps(Material m) => m && m.shader && (m.shader.name.Contains("SPSPatched/") || m.HasProperty("_SPS_Bake"));

    static Exception SpsStop(Material legacy, string why) => new Exception(
        $"'{legacy.name}' is an SPS plug material from Echo Portals 0.2.5 or older, and the build can't upgrade it without losing SPS ({why}). " +
        "Select the avatar, use Tools > Echo Portals > Upgrade materials (edit mode), then build again.");

    // VRCFury's SPS patcher: a class named SpsPatcher in a VF.* namespace (VF.Builder.Haptics up to about 1.1437,
    // VF.Builder.Haptics.Patcher from 1.1544), Patch(Material, bool keepImports[, bool hasBlendshapes]) (two arguments in 1.1288)
    public static System.Reflection.MethodInfo FindSpsPatch(IEnumerable<System.Reflection.Assembly> assemblies)
    {
        var types = new List<Type>();
        foreach (var a in assemblies)
        {
            if (!a.GetName().Name.StartsWith("VRCFury", StringComparison.OrdinalIgnoreCase)) continue;
            Type[] all;
            try { all = a.GetTypes(); } catch (System.Reflection.ReflectionTypeLoadException e) { all = e.Types; }
            types.AddRange(all.Where(t => t != null && t.Name == "SpsPatcher" && (t.Namespace ?? "").StartsWith("VF.", StringComparison.Ordinal)));
        }
        return types.SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(m => m.Name == "Patch"))
            .Where(m => { var ps = m.GetParameters(); return (ps.Length == 2 || ps.Length == 3) && ps[0].ParameterType.FullName == typeof(Material).FullName && ps.Skip(1).All(p => p.ParameterType == typeof(bool)); })
            .OrderByDescending(m => m.GetParameters().Length).FirstOrDefault();
    }

    static void RepatchSps(Material up, Material legacy)
    {
        var patch = FindSpsPatch(AppDomain.CurrentDomain.GetAssemblies());
        if (patch == null) throw SpsStop(legacy, "VRCFury's SPS patcher (SpsPatcher.Patch) wasn't found in this VRCFury version");
        bool blendshapes = legacy.HasProperty("_SPS_BlendshapeCount") && legacy.GetFloat("_SPS_BlendshapeCount") > 0;
        try
        {
            if (!PortalThry.Lock(up) || !PortalPoiyomi.Locked(up)) throw SpsStop(legacy, "Thry couldn't lock the upgraded copy");
            patch.Invoke(null, patch.GetParameters().Length == 3 ? new object[] { up, false, blendshapes } : new object[] { up, false });
        }
        catch (System.Reflection.TargetInvocationException e) { throw SpsStop(legacy, "VRCFury's SPS patcher failed: " + e.InnerException?.Message); }
        if (!up.shader || !up.shader.name.Contains("SPSPatched/") || !up.HasProperty("_SPS_Bake")) throw SpsStop(legacy, $"the copy came out on <{(up.shader ? up.shader.name : "no shader")}>");
        // the plug's SPS values as VRCFury set them on the material it patched
        var sh = up.shader;
        for (int i = 0; i < sh.GetPropertyCount(); i++)
        {
            var n = sh.GetPropertyName(i);
            if (!n.StartsWith("_SPS_", StringComparison.Ordinal) || !legacy.HasProperty(n)) continue;
            switch (sh.GetPropertyType(i))
            {
                case UnityEngine.Rendering.ShaderPropertyType.Texture: up.SetTexture(n, legacy.GetTexture(n)); break;
                case UnityEngine.Rendering.ShaderPropertyType.Color: up.SetColor(n, legacy.GetColor(n)); break;
                case UnityEngine.Rendering.ShaderPropertyType.Vector: up.SetVector(n, legacy.GetVector(n)); break;
                case UnityEngine.Rendering.ShaderPropertyType.Int: up.SetInteger(n, legacy.GetInteger(n)); break;
                default: up.SetFloat(n, legacy.GetFloat(n)); break;
            }
        }
        EditorUtility.SetDirty(up);
    }

    public static string UpgradeInPlace(GameObject avatar) => UpgradeInPlace(avatar, building: false);

    // PortalBuilder and PortalSwaps put the same filename under Copy, never in an arbitrary subfolder.
    static string WearerPath(string path)
    {
        var m = Regex.Match(path, "^(" + PortalPaths.Generated + @"/[^/]+/Mats/(Swap/)?)(?:Copy/)?([^/]+\.mat)\z");
        if (!m.Success || (m.Groups[2].Success && !Regex.IsMatch(m.Groups[3].Value, @"^.+ (?:[0-9a-f]{6}|mem)\.mat\z"))) return null;
        return m.Groups[1].Value + m.Groups[3].Value;
    }

    sealed class RenamedProperties : Exception { }
    sealed class OnlyByName : Exception { }
    sealed class Skip : Exception { public readonly string reason; public Skip(string reason) => this.reason = reason; }

    // an install file is neither upgraded nor back to its old state: the build must not go on with it
    internal sealed class RestoreFailed : Exception { public RestoreFailed(string message) : base(message) { } }

    // Find installs by shared assets, even on a renamed clone. Resolve both sides before changing either one.
    internal static string UpgradeInPlace(GameObject avatar, bool building)
    {
        var root = avatar.transform;
        var onAvatar = new HashSet<string>(avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials)
            .Where(m => m).Select(m => WearerPath(AssetDatabase.GetAssetPath(m))).Where(p => p != null));
        var works = new HashSet<string>(onAvatar.Select(WorkOf));
        var files = works.Where(w => AssetDatabase.IsValidFolder(w + "/Mats"))
            .SelectMany(w => AssetDatabase.FindAssets("t:Material", new[] { w + "/Mats" }).Select(AssetDatabase.GUIDToAssetPath))
            .Where(p => works.Contains(WorkOf(p))).Distinct().OrderBy(p => p, StringComparer.Ordinal)
            .GroupBy(WearerPath).Where(pair => pair.Key != null);
        var l = new Lookup(); var blocked = new List<string>(); var missing = new List<string>(); var rerun = new List<string>(); var wornSkipped = new List<string>(); var wornFiles = new List<string>();
        var failed = new HashSet<Material>();
        var prepared = new List<(string path, Material legacy, Material up, Material group, bool missing)>();
        int found = 0, n = 0, errors = 0, unsaved = 0;
        var backup = $"EchoPortalsBackup-{DateTime.Now:yyyyMMdd-HHmmss-fffffff}";
        if (!Path.GetFullPath("Assets").Replace('\\', '/').Equals(Application.dataPath, StringComparison.OrdinalIgnoreCase) || Directory.Exists(backup))
            throw new IOException("Can't create a new backup in the project folder.");
        try
        {
            foreach (var pair in files)
            {
                Material group = null;
                var file = Path.GetFileName(pair.Key);
                try
                {
                    var items = pair.Select(p => (path: p, legacy: AssetDatabase.LoadMainAssetAtPath(p) as Material ?? throw new Skip("couldn't load the material")))
                        .Where(x => IsLegacy(x.legacy)).ToList();
                    if (items.Count == 0) continue;
                    found += items.Count;
                    var source = SourceOf(l, items[0].legacy, root, out var how);
                    // A matching name can be your own duplicate, or another material when the original is gone. Not certain enough
                    // for an automatic change to the files: only a recorded body slot or a swap copy's source id is.
                    if (building && source && how.EndsWith("by name", StringComparison.Ordinal)) throw new OnlyByName();
                    var work = WorkOf(pair.Key);
                    if (pair.Key == work + "/Mats/" + file)
                    {
                        var stem = Path.GetFileNameWithoutExtension(file);
                        var made = RecordIn(l, work);
                        if (!source && made != null && Named(made, stem).Count > 1)
                            throw new Skip("several originals fit this name: " + (Own(made, root) ? "install Echo Portals again on this avatar"
                                : $"run Upgrade materials on '{made.avatar}', or install Echo Portals again here"));
                        // "Body 2.mat" from "Body 1" only if no recorded original is called "Body 2" (a removed slot shifts the others)
                        bool matches = source ? Safe(source.name) == stem || Safe(source.name) == Regex.Replace(stem, @" [1-9][0-9]*\z", "")
                                                || Fits(source, stem) && made != null && !Named(made, stem).Any(m => Safe(m.name) == stem)
                                              : l.worn.Contains(pair.Key);
                        if (!matches) throw new Skip("can't verify the install filename");
                    }
                    // Numbered installs and swaps can also share one original. Keep their fallback inputs together.
                    group = source ? source : items[0].legacy;
                    if (source ? !source.shader || IsLegacy(source) : building) throw new Skip("no usable original");
                    var rec = RecordIn(l, work);
                    foreach (var (path, legacy) in items)
                    {
                        for (var p = path; !string.IsNullOrEmpty(p); p = Path.GetDirectoryName(p))
                            if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new Skip("linked file or folder");
                        var id = AssetDatabase.AssetPathToGUID(path) + ":";
                        if (rec == null || rec.skins.Any(s => s.mats != null && s.mats.Any(r => r != null && r.StartsWith(id, StringComparison.Ordinal))))
                            throw new Skip("can't verify this is an install copy");
                        if (EditorUtility.IsDirty(legacy) || !AssetDatabase.IsOpenForEdit(legacy) || new FileInfo(path).IsReadOnly)
                            throw new Skip("read-only or has unsaved changes: it may still fade out. Save the project, make the file writable and build again");
                        if (PortalPoiyomi.CantLock(legacy) != null) throw new Skip("Thry can't lock this shader: move this part to Poiyomi Toon 9.3 or newer, or Pro 10 or newer, then run Upgrade materials again");
                        if (building && WasSps(legacy)) throw new Skip("already patched for SPS");
                        var up = Restore(legacy, source, inPlace: true, building: building);
                        prepared.Add((path, legacy, up, group, !source));
                    }
                }
                catch (Exception e)
                {
                    if (group) failed.Add(group);
                    if (onAvatar.Contains(pair.Key)) wornFiles.Add(file);
                    // another avatar's install file on a part its record doesn't know (shared hair)
                    if (e is RenamedProperties || e is OnlyByName && onAvatar.Contains(pair.Key)) rerun.Add(file);
                    else (onAvatar.Contains(pair.Key) ? wornSkipped : blocked).Add(file + " - " + (e is OnlyByName
                        ? "its original is only known by name" : (e as Skip)?.reason ?? "couldn't prepare the material: " + e.Message));
                }
            }

            // Finish every backup before the first write. Preserve relative paths and never replace an older copy.
            var ready = prepared.Where(x => !failed.Contains(x.group)).ToList();
            wornFiles.AddRange(prepared.Where(x => failed.Contains(x.group) && onAvatar.Contains(WearerPath(x.path))).Select(x => Path.GetFileName(x.path)));
            foreach (var (path, _, _, _, _) in ready)
            {
                var copy = backup + "/" + path;
                Directory.CreateDirectory(Path.GetDirectoryName(copy));
                File.Copy(path, copy);
                if (!File.ReadAllBytes(copy).SequenceEqual(File.ReadAllBytes(path))) throw new IOException("Backup verification failed for " + path);
            }
            foreach (var group in ready.GroupBy(x => x.group))
            {
                int attempted = 0;
                try
                {
                    foreach (var (path, legacy, up, _, _) in group)
                    {
                        attempted++;
                        PortalShaders.SaveCopy(up, path, legacy);
                        AssetDatabase.SaveAssetIfDirty(legacy);
                        var saved = File.ReadAllBytes(path);
                        if (EditorUtility.IsDirty(legacy) || saved.Length == 0 || saved.SequenceEqual(File.ReadAllBytes(backup + "/" + path)))
                            throw new IOException();
                    }
                }
                catch (Exception e)
                {
                    foreach (var item in group.Take(attempted))
                        if (!Rollback(item.path, item.legacy, backup + "/" + item.path)) errors++;
                    blocked.Add(Path.GetFileName(group.First().path) + " - couldn't save the group: " + e.Message); unsaved++;
                    wornFiles.AddRange(group.Where(x => onAvatar.Contains(WearerPath(x.path))).Select(x => Path.GetFileName(x.path)));
                    continue;
                }
                n += attempted;
                missing.AddRange(group.Where(x => x.missing).Select(x => Path.GetFileName(x.path)));
            }
        }
        finally { foreach (var item in prepared) UnityEngine.Object.DestroyImmediate(item.up); }
        if (found == 0 && blocked.Count + wornSkipped.Count == 0) return building ? null : "[Echo Portals] No install materials need upgrading.";
        var report = $"[Echo Portals] Upgraded {n} install material(s) in place.";
        if (n + errors > 0) report += $" Backup in project folder {backup}. Changes remain even if the build fails later." +
            " Keep the locked shaders. To go back to an older Echo Portals, follow \"Updating from 0.2.5 or older\" in the README: switch the package first, then restore the backup.";
        if (missing.Count > 0) report += " Missing originals. Turned off Dissolve and kept other settings for " + string.Join(", ", missing.Distinct()) + ".";
        if (errors > 0) report += $" ERROR restoring {errors} material(s). See the Console for the backup files.";
        int skipped = found - n - errors;
        if (building)
        {
            // what this avatar wears is upgraded on build copies later in this build (UpgradeForBuild), and only there it shows
            // whether one can still fade out: that step warns. The rest are files this avatar doesn't wear.
            var worn = wornFiles.Distinct().ToList();
            if (skipped > 0) report += $" Left {skipped} file(s) as they were; Echo will try to upgrade copies of the materials this avatar uses later in the build" + (worn.Count > 0 ? $" ({string.Join(", ", worn)})." : ".");
            if (blocked.Count > 0) report += " " + string.Join(" | ", blocked.Take(3));
            if (errors + unsaved > 0) Debug.LogWarning(report); else Debug.Log(report);
            if (errors > 0) throw new RestoreFailed($"{errors} install material(s) couldn't be upgraded or restored. Restore them from {backup}, then build again.");
            return report;
        }
        if (skipped > 0) report += $" Skipped {skipped}. Echo will try build copies later in the build.";
        if (wornSkipped.Count > 0) report += " On this avatar and may still fade out: " + string.Join(" | ", wornSkipped) + ".";
        if (blocked.Count > 0) report += " " + string.Join(" | ", blocked.Take(3));
        if (rerun.Count > 0) report += " These materials need the menu command and may still fade out (" + string.Join(", ", rerun.Distinct()) +
            "). To fix them, select the avatar in edit mode and run Tools > Echo Portals > Upgrade materials once.";
        if (n < found || missing.Count > 0 || blocked.Count + wornSkipped.Count > 0) Debug.LogWarning(report); else Debug.Log(report);
        return report;
    }

    static bool Rollback(string path, Material legacy, string backup)
    {
        try
        {
            try { File.Copy(backup, path, true); }
            finally
            {
                EditorUtility.ClearDirty(legacy);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate | ImportAssetOptions.ForceSynchronousImport);
            }
            if (File.ReadAllBytes(path).SequenceEqual(File.ReadAllBytes(backup))) return true;
        }
        catch { }
        Debug.LogError($"[Echo Portals] Couldn't restore {path}. Check the material and restore it from {backup}.");
        return false;
    }

    // legacy copies still on this avatar (renderers; for the check)
    public static int Count(GameObject avatar) =>
        avatar.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(IsLegacy).Distinct().Count();

    // skin path -> the root bone path it had before install, from this avatar's install record (found by avatar name)
    internal static Dictionary<string, string> RecordedRootBones(GameObject avatar)
    {
        var name = avatar.name.Replace("(Clone)", "").Trim();
        var map = new Dictionary<string, string>();
        if (!AssetDatabase.IsValidFolder(PortalPaths.Generated)) return map;
        foreach (var work in AssetDatabase.GetSubFolders(PortalPaths.Generated))
        {
            var path = work + "/install-record.json";
            Record rec = null;
            try { if (System.IO.File.Exists(path)) rec = JsonUtility.FromJson<Record>(System.IO.File.ReadAllText(path)); } catch { }
            if (rec == null || rec.avatar != name) continue;
            foreach (var s in rec.skins) if (!string.IsNullOrEmpty(s.rootBone) && !map.ContainsKey(s.path)) map[s.path] = s.rootBone;
        }
        return map;
    }

    // legacy copies among the install files of this avatar (found by the avatar name in each install record), for the
    // play-mode check: by then the build has swapped them for upgraded copies on the avatar itself
    public static int InstallFilesLeft(GameObject avatar)
    {
        var name = avatar.name.Replace("(Clone)", "").Trim();
        int n = 0;
        if (!AssetDatabase.IsValidFolder(PortalPaths.Generated)) return 0;
        foreach (var work in AssetDatabase.GetSubFolders(PortalPaths.Generated))
        {
            var path = work + "/install-record.json";
            Record rec = null;
            try { if (System.IO.File.Exists(path)) rec = JsonUtility.FromJson<Record>(System.IO.File.ReadAllText(path)); } catch { }
            if (rec == null || rec.avatar != name || !AssetDatabase.IsValidFolder(work + "/Mats")) continue;
            n += AssetDatabase.FindAssets("t:Material", new[] { work + "/Mats" }).Select(AssetDatabase.GUIDToAssetPath)
                .Count(p => IsLegacy(AssetDatabase.LoadAssetAtPath<Material>(p)));
        }
        return n;
    }

    [MenuItem("Tools/Echo Portals/Upgrade materials (installs from 0.2.5 or older)")]
    static void UpgradeMenu()
    {
        var go = Selection.activeGameObject;
        var d = go ? go.GetComponentInParent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>(true) : null;
        if (!d) { EditorUtility.DisplayDialog("Echo Portals", "Select your avatar (the object with the VRC Avatar Descriptor) first.", "OK"); return; }
        try
        {
            var report = UpgradeInPlace(d.gameObject);
            EditorUtility.DisplayDialog("Echo Portals", report.Replace("[Portal] ", "").Replace("[Echo Portals] ", ""), "OK");
        }
        catch (Exception e)
        {
            const string message = "Couldn't prepare or back up the install materials. Check that the project folder is writable and has enough space.";
            Debug.LogError("[Echo Portals] " + message + "\n" + e);
            EditorUtility.DisplayDialog("Echo Portals", message, "OK");
        }
    }
}
