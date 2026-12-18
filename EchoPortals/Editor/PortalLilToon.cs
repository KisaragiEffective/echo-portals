using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

// Optional custom shaders. The lilToon importer supplies the stock properties and passes.
internal sealed class PortalLilToon : IPortalShaderBackend
{
    const string Prefix = "EchoPortals/lilToon";
    const string CopyProp = "_PortalCopy";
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

    public string Name => "lilToon";
    static bool Custom(Material m) => m && m.shader && Shaders.ContainsValue(m.shader.name);
    public bool Recognizes(Material m) => m && m.shader && (Shaders.ContainsKey(m.shader.name) || Custom(m));
    public bool Unsupported(Material m) => m && m.shader && m.shader.name.Contains("lilToon") && !Recognizes(m);

    public bool IsCut(Material m) => Custom(m) && m.HasProperty(CopyProp) && m.GetFloat(CopyProp) == 0;
    public bool Inverted(Material m, bool checkProperty = true) =>
        Custom(m) && m.HasProperty(CopyProp) && m.GetFloat(CopyProp) == 1;

    public bool CopyAssetOnInstall => false;
    public Material NewBuildCopy(Material source) => new Material(source);
    public void PrepareCut(Material copy, CutContext context) { }
    public bool CanCut(Material copy, CutContext context) => Recognizes(context.Source);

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

    public Material PatchAtBuild(Material m) => null; // already compiled with the cut
    public bool OwnsCurve(string property) => property == "material." + CopyProp || PortalShaders.SharedControl(property);
    public bool SuffixBroken(Material m, string property) => false;
    public string Describe(Material m) => Unsupported(m) ? "  <- lilToon variant: can't be cut yet" : "";
    public string VersionInfo(Func<Type, string> version) =>
        "lilToon " + version(Type.GetType("lilToon.lilToonInspector, lilToon.Editor"));
}
