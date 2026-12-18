using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

// Setup guides:
//  - an arrow in each ring: cyan points INTO A (where you go in), orange points OUT of B (where the copy comes out)
//  - a level gauge on each ring (PortalLab/Ring shader): white bar = straight down, dark notch = ring bottom
// Ring + arrow materials are real assets, so they survive the upload.
// Also links the copy's face/body blendshapes to the wearer's (VRCFury BlendShape Link) so face tracking,
// visemes and blinking reach the copy.
public static class PortalGuides
{
    const string Folder = PortalPaths.Shared + "/Guides";
    static readonly Color Cyan = new Color(0.3f, 0.85f, 1f), Orange = new Color(1f, 92f / 255f, 0f);   // B = Neon Orange #FF5C00

    public static Material Mat(string name, Color col, bool level)
    {
        PortalPaths.Ensure(Folder);
        var path = $"{Folder}/{name}.mat";
        var m = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (!m) { m = new Material(Shader.Find("PortalLab/Ring")); AssetDatabase.CreateAsset(m, path); }
        m.shader = Shader.Find("PortalLab/Ring");
        m.SetColor("_Color", col); m.SetFloat("_Level", level ? 1 : 0);
        EditorUtility.SetDirty(m);
        return m;
    }

    // menu toggle for the in/out arrows: saved, on by default. The scene rest state hides them; the toggle's clip shows them.
    public static string ArrowsToggle(GameObject root, string clipFolder, string menu = "Portal")
    {
        var rig = root.transform.Find(PortalBuilder.RigName) ?? throw new System.InvalidOperationException("build the portal rig first");
        var arrows = new[] { "PortalA", "PortalB" }.Select(n => rig.Find($"{n}/Ring/Arrow")).Where(t => t).ToArray();
        if (arrows.Length == 0) return "no arrows to toggle";
        PortalPaths.Ensure(clipFolder);
        var clip = PortalMenu.Clip(clipFolder, "Arrows", c =>
        {
            foreach (var a in arrows)
                AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(AnimationUtility.CalculateTransformPath(a, root.transform), typeof(GameObject), "m_IsActive"),
                    AnimationCurve.Constant(0, 1f / 60f, 1));
        });
        foreach (var a in arrows) { a.gameObject.SetActive(false); EditorUtility.SetDirty(a.gameObject); }
        if (!PortalMenu.HasToggle(rig.gameObject, $"{menu}/Arrows"))
            PortalMenu.AddToggle(rig.gameObject, $"{menu}/Arrows", clip, defaultOn: true, saved: true);
        return $"toggle {menu}/Arrows (default on, saved) shows {arrows.Length} arrows";
    }

    public static Material RingMat(string portal) => portal == "PortalB" ? Mat("RingB", Orange, true) : Mat("RingA", Cyan, true);

    // shaft + cone along +z, tip at +0.12
    public static Mesh Arrow()
    {
        var path = $"{Folder}/PortalArrow.asset";
        var existing = AssetDatabase.LoadAssetAtPath<Mesh>(path);
        if (existing) return existing;
        const int n = 12; const float r = 0.008f, R = 0.026f, z0 = -0.1f, z1 = 0.05f, z2 = 0.12f;
        var v = new List<Vector3>(); var t = new List<int>();
        void Ring(float rad, float z) { for (int i = 0; i < n; i++) { float a = i * Mathf.PI * 2 / n; v.Add(new Vector3(Mathf.Cos(a) * rad, Mathf.Sin(a) * rad, z)); } }
        void Band(int a, int b) { for (int i = 0; i < n; i++) { int j = (i + 1) % n; t.AddRange(new[] { a + i, b + i, a + j, a + j, b + i, b + j }); } }
        void Cap(int a, Vector3 c, bool flip) { int ci = v.Count; v.Add(c); for (int i = 0; i < n; i++) { int j = (i + 1) % n; if (flip) t.AddRange(new[] { ci, a + j, a + i }); else t.AddRange(new[] { ci, a + i, a + j }); } }
        Ring(r, z0); Ring(r, z1); Ring(R, z1);                 // 0, n, 2n
        Band(0, n);
        Cap(0, new Vector3(0, 0, z0), false);
        Cap(2 * n, new Vector3(0, 0, z1), false);
        int tipBase = 2 * n; int tip = v.Count; v.Add(new Vector3(0, 0, z2));
        for (int i = 0; i < n; i++) { int j = (i + 1) % n; t.AddRange(new[] { tipBase + i, tip, tipBase + j }); }
        var m = new Mesh { name = "PortalArrow", vertices = v.ToArray(), triangles = t.ToArray() };
        m.RecalculateNormals(); m.RecalculateBounds();
        PortalPaths.Ensure(Folder);
        AssetDatabase.CreateAsset(m, path);
        return m;
    }

    public static string Apply(GameObject root)
    {
        var log = new System.Text.StringBuilder();
        foreach (var name in new[] { "PortalA", "PortalB" })
        {
            var ring = root.transform.Find($"{PortalBuilder.RigName}/{name}/Ring");
            if (!ring) { log.AppendLine($"no {name}/Ring"); continue; }
            ring.GetComponent<Renderer>().sharedMaterial = RingMat(name);
            var arrow = ring.Find("Arrow");
            if (!arrow)
            {
                arrow = new GameObject("Arrow", typeof(MeshFilter), typeof(MeshRenderer)).transform;
                arrow.SetParent(ring, false);
            }
            arrow.GetComponent<MeshFilter>().sharedMesh = Arrow();
            bool isB = name == "PortalB";
            arrow.GetComponent<Renderer>().sharedMaterial = isB ? Mat("ArrowB", Orange, false) : Mat("ArrowA", Cyan, false);
            // +z = into the portal: A's arrow points in, B's points out
            arrow.localPosition = Vector3.zero; arrow.localRotation = isB ? Quaternion.Euler(0, 180, 0) : Quaternion.identity; arrow.localScale = Vector3.one;
            EditorUtility.SetDirty(ring.gameObject);
            log.AppendLine($"{name}: ring gauge + arrow {(isB ? "out" : "in")}");
        }
        log.AppendLine(LinkFace(root));
        AssetDatabase.SaveAssets();
        return log.ToString();
    }

    // VRCFury BlendShape Link from each wearer skin to its copy (face tracking, visemes, eyelids, toggles)
    public static string LinkFace(GameObject root)
    {
        var rig = root.transform.Find(PortalBuilder.RigName);
        var roots = rig ? PortalExits.Copies(rig) : new List<Transform>();
        if (roots.Count == 0) return "no Copy";
        var vfType = System.Type.GetType("VF.Model.VRCFury, VRCFury");
        var linkType = System.Type.GetType("VF.Model.Feature.BlendShapeLink, VRCFury");
        var skinType = System.Type.GetType("VF.Model.Feature.BlendShapeLink+LinkSkin, VRCFury");
        if (vfType == null || linkType == null || skinType == null) return "VRCFury types not found";
        var contentField = vfType.GetField("content", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        var done = new List<string>();
        var unlinked = new List<string>();
        int stale = 0;
        // the link's base is the WEARER's name (VRCFury finds it by name); a copy may have a qualified name of its own
        var wearers = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA").ToList();
        foreach (var copyRoot in roots)
        {
            var wearerOf = PortalBuilder.CopyPairs(copyRoot, wearers, root.transform).ToDictionary(kv => kv.Value, kv => kv.Key);
            foreach (var copy in copyRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!copy.sharedMesh || copy.sharedMesh.blendShapeCount == 0) continue;
                wearerOf.TryGetValue(copy, out var w);
                var baseName = w ? w.name : copy.name;
                // another of the avatar's skins has this name and VRCFury would pick it: no link (PortalMirror copies the
                // wearer's blendshape animations at build instead)
                if (w && PortalBuilder.LinkFindsOtherSkin(w, root.transform, rig))
                {
                    var wp = AnimationUtility.CalculateTransformPath(w.transform, root.transform);
                    if (!unlinked.Contains(wp)) unlinked.Add(wp);
                    // an older install (before 0.2.3) linked it anyway, to that other mesh: remove that link
                    stale += Unlink(copyRoot, new[] { copy }, true);
                    continue;
                }
                // existing link for this skin? (only one wearer per name gets a link, see above, so the base name is enough)
                bool has = copyRoot.GetComponents(vfType).Any(c => { var f = contentField.GetValue(c); return f != null && f.GetType() == linkType && (string)linkType.GetField("baseObj").GetValue(f) == baseName; });
                if (has) { done.Add(copy.name + " (kept)"); continue; }
                var link = System.Activator.CreateInstance(linkType);
                linkType.GetField("baseObj").SetValue(link, baseName);
                linkType.GetField("includeAll").SetValue(link, true);
                linkType.GetField("exactMatch").SetValue(link, true);
                var skin = System.Activator.CreateInstance(skinType);
                skinType.GetField("renderer").SetValue(skin, copy);
                var list = (System.Collections.IList)linkType.GetField("linkSkins").GetValue(link);
                list.Add(skin);
                var comp = copyRoot.gameObject.AddComponent(vfType);
                contentField.SetValue(comp, link);
                EditorUtility.SetDirty(comp);
                done.Add(copy.name);
            }
        }
        int kept = done.Count(x => x.EndsWith(" (kept)"));
        return $"blendshape links on {roots.Count} copies: {done.Count - kept} new, {kept} kept" +
               (unlinked.Count > 0 ? $"; no link for {string.Join(", ", unlinked)}: VRCFury would link another mesh of that name (or the copy itself), so its copy isn't linked: Echo copies its blendshape animations to it at build (and its wearer's build mesh, when a blendshape optimizer removed the copy's blendshapes), but visemes, eyelids and face tracking don't reach it" : "") +
               (stale > 0 ? $"; {stale} old links to the wrong mesh removed" : "");
    }

    // VRCFury's types, found by name (no hard reference): the component, its content field, BlendShape Link and LinkSkin
    static (System.Type vf, System.Reflection.FieldInfo content, System.Type link, System.Type skin) VfTypes()
    {
        var vf = System.Type.GetType("VF.Model.VRCFury, VRCFury");
        var link = System.Type.GetType("VF.Model.Feature.BlendShapeLink, VRCFury");
        var skin = System.Type.GetType("VF.Model.Feature.BlendShapeLink+LinkSkin, VRCFury");
        var content = vf?.GetField("content", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
        return vf == null || link == null || skin == null || content == null ? default : (vf, content, link, skin);
    }

    // the BlendShape Links on a copy container: the component, its base name and the renderers it links (none without VRCFury)
    public static List<(Component comp, string baseName, List<SkinnedMeshRenderer> skins)> Links(Transform copyRoot)
    {
        var res = new List<(Component, string, List<SkinnedMeshRenderer>)>();
        var t = VfTypes();
        if (t.vf == null || !copyRoot) return res;
        foreach (var c in copyRoot.GetComponents(t.vf))
        {
            var f = c ? t.content.GetValue(c) : null;
            if (f == null || f.GetType() != t.link) continue;
            var skins = ((System.Collections.IList)t.link.GetField("linkSkins").GetValue(f)).Cast<object>()
                .Select(s => s == null ? null : t.skin.GetField("renderer").GetValue(s) as SkinnedMeshRenderer).ToList();
            res.Add((c, (string)t.link.GetField("baseObj").GetValue(f), skins));
        }
        return res;
    }

    // Take these copies out of the links on a copy container. A link left with nothing to link is removed when remove is
    // set (install), else left empty (a build: VRCFury does nothing for it). Returns how many links changed.
    public static int Unlink(Transform copyRoot, ICollection<SkinnedMeshRenderer> copies, bool remove)
    {
        var t = VfTypes();
        int n = 0;
        foreach (var (c, _, skins) in Links(copyRoot))
        {
            if (!skins.Any(copies.Contains)) continue;
            var list = (System.Collections.IList)t.link.GetField("linkSkins").GetValue(t.content.GetValue(c));
            for (int i = list.Count - 1; i >= 0; i--)
                if (list[i] != null && t.skin.GetField("renderer").GetValue(list[i]) is SkinnedMeshRenderer r && copies.Contains(r)) list.RemoveAt(i);
            n++;
            if (remove && list.Count == 0)
            {
                try { Object.DestroyImmediate(c); continue; }
                catch (System.Exception) { }   // part of a prefab: keep the empty link
            }
            EditorUtility.SetDirty(c);
        }
        return n;
    }
}
