using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

// Optional custom shaders. The lilToon importer supplies the stock properties and passes.
internal sealed class PortalLilToon : IPortalShaderBackend
{
    const string Prefix = "EchoPortals/lilToon";
    const string CopyProp = "_PortalCopy";
    const string VersionProp = "_lilToonVersion";
    static readonly Dictionary<string, string> Shaders = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "lilToon", Prefix },
        { "Hidden/lilToonOutline", Prefix + "Outline" },
        { "Hidden/lilToonCutout", Prefix + "Cutout" },
        { "Hidden/lilToonCutoutOutline", Prefix + "CutoutOutline" },
        { "Hidden/lilToonTransparent", Prefix + "Transparent" },
        { "Hidden/lilToonTransparentOutline", Prefix + "TransparentOutline" },
        { "Hidden/lilToonOnePassTransparent", Prefix + "OnePassTransparent" },
        { "Hidden/lilToonOnePassTransparentOutline", Prefix + "OnePassTransparentOutline" },
        { "Hidden/lilToonTwoPassTransparent", Prefix + "TwoPassTransparent" },
        { "Hidden/lilToonTwoPassTransparentOutline", Prefix + "TwoPassTransparentOutline" },
        { "_lil/lilToonMulti", Prefix + "Multi" },
        { "Hidden/lilToonMultiOutline", Prefix + "MultiOutline" }
    };

    internal static void RestoreShader(Material m)
    {
        foreach (var pair in Shaders)
            if (pair.Value == m.shader.name) { m.shader = Shader.Find(pair.Key) ?? Shader.Find("lilToon"); break; }
    }

    public string Name => "lilToon";
    // VRCFury's SPS patcher (-10000) gives a plug mesh's material its own copy of the shader, named
    // Hidden/SPSPatched/<hash>. When that mesh is a lilToon portal body, Echo's cut is still in the patched
    // shader, so Echo's shaders are also known by their portal properties.
    static bool Custom(Material m) => m && m.shader && (Shaders.ContainsValue(m.shader.name)
        || m.HasProperty(VersionProp) && m.HasProperty(CopyProp) && m.HasProperty(PortalShaderPatch.SizeProp));
    public bool Recognizes(Material m) => m && m.shader && (Shaders.ContainsKey(m.shader.name) || Custom(m) || SpsPatched(m));
    // a patched stock lilToon material (no cut): recognised so the build stops on it instead of skipping the slot
    public static bool SpsPatched(Material m) => m && m.shader && m.HasProperty(VersionProp)
        && (m.shader.name.StartsWith("Hidden/SPSPatched/", StringComparison.Ordinal) || m.shader.name.StartsWith("Hidden/Locked/SPSPatched/", StringComparison.Ordinal));
    public bool Unsupported(Material m) => m && m.shader && m.shader.name.Contains("lilToon") && !Recognizes(m);

    public bool IsCut(Material m) => Custom(m) && m.HasProperty(CopyProp) && m.GetFloat(CopyProp) == 0;
    public bool Inverted(Material m, bool checkProperty = true) =>
        Custom(m) && m.HasProperty(CopyProp) && m.GetFloat(CopyProp) == 1;

    public bool CopyAssetOnInstall => false;
    public Material NewBuildCopy(Material source) => new Material(source);
    public void PrepareCut(Material copy, CutContext context) { }
    public bool CanCut(Material copy, CutContext context)
    {
        var source = context.Source;
        if (source && source.shader && !Shaders.ContainsKey(source.shader.name) && !Custom(source) && SpsPatched(source))
            throw new InvalidOperationException("VRCFury's SPS patched this lilToon material before it had the portal cut (Echo can't add the cut to an SPS-patched shader). " +
                "Switch this material's shader to EchoPortals/lilToon (the version that matches it, e.g. EchoPortals/lilToonCutout). Installing again fixes only " +
                "the mesh's own material and Full Controller swaps, not a material that a VRCFury Toggle or another tool swaps onto the plug mesh. " +
                "lilToon variants Echo can't cut, such as Fur or Gem, can't be on a plug mesh that goes through the portal.");
        return Recognizes(source);
    }

    public void EnableCut(Material copy, CutContext context)
    {
        var source = context.Source;
        if (Shaders.TryGetValue(source.shader.name, out var name))
        {
            var shader = Shader.Find(name);
            if (!shader || !shader.isSupported)
                throw new InvalidOperationException($"Echo's lilToon shader didn't load ({name}). Check that lilToon is installed and reimport Echo Portals' Shaders/lilToon folder (in Assets/EchoPortals or Packages/com.nexrush.echo-portals).");
            // Shader assignment can drop RenderType. Restore only explicit overrides, including
            // Multi's tags. Material.renderQueue reads the effective queue and would lose -1.
            using (var original = new SerializedObject(source))
            {
                copy.shader = shader;
                copy.shaderKeywords = source.shaderKeywords;
                copy.renderQueue = original.FindProperty("m_CustomRenderQueue").intValue;
                var tags = original.FindProperty("stringTagMap");
                for (int i = 0; i < tags.arraySize; i++)
                {
                    var pair = tags.GetArrayElementAtIndex(i);
                    copy.SetOverrideTag(pair.FindPropertyRelative("first").stringValue,
                                        pair.FindPropertyRelative("second").stringValue);
                }
            }
        }
        // Size starts at the slider's zero pose. The menu default (1/7) puts it at 1x.
        copy.SetFloat(PortalShaderPatch.SizeProp, 0);
        copy.SetFloat(PortalShaderPatch.HideProp, 0);
        copy.SetFloat(CopyProp, 0);
        EditorUtility.SetDirty(copy);
    }

    public void MakeCopyVariant(Material wearer, Material copy, bool atBuild)
    {
        copy.SetFloat(CopyProp, 1);
        copy.SetOverrideTag("VRCFallback", "Hidden");
        EditorUtility.SetDirty(copy);
    }

    // Already compiled with the cut. Size and avatar scale belong on a build copy, never on the shared original.
    public Material PatchAtBuild(Material m, string path) => PortalBuildClips.Reuse(m, path);
    public bool OwnsCurve(string property) => property == "material." + CopyProp || PortalShaders.SharedControl(property);
    public bool SuffixBroken(Material m, string property) => false;
    public string Describe(Material m) => Unsupported(m) ? "  <- lilToon variant: can't be cut yet" : "";
    public string VersionInfo(Func<Type, string> version) =>
        "lilToon " + version(Type.GetType("lilToon.lilToonInspector, lilToon.Editor"));
}
