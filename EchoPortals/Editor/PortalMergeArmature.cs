using System;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Modular Avatar's Merge Armature, read by reflection (Echo Portals compiles without Modular Avatar). An outfit with its own
// armature is merged into the avatar's at build: from the Merge Armature object down, each outfit bone whose name, without
// the component's prefix and suffix, is a child of the bone its parent merged into goes into that avatar bone (as in
// Modular Avatar 1.x: same path, not any bone with that name); every other outfit bone (a PhysBone chain of the outfit, a
// bone with another name) stays below its outfit parent.
public static class PortalMergeArmature
{
    const string TypeName = "nadena.dev.modular_avatar.core.ModularAvatarMergeArmature";

    // src belongs to a Merge Armature outfit (the component's own object or below it, inside the avatar). twin = the avatar
    // bone it is merged into, or null for an outfit-only bone.
    public static bool Resolve(Transform src, Transform root, out Transform twin)
    {
        twin = null;
        var merge = Find(src, root);
        // not an outfit, or a Modular Avatar whose Merge Armature this code can't read: the caller keeps its own lookup
        if (!merge || !Readable(merge.GetType()) || !Target(merge, root)) return false;   // (or one without a usable target)
        twin = Twin(src, merge, root);
        return true;
    }

    static bool Readable(Type t) =>
        t.GetProperty("mergeTargetObject", BindingFlags.Public | BindingFlags.Instance)?.PropertyType == typeof(GameObject)
        && t.GetField("prefix", BindingFlags.Public | BindingFlags.Instance)?.FieldType == typeof(string)
        && t.GetField("suffix", BindingFlags.Public | BindingFlags.Instance)?.FieldType == typeof(string);

    static Component Find(Transform t, Transform root)
    {
        for (var x = t; x && x != root; x = x.parent)
        {
            var c = x.GetComponents<MonoBehaviour>().FirstOrDefault(m => m && m.GetType().FullName == TypeName);
            if (c) return c;
        }
        return null;
    }

    static Transform Twin(Transform src, Component merge, Transform root)
    {
        if (src == merge.transform) return Target(merge, root);
        var parentTwin = src.parent ? Twin(src.parent, merge, root) : null;
        if (!parentTwin) return null;
        // Modular Avatar doesn't merge the children of an outfit bone that carries a (Unity) constraint
        if (src.parent != merge.transform && src.parent.GetComponents<Component>().Any(c => c is UnityEngine.Animations.IConstraint)) return null;
        string prefix = Field(merge, "prefix") ?? "", suffix = Field(merge, "suffix") ?? "";
        var n = src.name;
        if (!n.StartsWith(prefix, StringComparison.Ordinal) || !n.EndsWith(suffix, StringComparison.Ordinal) || n.Length <= prefix.Length + suffix.Length) return null;
        return parentTwin.Find(n.Substring(prefix.Length, n.Length - prefix.Length - suffix.Length));
    }

    static Transform Target(Component merge, Transform root)
    {
        try
        {
            var go = merge.GetType().GetProperty("mergeTargetObject", BindingFlags.Public | BindingFlags.Instance)?.GetValue(merge) as GameObject;
            if (go && go.transform.IsChildOf(root) && !go.transform.IsChildOf(merge.transform)) return go.transform;
        }
        catch (Exception) { }
        return null;
    }

    static string Field(Component c, string name) =>
        c.GetType().GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(c) as string;

    // the same place, turn and size in the world (a bone merged onto its twin without any fitting offset)
    public static bool SamePose(Transform a, Transform b)
    {
        if ((a.position - b.position).magnitude > 1e-4f) return false;
        var q = Quaternion.Inverse(b.rotation) * a.rotation;
        if (2f * Mathf.Atan2(new Vector3(q.x, q.y, q.z).magnitude, Mathf.Abs(q.w)) * Mathf.Rad2Deg > 0.01f) return false;
        var s = (b.worldToLocalMatrix * a.localToWorldMatrix).lossyScale;
        return Mathf.Abs(s.x - 1) < 1e-4f && Mathf.Abs(s.y - 1) < 1e-4f && Mathf.Abs(s.z - 1) < 1e-4f;
    }
}
