using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase.Editor.BuildPipeline;

// First Echo Portals step of a build, before VRCFury, NDMF or any optimizer touches the build copy: stop early, with a plain
// reason, when the portal can't come out right.
// - no portal bodies: Echo Portals is on the avatar, but no mesh has the portal's FrameA as root bone any more (a prefab
//   revert or a re-imported avatar puts the original root bones back), so nothing would be cut.
// - d4rk Avatar Optimizer set to optimize this avatar: it runs before the portal build steps (-1025, or -15 with Modular
//   Avatar), merges skinned meshes under ONE root bone per merged mesh (the cut needs FrameA on the wearer's meshes and
//   FrameB on each copy) and rebuilds the animator in its own folder. Not supported yet.
// d4rk is read by reflection (type and settings names as in d4rk 4.5), so the project compiles without it.
public static class PortalGuard
{
    const string D4rkPrefs = "d4rkpl4y3r_AvatarOptimizer_";

    public static Type D4rkType() => AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetType("d4rkAvatarOptimizer", false) ?? a.GetType("d4rkpl4y3r.AvatarOptimizer.d4rkAvatarOptimizer", false))
        .FirstOrDefault(t => t != null && typeof(Component).IsAssignableFrom(t));

    // null = OK to build
    public static string Problem(GameObject avatar)
    {
        var rig = avatar.transform.Find(PortalBuilder.RigName);
        if (!rig) return null;
        var problems = new List<string>();
        int bodies = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Count(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA");
        if (bodies == 0)
            problems.Add("Echo Portals is on this avatar, but none of its meshes is set up as a portal body any more (their root bone " +
                "isn't the portal's FrameA: a prefab revert or re-importing the avatar puts the original root bones back), so nothing " +
                "would be cut. Select the avatar, choose Tools > Echo Portals > Remove from selected avatar, then Install again.");
        var d4rk = D4rk(avatar);
        if (d4rk != null) problems.Add(d4rk);
        return problems.Count == 0 ? null : string.Join("\n", problems);
    }

    // mirrors d4rk's own build hook: does it optimize this avatar in this build?
    static string D4rk(GameObject avatar)
    {
        var type = D4rkType();
        if (type == null) return null;
        var comp = avatar.GetComponentsInChildren(type, false).FirstOrDefault();
        string how;
        if (comp == null)
        {
            if (!EditorPrefs.GetBool(D4rkPrefs + "DoOptimizeWithDefaultSettingsWhenNoComponent", false)) return null;
            how = "d4rk's \"Always Optimize on Upload\" setting is on, so it optimizes every avatar. Turn that setting off in d4rk's settings";
        }
        else
        {
            if (!ApplyOnUpload(comp)) return null;
            how = $"its component on '{AnimationUtility.CalculateTransformPath(comp.transform, avatar.transform)}' has \"Apply on Upload\" on. " +
                "Untick \"Apply on Upload\" on that component (or remove the component) for this avatar";
        }
        if (Application.isPlaying)
        {
            if (!EditorPrefs.GetBool(D4rkPrefs + "DoOptimizeInPlayMode", true)) return null;
            how += " (for play mode alone, turning off d4rk's \"Optimize in Play Mode\" setting is enough)";
        }
        return "d4rk Avatar Optimizer is set to optimize this avatar during the build: " + how + ", then build again. " +
            "Echo Portals doesn't work with d4rk yet: d4rk runs before the portal's build steps, merges meshes the portal has to " +
            "keep apart and rebuilds the animator, so the portal would come out broken.";
    }

    static bool ApplyOnUpload(Component comp)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        try
        {
            var t = comp.GetType();
            var p = t.GetProperty("ApplyOnUpload", F);
            if (p != null && p.PropertyType == typeof(bool)) return (bool)p.GetValue(comp);
            var f = t.GetField("ApplyOnUpload", F);
            if (f != null && f.FieldType == typeof(bool)) return (bool)f.GetValue(comp);
        }
        catch { }
        return true;   // unknown d4rk version: assume it runs
    }
}

public sealed class PortalGuardBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => -999999;   // right after the build log opens (-1000000); before VRCFury (-10000), NDMF and d4rk (-1025 / -15)
    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        string problem;
        try { problem = PortalGuard.Problem(avatar); }
        catch (Exception e) { Debug.LogWarning("[Echo Portals] pre-check couldn't run: " + e.Message); return true; }
        if (problem == null) return true;
        PortalLog.Failed("pre-check", new Exception(problem));
        return false;
    }
}
