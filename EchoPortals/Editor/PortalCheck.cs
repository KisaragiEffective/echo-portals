using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

// Checks a BUILT avatar (play mode after VRCFury, or the build clone): anything the menus animate on a wearer portal body
// must also reach its copy, and every material that can end up on a portal body must carry the cut.
// Earlier in-game misses (pink rings, uncut hair) were of this kind.
public static class PortalCheck
{
    // Compatibility for external editor scripts that ask about this specific family.
    public static bool IsPoiyomi(Material m) => PortalShaders.Poiyomi.Recognizes(m);

    public static string Run(GameObject avatar)
    {
        var sb = new StringBuilder();
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return "no portal rig";
        var copyRoot = rig.Find("PortalB/Copy");
        var wearer = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && s.rootBone && s.rootBone.name == "FrameA")
            .ToDictionary(s => AnimationUtility.CalculateTransformPath(s.transform, root));
        // copies are paired by name (PortalBuilder.CopyPairs: a qualified "Back (Hair B)" next to a plain "Back")
        var exit1 = PortalBuilder.CopyPairs(copyRoot, wearer.Values, root);
        string CopyPath(SkinnedMeshRenderer s) => exit1.TryGetValue(s, out var c) ? AnimationUtility.CalculateTransformPath(c.transform, root) : null;
        var wearerOfCopy = new Dictionary<SkinnedMeshRenderer, SkinnedMeshRenderer>();
        foreach (var kv in PortalBuilder.CopiesByWearer(PortalExits.Copies(rig), wearer.Values.ToList(), root)) foreach (var c in kv.Value) wearerOfCopy[c] = kv.Key;

        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var clips = d.baseAnimationLayers.Concat(d.specialAnimationLayers).Select(l => l.animatorController).Where(c => c).SelectMany(c => c.animationClips).Distinct().ToArray();

        var privateCurve = PortalShaders.PrivateCurves(clips);
        var missing = new Dictionary<string, int>();
        void Miss(string k) => missing[k] = missing.TryGetValue(k, out var n) ? n + 1 : 1;
        int checkedCurves = 0;
        var dissolveAnims = new HashSet<string>();
        var swapsOn = (from clip in clips
                       from sb2 in AnimationUtility.GetObjectReferenceCurveBindings(clip)
                       where sb2.propertyName.StartsWith("m_Materials", StringComparison.Ordinal)
                       from k in AnimationUtility.GetObjectReferenceCurve(clip, sb2)
                       let m = k.value as Material
                       where m != null
                       select (sb2.path, m)).ToLookup(x => x.path, x => x.m);
        foreach (var clip in clips)
        {
            var floats = AnimationUtility.GetCurveBindings(clip);
            var refs = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            var have = new HashSet<string>(floats.Concat(refs).Select(b => b.path + "|" + b.type.Name + "|" + b.propertyName));
            foreach (var b in floats.Concat(refs))
            {
                // a curve on a wearer portal body, or on a GameObject that holds one (toggles)
                SkinnedMeshRenderer s = null;
                if (wearer.TryGetValue(b.path, out var direct)) s = direct;
                else if (b.type == typeof(GameObject) && b.propertyName == "m_IsActive")
                {
                    // a parent object toggled on/off hides its wearer bodies; the copies live under the rig, not under it
                    var t = root.Find(b.path);
                    if (t && !t.IsChildOf(rig))
                        foreach (var w in wearer.Values.Where(w => w.transform != t && w.transform.IsChildOf(t)))
                        {
                            checkedCurves++;
                            var cpw = CopyPath(w);   // parent toggles drive the copy's renderer (PortalMirror)
                            if (cpw == null || !have.Contains(cpw + "|SkinnedMeshRenderer|m_Enabled")) Miss($"{w.name}: parent '{b.path}' on/off not mirrored");
                        }
                }
                if (s == null) continue;
                bool interesting = b.propertyName == "m_IsActive" || b.propertyName == "m_Enabled" || b.propertyName.StartsWith("material.", StringComparison.Ordinal)
                                   || b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal);
                if (!interesting) continue;   // blendshapes are linked by VRCFury BlendShape Link
                if (privateCurve(s, b)) continue;
                // the avatar's own Poiyomi Dissolve: since 0.2.6 it isn't the cut any more, so it is mirrored like any other
                if (b.propertyName.StartsWith("material.", StringComparison.Ordinal) && b.propertyName.IndexOf("Dissolve", StringComparison.Ordinal) >= 0)
                {
                    // on a Poiyomi material (worn or swapped in), unless it is a lilToon property of the same body
                    var on = s.sharedMaterials.Concat(swapsOn[b.path]).Where(m => m).ToList();
                    var prop = b.propertyName.Substring("material.".Length).Split('.')[0];
                    if (on.Any(m => PortalShaders.For(m) == PortalShaders.Poiyomi) && !on.Any(m => PortalShaders.LilToon.Recognizes(m) && m.HasProperty(prop)))
                        dissolveAnims.Add($"{s.name} {b.propertyName}");
                }
                checkedCurves++;
                var cp = CopyPath(s);
                if (cp == null) { Miss($"{s.name}: no copy renderer"); continue; }
                if (!have.Contains(cp + "|" + b.type.Name + "|" + b.propertyName)) Miss($"{s.name} {b.type.Name}.{b.propertyName}");
            }
        }

        // materials: on portal bodies now and in swap keys
        var mats = new HashSet<Material>();
        foreach (var s in wearer.Values) foreach (var m in s.sharedMaterials) if (m) mats.Add(m);
        foreach (var s in copyRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true)) foreach (var m in s.sharedMaterials) if (m) mats.Add(m);
        foreach (var clip in clips)
            foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal) && (wearer.ContainsKey(b.path) || b.path.StartsWith(PortalBuilder.RigName + "/"))))
                foreach (var k in AnimationUtility.GetObjectReferenceCurve(clip, b)) if (k.value is Material m) mats.Add(m);
        int cut = 0, special = 0; var uncut = new List<string>(); var extras = new List<string>();
        foreach (var m in mats)
        {
            if (PortalShaders.Cut(m) != null) cut++;
            else if (m.shader.name.StartsWith("PortalLab/") || PortalShaders.Named(m) == null) special++;   // Nothing / stencil / custom: stays on the wearer, hidden on the copy
            else if (PortalCutGuard.AcceptedExtra(m)) extras.Add(m.name + " (" + m.shader.name + ")");   // Poiyomi extras Thry can't lock
            else uncut.Add(m.name + " (" + m.shader.name + ")");
        }

        sb.AppendLine($"portal bodies {wearer.Count}, clips {clips.Length}, animated curves on them {checkedCurves}");
        sb.AppendLine(missing.Count == 0 ? "OK: every toggle / material curve on a wearer body has a twin on the copy" : $"MISSING on the copy ({missing.Count}):");
        foreach (var kv in missing.OrderBy(k => k.Key)) sb.AppendLine($"  {kv.Key}  x{kv.Value}");
        if (dissolveAnims.Count > 0) sb.AppendLine($"INFO ({dissolveAnims.Count}): the avatar's own Poiyomi Dissolve animations on portal bodies play on the copies too (the cut doesn't use Dissolve): {string.Join(", ", dissolveAnims)}");
        int legacyLeft = PortalLegacy.InstallFilesLeft(avatar);
        if (legacyLeft > 0) sb.AppendLine($"LEGACY ({legacyLeft}): some install files still use Poiyomi's Dissolve for the cut. Builds back up and upgrade install files first, then try build copies for any left over. Check the build log or use Tools > Echo Portals > Upgrade materials in edit mode.");
        sb.AppendLine($"materials reachable: {mats.Count} - cut {cut}, unsupported/special {special}, extras left uncut (as in 0.2.4) {extras.Count}, POIYOMI OR LILTOON WITHOUT CUT {uncut.Count}");
        foreach (var u in uncut) sb.AppendLine("  " + u);
        if (extras.Count > 0) sb.AppendLine("  extras left uncut (Thry can't lock them; you keep them, the copy shows nothing there): " + string.Join(", ", extras));

        // skins that aren't portal bodies but can be on (now, or switched on by a menu): they'd never be cut / copied
        var toggled = new HashSet<string>(clips.SelectMany(c => AnimationUtility.GetCurveBindings(c))
            .Where(b => b.propertyName == "m_IsActive" || b.propertyName == "m_Enabled").Select(b => b.path));
        bool CanShow(Transform t)
        {
            for (var x = t; x && x != root; x = x.parent)
                if (!x.gameObject.activeSelf && !toggled.Contains(AnimationUtility.CalculateTransformPath(x, root))) return false;
            return true;
        }
        var sps = Type.GetType("VF.Component.VRCFuryHapticPlug, VRCFury");
        bool Sps(Transform t) { if (sps == null) return false; for (var x = t; x && x != root; x = x.parent) if (x.GetComponent(sps)) return true; var scope = t.parent && t.parent != root ? t.parent : t; return scope.GetComponentsInChildren(sps, true).Length > 0; }
        var outside = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && !wearer.ContainsValue(s) && s.sharedMesh && !Sps(s.transform)
                        && s.sharedMaterials.Any(m => PortalShaders.Named(m) != null)
                        && CanShow(s.transform) && (s.enabled || toggled.Contains(AnimationUtility.CalculateTransformPath(s.transform, root))))
            .Select(s => s.name).ToList();
        sb.AppendLine(outside.Count == 0 ? "OK: no supported Poiyomi or lilToon skin outside the portal set can be shown"
                                         : $"NOT PORTAL BODIES but can be shown ({outside.Count}, never cut or copied): {string.Join(", ", outside)}");
        var rigid = PortalBuilder.RigidParts(avatar).Where(r => CanShow(r.transform) && (r.enabled || toggled.Contains(AnimationUtility.CalculateTransformPath(r.transform, root)))).Select(r => AnimationUtility.CalculateTransformPath(r.transform, root)).ToList();
        if (rigid.Count > 0) sb.AppendLine($"RIGID PARTS that can be shown ({rigid.Count}, plain Mesh Renderers: whole on you, missing on the copy): {string.Join(", ", rigid)}");
        // portal bodies another tool took off Echo's frame (PortalRootBones): the install made them, the build lost them
        var orphans = PortalRootBones.OrphanCopies(avatar);
        if (orphans.Count > 0) sb.AppendLine($"WARNING LOST PORTAL BODIES ({orphans.Count}): their copy exists, but the mesh isn't on Echo's frame, so it's never cut: {string.Join("; ", orphans)}. Remove Echo Portals from the avatar and install it again.");
        var cutOff = PortalRootBones.CutButNotBodies(avatar);
        if (cutOff.Count > 0) sb.AppendLine($"WARNING CUT MATERIAL OFF THE FRAME ({cutOff.Count}): these meshes wear a portal material but aren't portal bodies (another tool changed their root bone?): {string.Join(", ", cutOff)}");
        foreach (var note in PortalRootBones.NotesFor(avatar)) sb.AppendLine("last build: " + note);
        var local = PortalRestPose.NotesFor(avatar);
        if (local.Count > 0) sb.AppendLine($"LOCAL-SPACE ({local.Count}): Poiyomi features in local space (local UVs, a local dissolve, ...) follow the portal frame instead of the body here: {string.Join("; ", local)}");

        // dead curves caused by the portal: (a) a copy curve whose property is gone on the copy while the wearer's twin is
        // live; (b) a Thry renamed property (<prop>_<suffix>, tag 2) whose suffix no longer matches the material's (a copy named
        // "Eyes 3" locks as _Prop_Eyes3 while the clips say _Prop_Eyes). Curves on features the avatar has switched off are
        // no-ops on the original too: counted, not flagged.
        var bodies = root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(x => x.rootBone && (x.rootBone.name == "FrameA" || x.rootBone.name == "FrameB"))
            .ToDictionary(x => AnimationUtility.CalculateTransformPath(x.transform, root));
        var dead = new SortedSet<string>(); int noop = 0;
        bool Live(SkinnedMeshRenderer r, string p) => r && r.sharedMaterials.Any(m => m && m.HasProperty(p));
        foreach (var clip in clips)
            foreach (var b in AnimationUtility.GetCurveBindings(clip))
            {
                if (!b.propertyName.StartsWith("material.", StringComparison.Ordinal) || !bodies.TryGetValue(b.path, out var r)) continue;
                var prop = b.propertyName.Substring(9);
                int dot = prop.IndexOf('.'); if (dot >= 0) prop = prop.Substring(0, dot);   // _Color.r -> _Color
                if (Live(r, prop)) continue;
                bool isCopy = r.rootBone.name == "FrameB";
                var twin = isCopy && wearerOfCopy.TryGetValue(r, out var tw) ? tw : null;
                if (r.sharedMaterials.Any(m => m && PortalShaders.SuffixBroken(m, prop)) || (isCopy && Live(twin, prop)))
                    dead.Add($"{(isCopy ? "copy " : "")}{r.name}.{prop}");
                else noop++;
            }
        sb.AppendLine(dead.Count == 0 ? $"OK: no material curve broken by the portal ({noop} curves on features that are off, no-ops on the original too)"
                                      : $"DEAD material curves broken by the portal ({dead.Count}, menu does nothing there): {string.Join(", ", dead.Take(20))}");

        // layers: a copy on/off property written from more layers than the wearer's own = the last layer wins on the copy
        var layersOf = new Dictionary<string, HashSet<string>>();
        foreach (var rc in d.baseAnimationLayers.Concat(d.specialAnimationLayers).Select(l => l.animatorController).OfType<UnityEditor.Animations.AnimatorController>().Distinct())
        {
            var ls = rc.layers;
            for (int li = 0; li < ls.Length; li++)
            {
                var lclips = new HashSet<AnimationClip>();
                void Mo(Motion m) { if (m is AnimationClip c) lclips.Add(c); else if (m is UnityEditor.Animations.BlendTree t) foreach (var ch in t.children) Mo(ch.motion); }
                var sm = ls[li].syncedLayerIndex >= 0 ? ls[ls[li].syncedLayerIndex].stateMachine : ls[li].stateMachine;
                if (sm) foreach (var st in PortalBuildClips.AllStates(sm)) { var om = ls[li].syncedLayerIndex >= 0 ? ls[li].GetOverrideMotion(st) : null; Mo(om ? om : st.motion); }
                foreach (var c in lclips)
                    foreach (var b in AnimationUtility.GetCurveBindings(c).Where(b => b.propertyName == "m_IsActive" || b.propertyName == "m_Enabled"))
                    {
                        var k = b.path + "|" + b.propertyName;
                        if (!layersOf.TryGetValue(k, out var set)) layersOf[k] = set = new HashSet<string>();
                        set.Add(rc.name + "#" + li);
                    }
            }
        }
        int Layers(string k) => layersOf.TryGetValue(k, out var x) ? x.Count : 0;
        var fights = new List<string>();
        foreach (var w in wearer.Values)
        {
            var cp = CopyPath(w); if (cp == null) continue;
            var wp = AnimationUtility.CalculateTransformPath(w.transform, root);
            if (Layers(cp + "|m_IsActive") > Math.Max(1, Layers(wp + "|m_IsActive"))) fights.Add($"{w.name} (GameObject: {Layers(cp + "|m_IsActive")} layers)");
            if (Layers(cp + "|m_Enabled") > 1 && Layers(cp + "|m_Enabled") > Layers(wp + "|m_Enabled")) fights.Add($"{w.name} (renderer: {Layers(cp + "|m_Enabled")} layers)");
        }
        sb.AppendLine(fights.Count == 0 ? "OK: no copy on/off is fought over by more layers than the wearer's" : $"LAYER FIGHTS on the copy ({fights.Count}, last layer wins): {string.Join(", ", fights)}");

        // phase 4a: every extra orange exit carries the same copy bodies and the same mirrored / swap curves as exit 1
        var exitCopies = PortalExits.Copies(rig);
        if (exitCopies.Count > 1)
        {
            (int skins, int curves) Count(Transform c)
            {
                var pre = AnimationUtility.CalculateTransformPath(c, root) + "/";
                int n = clips.Sum(cl => AnimationUtility.GetCurveBindings(cl).Concat(AnimationUtility.GetObjectReferenceCurveBindings(cl)).Count(b => b.path.StartsWith(pre, StringComparison.Ordinal) && b.propertyName != "material." + PortalShaderPatch.HideProp));
                return (c.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length, n);
            }
            var first = Count(exitCopies[0]);
            var odd = exitCopies.Skip(1).Select(c => (c.parent.name, Count(c))).Where(x => x.Item2 != first).ToList();
            sb.AppendLine(odd.Count == 0 ? $"OK: {exitCopies.Count} copies (orange exits + clone bodies / clone exits), each {first.skins} copy skins and {first.curves} copy curves"
                                         : $"COPIES DIFFER from exit 1 ({first.skins} skins / {first.curves} curves): {string.Join(", ", odd.Select(x => $"{x.name} {x.Item2.skins}/{x.Item2.curves}"))}");
        }
        return sb.ToString();
    }
}
