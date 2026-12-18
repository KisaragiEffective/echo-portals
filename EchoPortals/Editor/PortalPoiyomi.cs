using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

internal sealed class PortalPoiyomi : IPortalShaderBackend
{
    public string Name => "Poiyomi";

    // by shader name: Thry-locked shaders drop the properties of features that are off (an uncut locked material has no _EnableDissolve)
    public bool Recognizes(Material m) => m && m.shader && m.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0;

    // A cut material carries the override tag EchoPortalsCut = wearer | copy. Tags survive Instantiate, CopySerialized, Thry
    // lock / unlock and VRCFury's material clones, and they are part of a build copy's key (PortalBuildClips.MaterialId).
    public const string CutTag = "EchoPortalsCut";
    public const string WearerSide = "wearer", CopySide = "copy";
    static string Side(Material m) => m ? m.GetTag(CutTag, false, "") : "";
    // patched or SPS-patched locked shaders lose the family name; any locked shader with the tag is Echo's
    public static bool Tagged(Material m)
    {
        var side = Side(m);
        return (side == WearerSide || side == CopySide) && m.shader
            && (m.shader.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0 || m.shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal));
    }
    public static void SetSide(Material m, bool copy) { m.SetOverrideTag(CutTag, copy ? CopySide : WearerSide); EditorUtility.SetDirty(m); }

    // 0.2.4 and older: the cut was Poiyomi's own Dissolve (a negative spherical radius = ring-limited, which only Echo
    // sets). Migration only. A legacy copy that a later Echo tagged still counts: its dissolve still cuts.
    public static bool LegacyCut(Material m) => m && DissolveCut(m);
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

    static bool HasDissolve(Material m) => m.HasProperty("_EnableDissolve") && m.HasProperty("_DissolveP2PWorldLocal");
    static Shader UnlitReplacement() => Shader.Find(".poiyomi/Old Versions/10.0/Poiyomi Pro") ?? Shader.Find(".poiyomi/Poiyomi Toon");

    public bool CanCut(Material unlocked, CutContext context)
    {
        if (Locked(unlocked)) return false;
        if (context.Stage == CutStage.BuildSwap)
        {
            if (!HasDissolve(unlocked) || !unlocked.HasProperty("_SphericalDissolveRadius"))
                throw new Exception($"its shader {unlocked.shader.name} has no Poiyomi point-to-point Dissolve");
            return true;
        }
        return HasDissolve(unlocked) || (context.Stage == CutStage.Body && context.Source.shader.name == "Unlit/Color" && UnlitReplacement() != null);
    }

    public void EnableCut(Material c, CutContext context)
    {
        var m = context.Source;
        if (context.Stage == CutStage.Body && !HasDissolve(c))
        {
            // An upper lash on plain Unlit colour, for example: use Poiyomi with Shading off.
            var col = m.GetColor("_Color"); int q = m.renderQueue;
            c.shader = UnlitReplacement();
            c.SetColor("_Color", col); c.SetFloat("_ShadingEnabled", 0);
            Dissolve(c); c.renderQueue = q;
            SetSide(c, copy: false);
            return;
        }
        if (context.Conflicts != null && c.HasProperty("_EnableDissolve") && c.GetFloat("_EnableDissolve") > 0.5f) context.Conflicts.Add(m.name);
        Dissolve(c);
        SetSide(c, copy: false);
        if (context.Stage == CutStage.BuildSwap)
        {
            if (c.HasProperty("_SphericalDissolveInvert")) c.SetFloat("_SphericalDissolveInvert", 0);   // wearer side
            EditorUtility.SetDirty(c);
        }
    }

    public void MakeCopyVariant(Material wearer, Material copy, bool atBuild)
    {
        if (!atBuild) KeepRenameSuffix(wearer, copy);
        if (copy.HasProperty("_SphericalDissolveInvert")) copy.SetFloat("_SphericalDissolveInvert", 1);
        SetSide(copy, copy: true);
        // Viewers with shaders blocked get the fallback shader, which ignores the cut.
        copy.SetOverrideTag("VRCFallback", "Hidden");
        EditorUtility.SetDirty(copy);
    }

    public Material PatchAtBuild(Material m)
    {
        PortalPaths.Ensure(PortalPaths.BuildCache);
        var src = m;
        if (!Locked(m))
        {
            // play mode (Thry only locks on upload) or a material Thry skipped: lock a build copy, never the user's material
            src = PortalBuildClips.Reuse(m, $"{PortalPaths.BuildCache}/{Safe(m.name)} {PortalBuildClips.Key(m)} (locked).mat");
            KeepRenameSuffix(m, src);   // the file name must not change Thry's renamed property names
            if (!PortalThry.Lock(src) || !Locked(src))
                throw new Exception($"couldn't lock a copy of '{m.name}' ({m.shader.name})");
        }
        var shader = PortalShaderPatch.PatchedShader(src);
        if (shader == src.shader) return src;
        var c = PortalBuildClips.Reuse(src, $"{PortalPaths.BuildCache}/{Safe(m.name)} {PortalBuildClips.Key(m)}.mat");   // same file every build
        c.shader = shader;
        if (c.HasProperty(PortalShaderPatch.CopyProp))
        {
            // Echo's own cut (v6): the side comes from the tag; the hide switch starts off (full portaling animates it)
            c.SetFloat(PortalShaderPatch.CopyProp, Side(m) == CopySide ? 1 : 0);
            c.SetFloat(PortalShaderPatch.HideProp, 0);
        }
        c.renderQueue = src.renderQueue;
        foreach (var kw in src.shaderKeywords) c.EnableKeyword(kw);
        KeepRenameSuffix(src, c);
        EditorUtility.SetDirty(c);
        return c;
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));

    public bool OwnsCurve(string property) => property.IndexOf("Dissolve", StringComparison.Ordinal) >= 0;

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
