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
// - "off equals on": a part an Echo Portals menu toggle animates already sits at the toggle's ON value in the scene, so it
//   stays that way with the toggle off (VRCFury takes each toggle's off values from the scene), e.g. a ring switched on or
//   Freeze To World unticked on SpotA by hand. Only Echo Portals' own toggle clips are checked. A part with two states
//   (switched on/off, ticked/unticked, a 0/1 weight) is put back to off on the build copy with a warning (Repair); only
//   other values (a position, a slider) still stop the build.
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
            problems.Add("Echo Portals is on this avatar, but none of its meshes is set up as a portal body (no mesh has the portal's " +
                "FrameA as root bone), so nothing would be cut. Either nothing could be cut when it was installed (the portal needs " +
                $"{PortalShaders.Names} on the parts that go through), or a prefab revert / re-imported avatar put the original root bones back. " +
                "Select the avatar, choose Tools > Echo Portals > Remove from selected avatar, then Install again: the installer " +
                "says which shaders it can't cut.");
        // its own try: if it can't run, the other checks still do
        List<string> stuck;
        try { stuck = StuckToggles(avatar, out var unreadable); if (unreadable.Count > 0) Debug.LogWarning("[Echo Portals] pre-check couldn't read these menu toggles (newer VRCFury?), not checked: " + string.Join(", ", unreadable)); }
        catch (Exception e) { Debug.LogWarning("[Echo Portals] pre-check: the menu toggle check couldn't run: " + e.Message); stuck = new List<string>(); }
        if (stuck.Count > 0)
            problems.Add("These parts of Echo Portals menu toggles are already set in the scene the way the toggle sets them when " +
                "on, so they would stay that way with the toggle off (VRCFury takes each toggle's \"off\" from the scene):\n  - " +
                string.Join("\n  - ", stuck) + "\nPut them back (or Remove Echo Portals from the avatar and Install it again), and " +
                "try the portals out with the menu in play mode instead of changing the portal objects in the scene."); 
        var d4rk = D4rk(avatar);
        if (d4rk != null) problems.Add(d4rk);
        return problems.Count == 0 ? null : string.Join("\n", problems);
    }

    // "off equals on": VRCFury records every toggle's off (default) values from the scene when it builds, so a part whose
    // animated value already sits at the toggle's ON value in the scene stays that way with the toggle off (a ring switched
    // on in the scene, Freeze To World unticked on SpotA while placing it, ...). Every Echo Portals toggle leaves its parts in
    // the OFF pose in the scene, the default-on Arrows included, so the rule holds for each binding of Echo Portals' own
    // toggle clips (under PortalPaths.Generated). Toggles with other clips (made by the user) are skipped: one of those may
    // legitimately keep a part at the value it already has. Only constant clip values the editor can read back are compared
    // (sliders, material curves and swaps are skipped). unreadable = toggles whose VRCFury data couldn't be read.
    public static List<string> StuckToggles(GameObject avatar, out List<string> unreadable) => StuckToggles(avatar, out unreadable, null);

    // repaired != null: a part with only two states (on/off, ticked/unticked, a 0/1 weight) is put back to its off state on
    // this object and listed there instead of in the result. Only ever on a build copy (see Repairable).
    static List<string> StuckToggles(GameObject avatar, out List<string> unreadable, List<string> repaired)
    {
        var stuck = new List<string>();
        unreadable = new List<string>();
        var rig = avatar.transform.Find(PortalBuilder.RigName);
        if (!rig) return stuck;
        foreach (var m in rig.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (!m || m.GetType().FullName != "VF.Model.VRCFury") continue;
            var content = m.GetType().GetField("content")?.GetValue(m);
            if (content == null || content.GetType().Name != "Toggle") continue;
            if (content.GetType().GetField("slider")?.GetValue(content) is bool slider && slider) continue;
            var name = content.GetType().GetField("name")?.GetValue(content) as string ?? "?";
            var clips = ToggleClips(content);
            if (clips == null) { unreadable.Add(name); continue; }
            foreach (var clip in clips.Where(c => AssetDatabase.GetAssetPath(c).StartsWith(PortalPaths.Generated + "/", StringComparison.Ordinal)))
                foreach (var b in AnimationUtility.GetCurveBindings(clip))
                {
                    var curve = AnimationUtility.GetEditorCurve(clip, b);
                    if (curve == null || curve.length == 0) continue;
                    float on = curve.keys[0].value;
                    if (curve.keys.Any(k => Mathf.Abs(k.value - on) > 1e-4f)) continue;   // not a constant pose
                    if (!TryRead(avatar, b, out float now)) continue;
                    if (Mathf.Abs(now - on) > 1e-4f) continue;
                    if (repaired != null && TrySetOff(avatar, b, on)) { repaired.Add($"'{name}': {Describe(b, on)}"); continue; }
                    stuck.Add($"'{name}': {Describe(b, on)}");
                }
        }
        return stuck;
    }

    // the scene value of an animated property; components AnimationUtility can't read (VRC constraints) via their
    // serialized field
    public static bool TryRead(GameObject avatar, EditorCurveBinding b, out float value)
    {
        if (AnimationUtility.GetFloatValue(avatar, b, out value)) return true;
        value = 0;
        if (!typeof(Component).IsAssignableFrom(b.type)) return false;
        var t = string.IsNullOrEmpty(b.path) ? avatar.transform : avatar.transform.Find(b.path);
        var comp = t ? t.GetComponent(b.type) : null;
        if (!comp) return false;
        var p = new SerializedObject(comp).FindProperty(b.propertyName);
        if (p == null) return false;
        switch (p.propertyType)
        {
            case SerializedPropertyType.Boolean: value = p.boolValue ? 1 : 0; return true;
            case SerializedPropertyType.Float: value = p.floatValue; return true;
            case SerializedPropertyType.Integer: value = p.intValue; return true;
            default: return false;
        }
    }

    // the build works on a copy: the upload's clone, or the play-mode instance (reset when play mode ends). Never the scene.
    public static bool Repairable(GameObject avatar) =>
        avatar && (Application.isPlaying || avatar.name.EndsWith("(Clone)", StringComparison.Ordinal)) && !EditorUtility.IsPersistent(avatar);

    // Echo's parts left in their "on" state in the scene, put back to "off" on the build copy. Returns what was put back.
    public static List<string> Repair(GameObject avatar)
    {
        var repaired = new List<string>();
        if (!Repairable(avatar)) return repaired;
        StuckToggles(avatar, out _, repaired);
        return repaired;
    }

    // off = the other of exactly two states; anything else (a position, a slider) is left alone and still stops the build
    static bool TrySetOff(GameObject avatar, EditorCurveBinding b, float on)
    {
        bool zeroOne = Mathf.Abs(on) < 1e-4f || Mathf.Abs(on - 1) < 1e-4f;
        if (!zeroOne) return false;
        var t = string.IsNullOrEmpty(b.path) ? avatar.transform : avatar.transform.Find(b.path);
        if (!t) return false;
        if (b.type == typeof(GameObject) && b.propertyName == "m_IsActive") { t.gameObject.SetActive(on < 0.5f); return true; }
        if (!typeof(Component).IsAssignableFrom(b.type)) return false;
        var comp = t.GetComponent(b.type);
        if (!comp) return false;
        var so = new SerializedObject(comp);
        var p = so.FindProperty(b.propertyName);
        if (p == null) return false;
        if (p.propertyType == SerializedPropertyType.Boolean) p.boolValue = on < 0.5f;
        else if (p.propertyType == SerializedPropertyType.Float && b.propertyName.EndsWith("Weight", StringComparison.Ordinal)) p.floatValue = on < 0.5f ? 1 : 0;
        else return false;
        so.ApplyModifiedPropertiesWithoutUndo();
        return true;
    }

    // the toggle's animation clips; null = its VRCFury data couldn't be read
    static List<AnimationClip> ToggleClips(object content)
    {
        var state = content.GetType().GetField("state")?.GetValue(content);
        if (!(state?.GetType().GetField("actions")?.GetValue(state) is System.Collections.IList actions)) return null;
        var clips = new List<AnimationClip>();
        foreach (var a in actions)
        {
            if (a == null || a.GetType().Name != "AnimationClipAction") continue;
            var g = a.GetType().GetField("clip")?.GetValue(a);
            var clip = g?.GetType().GetField("objRef")?.GetValue(g) as AnimationClip;
            if (!clip && g?.GetType().GetField("id")?.GetValue(g) is string id && id.Length > 0)
                clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(AssetDatabase.GUIDToAssetPath(id.Split('|')[0]));
            if (clip) clips.Add(clip);
        }
        return clips;
    }

    static string Describe(EditorCurveBinding b, float on)
    {
        string path = string.IsNullOrEmpty(b.path) ? "(avatar root)" : b.path;
        if (b.type == typeof(GameObject) && b.propertyName == "m_IsActive")
            return $"'{path}' is switched {(on > 0.5f ? "ON" : "OFF")} in the scene, which is what the toggle does when on";
        if (b.propertyName == "FreezeToWorld")
            return $"'Freeze To World' on the {b.type.Name} of '{path}' is {(on > 0.5f ? "ticked" : "unticked")} in the scene, which is what the toggle does when on (it must be {(on > 0.5f ? "unticked" : "ticked")})";
        return $"{b.type.Name}.{b.propertyName} on '{path}' is {on:0.###} in the scene, the value the toggle sets when on";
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
            var where = comp.transform == avatar.transform ? "the avatar's root object" : $"'{AnimationUtility.CalculateTransformPath(comp.transform, avatar.transform)}'";
            how = $"its component on {where} has \"Apply on Upload\" on. " +
                "Untick \"Apply on Upload\" on that component (or remove the component) for this avatar";
        }
        if (Application.isPlaying)
        {
            if (!EditorPrefs.GetBool(D4rkPrefs + "DoOptimizeInPlayMode", true)) return null;
            if (D4rkRanThisPlaySession()) return null;   // d4rk optimizes only the first avatar of a play session
            how += " (for play mode alone, turning off d4rk's \"Optimize in Play Mode\" setting is enough)";
        }
        return "d4rk Avatar Optimizer is set to optimize this avatar during the build: " + how + ", then build again. " +
            "Echo Portals doesn't work with d4rk yet: d4rk runs before the portal's build steps, merges meshes the portal has to " +
            "keep apart and rebuilds the animator, so the portal would come out broken.";
    }

    static bool D4rkRanThisPlaySession()
    {
        try
        {
            var hook = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("d4rkpl4y3r.AvatarOptimizer.AvatarBuildHook", false)).FirstOrDefault(t => t != null);
            var f = hook?.GetField("didRunInPlayMode", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
            return f != null && f.FieldType == typeof(bool) && (bool)f.GetValue(null);
        }
        catch { return false; }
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
        try { PortalLegacy.UpgradeInPlace(avatar, building: true); }
        catch (PortalLegacy.RestoreFailed e) { PortalLog.Failed("install material upgrade", e); return false; }
        catch (Exception e) { Debug.LogWarning("[Echo Portals] Couldn't prepare or back up the install materials. Echo will try build copies later in the build. " + e.Message); }
        var repaired = new List<string>();
        try { repaired = PortalGuard.Repair(avatar); }
        catch (Exception e) { Debug.LogWarning("[Echo Portals] pre-check: couldn't put the portal parts back to off: " + e.Message); }
        string done = repaired.Count == 0 ? "" : "These parts of Echo Portals menu toggles were left in their \"on\" state in the scene:\n  - " +
            string.Join("\n  - ", repaired);
        string problem;
        try { problem = PortalGuard.Problem(avatar); }
        catch (Exception e) { Debug.LogWarning("[Echo Portals] pre-check couldn't run: " + e.Message); problem = null; }
        if (problem == null)
        {
            if (done.Length > 0)
                Debug.LogWarning("[Echo Portals] " + done + "\nThis build puts them back to \"off\" (your scene isn't changed), so the toggles still " +
                    "switch off. To stop seeing this, switch them back in the scene (or Remove Echo Portals and Install it again), and " +
                    "try the portals out with the menu in play mode.");
            return true;
        }
        PortalLog.Failed("pre-check", new Exception(problem + (done.Length > 0 ? "\nOnly the parts above stop the build. Echo put the following back to off on this build by itself. " + done : "")));
        return false;
    }
}
