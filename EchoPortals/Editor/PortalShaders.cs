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
    internal static readonly PortalLilToon LilToon = new PortalLilToon();
    static readonly IPortalShaderBackend[] Backends = { Poiyomi, LilToon };

    // Locked or patched shaders can lose their family name. Check every cut marker first.
    public static IPortalShaderBackend For(Material m) => Cut(m) ?? Named(m);

    public static IPortalShaderBackend Cut(Material m)
    {
        if (!m) return null;
        foreach (var backend in Backends) if (backend.IsCut(m)) return backend;
        // An exit is also a converted material for patching, swap matching and validation.
        return LilToon.Inverted(m) ? LilToon : null;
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

    // Only fully detached, unlocked materials may be written, even when refreshing a cache entry.
    public static Material SaveCopy(Material tmp, string path, Material existing)
    {
        if (PortalPoiyomi.Locked(tmp)) throw new InvalidOperationException(PortalPoiyomi.UnlockFailure(tmp));
        if (existing)
        {
            tmp.name = existing.name;
            EditorUtility.CopySerialized(tmp, existing);
            EditorUtility.SetDirty(existing);
            return existing;
        }
        tmp.name = System.IO.Path.GetFileNameWithoutExtension(path);
        AssetDatabase.CreateAsset(tmp, path);
        return tmp;
    }

    // A null assetPath means an embedded material (e.g. in an FBX). Variants always pass the
    // wearer's asset path, including when splitting copies on a legacy rig.
    public static bool CopyForInstall(IPortalShaderBackend backend, Material source, string assetPath, string path, Material existing = null)
    {
        // A legacy copy variant may itself have been locked since the last install.
        var input = existing ? existing : source;
        if (PortalPoiyomi.Locked(input))
        {
            var tmp = PortalPoiyomi.DetachedCopy(input, existing ? existing.name : System.IO.Path.GetFileNameWithoutExtension(path));
            if (!tmp)
            {
                Debug.LogWarning("[Echo Portals] " + PortalPoiyomi.UnlockFailure(input), input);
                return false;
            }
            try
            {
                EnsureFolder();
                SaveCopy(tmp, path, existing);
            }
            finally { if (!EditorUtility.IsPersistent(tmp)) UnityEngine.Object.DestroyImmediate(tmp); }
            return true;
        }
        if (existing) return true;
        EnsureFolder();
        if (backend.CopyAssetOnInstall && assetPath != null) return AssetDatabase.CopyAsset(assetPath, path);
        AssetDatabase.CreateAsset(new Material(source), path);
        return true;

        void EnsureFolder() => PortalPaths.Ensure(System.IO.Path.GetDirectoryName(path).Replace('\\', '/'));
    }

    public static bool TryEnableCut(IPortalShaderBackend backend, Material copy, CutContext context)
    {
        // A Material Variant takes its shader from its parent, so switching the copy to Echo's shader wouldn't stick (a
        // variant's lilToon copy stayed uncut: "the cut settings didn't stick" at build). Flatten the copy first: it keeps
        // every value it shows now and stops following the parent. The source stays a variant.
        if (copy.parent) copy.parent = null;
        backend.PrepareCut(copy, context);
        if (!backend.CanCut(copy, context)) return false;
        backend.EnableCut(copy, context);
        return true;
    }

    // Size and Hide are Echo animations shared by the two sides. Copy is private to each material.
    public static bool SharedControl(string property) =>
        property == "material." + PortalShaderPatch.SizeProp || property == "material." + PortalShaderPatch.HideProp;

    // A material from either family can arrive via a swap in a different clip.
    // Mirror and Check must agree about which curves belong to the cut.
    public static Func<Renderer, EditorCurveBinding, bool> PrivateCurves(AnimationClip[] clips)
    {
        var swaps = new Lazy<ILookup<string, Material>>(() =>
            (from clip in clips
             from b in AnimationUtility.GetObjectReferenceCurveBindings(clip)
             where b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal)
             from key in AnimationUtility.GetObjectReferenceCurve(clip, b)
             let m = key.value as Material
             where m != null
             select (b.path, m)).ToLookup(x => x.path, x => x.m));

        return (renderer, binding) =>
        {
            string property = binding.propertyName;
            if (SharedControl(property)) return false; // Size and Hide are mirrored by Echo itself
            if (!LilToon.OwnsCurve(property) && !Poiyomi.OwnsCurve(property)) return false;

            var materials = renderer.sharedMaterials.Concat(swaps.Value[binding.path]);
            if (LilToon.OwnsCurve(property)) return materials.Any(LilToon.Recognizes);

            // Poiyomi reserves every name containing Dissolve. Prefer a real lilToon
            // property, including layer vectors such as material._Main2ndDissolveParams.z.
            string name = property.Substring("material.".Length).Split('.')[0];
            if (materials.Any(m => LilToon.Recognizes(m) && m.HasProperty(name))) return false;
            // Preserve the old Poiyomi exclusion on a blank or unknown body.
            return !materials.Any(LilToon.Recognizes) || materials.Any(m => For(m) == Poiyomi);
        };
    }

    public static bool SuffixBroken(Material m, string property) => (For(m) ?? Poiyomi).SuffixBroken(m, property);
    public static string Names => string.Join(" or ", Backends.Select(b => b.Name))
        + " (Poiyomi Toon 9.3/10, Pro 10/11, or lilToon Opaque, Cutout, Transparent and Multi, with or without Outline)";
    public static string Describe(Material m) => (LilToon.Unsupported(m) ? LilToon : For(m) ?? Poiyomi).Describe(m);
    public static string Versions(Func<Type, string> version, GameObject avatar)
    {
        var usesLil = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Any(r => r.sharedMaterials.Any(m => LilToon.Recognizes(m) || LilToon.Unsupported(m)));
        return Poiyomi.VersionInfo(version) + (usesLil ? " | " + LilToon.VersionInfo(version) : "");
    }
}
