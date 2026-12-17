using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

internal enum CutStage { Body, InstallSwap, BuildSwap }

internal readonly struct CutContext
{
    public readonly CutStage Stage;
    public readonly Material Source;
    public readonly List<string> Conflicts;

    public CutContext(CutStage stage, Material source, List<string> conflicts = null)
    {
        Stage = stage;
        Source = source;
        Conflicts = conflicts;
    }
}

internal interface IPortalShaderBackend
{
    string Name { get; }
    bool Recognizes(Material m);   // shader name only, including uncut materials
    bool IsCut(Material m);
    bool Inverted(Material m, bool checkProperty = true);

    // Install can duplicate the .mat or start from new Material(source). Build copies are always
    // prepared in memory before import. The original is still available when changing shaders.
    bool CopyAssetOnInstall { get; }
    Material NewBuildCopy(Material source);
    void PrepareCut(Material copy, CutContext context);
    bool CanCut(Material unlocked, CutContext context);
    void EnableCut(Material copy, CutContext context);
    void MakeCopyVariant(Material wearer, Material copy, bool atBuild);
    Material PatchAtBuild(Material m);   // null skips the late patch and its size fixup

    bool OwnsCurve(string property);
    bool SuffixBroken(Material m, string property);
    string Describe(Material m);
    string VersionInfo(Func<Type, string> version);
}

internal static class PortalShaders
{
    internal static readonly PortalPoiyomi Poiyomi = new PortalPoiyomi();
    static readonly IPortalShaderBackend[] Backends = { Poiyomi };

    // Locked or patched shaders can lose their family name. Check every cut marker first.
    public static IPortalShaderBackend For(Material m) => Cut(m) ?? Named(m);

    public static IPortalShaderBackend Cut(Material m)
    {
        if (!m) return null;
        foreach (var backend in Backends) if (backend.IsCut(m)) return backend;
        return null;
    }

    // Keep name-only filters (e.g. clone and twin slots) distinct from marker detection.
    public static IPortalShaderBackend Named(Material m)
    {
        if (!m) return null;
        foreach (var backend in Backends) if (backend.Recognizes(m)) return backend;
        return null;
    }

    public static bool NeedsCut(Material m) => Cut(m) == null && Named(m) != null;

    // Historically the installer tried every slot, including unnamed locked shaders, compatible
    // third-party properties and Unlit/Color. Only install probes unknowns this way.
    public static IPortalShaderBackend ForInstall(Material m) => For(m) ?? Poiyomi;

    // A null assetPath means an embedded material (e.g. in an FBX). Variants always pass the
    // wearer's asset path, including when splitting copies on a legacy rig.
    public static bool CopyForInstall(IPortalShaderBackend backend, Material source, string assetPath, string path)
    {
        if (backend.CopyAssetOnInstall && assetPath != null) return AssetDatabase.CopyAsset(assetPath, path);
        AssetDatabase.CreateAsset(new Material(source), path);
        return true;
    }

    public static bool TryEnableCut(IPortalShaderBackend backend, Material copy, CutContext context)
    {
        backend.PrepareCut(copy, context);
        if (!backend.CanCut(copy, context)) return false;
        backend.EnableCut(copy, context);
        return true;
    }

    // A material curve is renderer-wide. Keep the old exclusion even on a currently blank body.
    public static bool OwnsCurve(Renderer renderer, string property)
    {
        if (Backends.Length == 1) return Backends[0].OwnsCurve(property);
        bool known = false;
        foreach (var m in renderer.sharedMaterials)
        {
            var backend = For(m);
            if (backend == null) continue;
            known = true;
            if (backend.OwnsCurve(property)) return true;
        }
        return !known && Poiyomi.OwnsCurve(property);
    }

    public static bool SuffixBroken(Material m, string property) => (For(m) ?? Poiyomi).SuffixBroken(m, property);
    public static string Names => string.Join(" or ", Backends.Select(b => b.Name));
    public static string Describe(Material m) => (For(m) ?? Poiyomi).Describe(m);
    public static string Versions(Func<Type, string> version) => string.Join(" | ", Backends.Select(b => b.VersionInfo(version)));
}
