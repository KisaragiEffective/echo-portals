using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Dynamics.Constraint.Components;

// Menu for the portal rig: three VRCFury toggles cloned from an existing toggle on the avatar (cloning keeps VRCFury's
// SerializeReference content intact). Rest state = portal off, both portals frozen in the world.
// Portal off, the blue frame (root bone of all your portal bodies) rides your head instead of its portal (Follow): VRChat
// culls you for remote players by those bodies' bounds, which live in the frame's space, so a frame parked at its portal
// (or 100 m out, as up to 0.2.3) made you vanish for everyone else. Its cut plane is then D in front of your face.
public static class PortalMenu
{
    const float Off = 100f;   // frames this far IN FRONT of their portal: no body point ever reaches the cut

    public static string Add(GameObject root, string clipFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new InvalidOperationException("build the portal rig first");
        var pA = rig.Find("PortalA"); var pB = rig.Find("PortalB");
        var frameA = PortalBuilder.Frame(pA); var frameB = PortalBuilder.Frame(pB);
        var flip = pB.Find("Flip"); var copy = pB.Find("Copy");
        var rings = new[] { pA.Find("Ring"), pB.Find("Ring") };
        var template = Template(root);

        // rest state in the scene
        frameA.localPosition = new Vector3(0, 0, Off); frameB.localPosition = new Vector3(0, 0, Off);
        flip.gameObject.SetActive(false); copy.gameObject.SetActive(false);
        foreach (var r in rings) r.gameObject.SetActive(false);
        foreach (var p in new[] { pA, pB }) p.GetComponent<VRCParentConstraint>().FreezeToWorld = true;
        Follow(root.transform, frameA);

        EnsureFolder(clipFolder);
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root.transform);
        var on = Clip(clipFolder, "PortalOn", c =>
        {
            foreach (var t in new[] { flip, copy }.Concat(rings)) Set(c, P(t), typeof(GameObject), "m_IsActive", 1);
            Set(c, P(frameA), typeof(Transform), "m_LocalPosition.z", -PortalBuilder.D);
            Set(c, P(frameB), typeof(Transform), "m_LocalPosition.z", -PortalBuilder.D);
        });
        var placeA = Clip(clipFolder, "PlaceA", c => Set(c, P(pA), typeof(VRCParentConstraint), "FreezeToWorld", 0));
        var placeB = Clip(clipFolder, "PlaceB", c => Set(c, P(pB), typeof(VRCParentConstraint), "FreezeToWorld", 0));

        Toggle(template, rig.gameObject, $"{menu}/Portal On", on);
        Toggle(template, pA.gameObject, $"{menu}/Place A (right hand)", placeA);
        Toggle(template, pB.gameObject, $"{menu}/Place B (left hand)", placeB);
        return $"menu {menu}: Portal On, Place A, Place B (" + (template ? $"cloned from {template.gameObject.name})" : "made with VRCFury's API)");
    }

    // Portal off: the blue frame follows the head, turned as the avatar root is at install (PortalBuilder.AlignSdf turns SDF
    // face directions into that space), so the bodies' bounds hold you. Portal on switches the constraint off and puts the
    // frame back at its portal (clip curves added at build, PortalBuildBounds.Follow; IsActive alone would leave the head's
    // pose on the frame). Rest values = the on pose.
    // The cut is a cylinder along the frame's z (radius up to the Size slider's 1.2 m, from D - 1 out), and a skinned mesh's
    // space ignores scale, so it doesn't grow with a scaled avatar. The frame therefore sits Lift above the head (turning
    // with the head; at build it follows a point under the head, PortalBuildBounds.Follow, so the lift also grows with an
    // avatar scaled up in game): every point of the body is closer to the head than its reach, so it stays at least
    // Lift - reach (>= 1.5 m, more on a scaled-up avatar) from the cylinder's axis, whichever way the head turns. keepTurn: an existing follow on the head keeps the turn it got at install (its SDF faces were turned to it).
    public static VRCParentConstraint Follow(Transform root, Transform frame, bool keepTurn = false)
    {
        var anim = root.GetComponent<Animator>();
        var head = anim && anim.isHuman ? anim.GetBoneTransform(HumanBodyBones.Head) : null;
        if (!head) throw new InvalidOperationException("the avatar's humanoid rig has no head bone");
        if (!frame.TryGetComponent<VRCParentConstraint>(out var c)) c = frame.gameObject.AddComponent<VRCParentConstraint>();
        var turn = keepTurn && c.Sources.Count == 1 && c.Sources[0].SourceTransform == head ? c.Sources[0].ParentRotationOffset
            : (Quaternion.Inverse(head.rotation) * root.rotation).eulerAngles;
        var lift = head.InverseTransformVector(root.up * Lift(anim, head));
        c.Sources.Clear();
        c.Sources.Add(new VRCConstraintSource(head, 1f, lift, turn));
        c.enabled = true; c.GlobalWeight = 1; c.SolveInLocalSpace = false; c.Locked = true; c.FreezeToWorld = false; c.RebakeOffsetsWhenUnfrozen = false; c.IsActive = true;
        c.PositionAtRest = new Vector3(0, 0, -PortalBuilder.D); c.RotationAtRest = Vector3.zero;
        EditorUtility.SetDirty(c);
        return c;
    }

    // how far above the head the portal-off frame sits (world units at install): the body's reach from the head (farthest
    // humanoid bone, +10% for mesh past the bones) plus the widest cut (1.2 m) and a margin
    public static float Lift(Animator anim, Transform head)
    {
        float reach = 0;
        foreach (HumanBodyBones b in Enum.GetValues(typeof(HumanBodyBones)))
            if (b != HumanBodyBones.LastBone && anim.GetBoneTransform(b) is Transform t) reach = Mathf.Max(reach, Vector3.Distance(t.position, head.position));
        return reach * 1.1f + PortalBuilder.RingRadius * PortalSize.Max + 0.3f;
    }

    // test hook: true = ignore toggles on the avatar and always use VRCFury's public API
    public static bool ForceApi;

    // an existing VRCFury toggle with an animation clip, cloned so every VRCFury field keeps a valid value; null = none on
    // the avatar, then new toggles are made with VRCFury's public API (com.vrcfury.api.FuryComponents.CreateToggle)
    static MonoBehaviour Template(GameObject root) => ForceApi ? null :
        root.GetComponentsInChildren<MonoBehaviour>(true).FirstOrDefault(c => c && c.GetType().FullName == "VF.Model.VRCFury"
            && c.GetType().GetField("content")?.GetValue(c)?.GetType().Name == "Toggle"
            && ((State(c)?.GetType().GetField("actions")?.GetValue(State(c)) as System.Collections.IList)?.Cast<object>().Any(a => a.GetType().Name == "AnimationClipAction") ?? false));

    static void NewToggle(GameObject host, AnimationClip clip)
    {
        var api = Type.GetType("com.vrcfury.api.FuryComponents, com.vrcfury.api")
                  ?? throw new InvalidOperationException("VRCFury's public API (com.vrcfury.api) wasn't found: update VRCFury");
        try
        {
            var toggle = api.GetMethod("CreateToggle").Invoke(null, new object[] { host });
            var actions = toggle.GetType().GetMethod("GetActions").Invoke(toggle, null);
            actions.GetType().GetMethod("AddAnimationClip").Invoke(actions, new object[] { clip });
        }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
    }

    public static void AddToggle(GameObject host, string name, AnimationClip clip, bool defaultOn = false, bool saved = false, bool localOnly = false, bool slider = false, float defaultSlider = 0f)
    {
        var root = host.GetComponentInParent<VRC.SDK3.Avatars.Components.VRCAvatarDescriptor>(true).gameObject;
        Toggle(Template(root), host, name, clip, defaultOn, saved, localOnly, slider, defaultSlider);
    }

    static object State(MonoBehaviour c) { var content = c.GetType().GetField("content")?.GetValue(c); return content?.GetType().GetField("state")?.GetValue(content); }

    static void Toggle(MonoBehaviour template, GameObject host, string name, AnimationClip clip, bool defaultOn = false, bool saved = false, bool localOnly = false, bool slider = false, float defaultSlider = 0f)
    {
        if (template)
        {
            UnityEditorInternal.ComponentUtility.CopyComponent(template);
            UnityEditorInternal.ComponentUtility.PasteComponentAsNew(host);
        }
        else NewToggle(host, clip);
        var c = host.GetComponents<MonoBehaviour>().Last(x => x && x.GetType().FullName == "VF.Model.VRCFury");
        var content = c.GetType().GetField("content").GetValue(c);
        void F(string f, object v) => content.GetType().GetField(f).SetValue(content, v);
        F("name", name); F("slider", slider); F("saved", saved); F("defaultOn", defaultOn); F("useGlobalParam", false); F("globalParam", "");
        F("enableIcon", false); F("defaultSliderValue", defaultSlider); F("includeInRest", false); F("exclusiveOffState", false); F("enableExclusiveTag", false);
        void Opt(string f, object v) => content.GetType().GetField(f)?.SetValue(content, v);   // fields a cloned user toggle may carry
        Opt("securityEnabled", false); Opt("enableDriveGlobalParam", false); Opt("hasExitTime", false);
        F("separateLocal", false); F("hasTransition", false); F("holdButton", false); F("invertRestLogic", false); F("resetPhysbones", new System.Collections.Generic.List<GameObject>());
        var actions = (System.Collections.IList)State(c).GetType().GetField("actions").GetValue(State(c));
        var action = actions.Cast<object>().First(a => a.GetType().Name == "AnimationClipAction");
        actions.Clear(); actions.Add(action);
        action.GetType().GetField("localOnly")?.SetValue(action, localOnly);
        action.GetType().GetField("remoteOnly")?.SetValue(action, false);
        var guidClip = action.GetType().GetField("clip").GetValue(action);
        string path = AssetDatabase.GetAssetPath(clip);
        guidClip.GetType().GetField("objRef").SetValue(guidClip, clip);
        guidClip.GetType().GetField("id").SetValue(guidClip, AssetDatabase.AssetPathToGUID(path) + "|" + path);
        EditorUtility.SetDirty(c);
    }

    // the clip of a VRCFury toggle anywhere on the avatar (null if none)
    public static AnimationClip ToggleClip(GameObject root, string name)
    {
        foreach (var m in root.GetComponentsInChildren<MonoBehaviour>(true))
        {
            if (!m || m.GetType().FullName != "VF.Model.VRCFury" || FuryName(m) != name) continue;
            var state = State(m);
            if (!(state?.GetType().GetField("actions")?.GetValue(state) is System.Collections.IList actions)) continue;
            foreach (var a in actions)
            {
                if (a == null || a.GetType().Name != "AnimationClipAction") continue;
                var g = a.GetType().GetField("clip")?.GetValue(a);
                if (g?.GetType().GetField("objRef")?.GetValue(g) is AnimationClip clip) return clip;
                var id = g?.GetType().GetField("id")?.GetValue(g) as string;
                if (!string.IsNullOrEmpty(id)) { var c = AssetDatabase.LoadAssetAtPath<AnimationClip>(AssetDatabase.GUIDToAssetPath(id.Split('|')[0])); if (c) return c; }
            }
        }
        return null;
    }

    public static string FuryName(MonoBehaviour m) =>
        m.GetType().GetField("content")?.GetValue(m) is object c ? c.GetType().GetField("name")?.GetValue(c) as string : null;

    // removes the host's VRCFury components that match (toggles by name, full controllers by the controller GUID in their JSON)
    public static int RemoveFury(GameObject host, Func<MonoBehaviour, bool> match)
    {
        var gone = host.GetComponents<MonoBehaviour>().Where(m => m && m.GetType().FullName == "VF.Model.VRCFury" && match(m)).ToArray();
        foreach (var m in gone) UnityEngine.Object.DestroyImmediate(m);
        return gone.Length;
    }

    // drops curves on removed objects (exact path, or anything under a path ending in "/") from the rig clips in a folder
    public static int DropCurves(string clipFolder, IEnumerable<string> paths)
    {
        var list = paths.ToList(); int n = 0;
        bool Gone(string p) => list.Any(x => x.EndsWith("/") ? p.StartsWith(x, StringComparison.Ordinal) : p == x);
        foreach (var name in new[] { "PortalOn", "Reach", "Upright", "Arrows", "Size", "PlaceB" })
        {
            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>($"{clipFolder}/{name}.anim");
            if (!clip) continue;
            foreach (var b in AnimationUtility.GetCurveBindings(clip).Where(b => Gone(b.path)).ToArray()) { AnimationUtility.SetEditorCurve(clip, b, null); n++; }
            EditorUtility.SetDirty(clip);
        }
        return n;
    }

    public static bool HasToggle(GameObject host, string name) =>
        host.GetComponents<MonoBehaviour>().Any(m => m && m.GetType().FullName == "VF.Model.VRCFury"
            && m.GetType().GetField("content")?.GetValue(m) is object c && c.GetType().GetField("name")?.GetValue(c) as string == name);

    public static AnimationClip Clip(string folder, string name, Action<AnimationClip> fill)
    {
        // reinstall: refill the existing clip (same GUID) instead of piling up "PlaceA 1", "PlaceA 2", ...
        var path = $"{folder}/{name}.anim";
        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        if (clip) { clip.ClearCurves(); fill(clip); EditorUtility.SetDirty(clip); return clip; }
        clip = new AnimationClip { name = name };
        fill(clip);
        AssetDatabase.CreateAsset(clip, path);
        return clip;
    }

    static void Set(AnimationClip c, string path, Type type, string prop, float v) =>
        AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(path, type, prop), AnimationCurve.Constant(0, 1f / 60f, v));

    static void EnsureFolder(string path)
    {
        if (AssetDatabase.IsValidFolder(path)) return;
        var parent = System.IO.Path.GetDirectoryName(path).Replace('\\', '/');
        EnsureFolder(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(path));
    }
}
