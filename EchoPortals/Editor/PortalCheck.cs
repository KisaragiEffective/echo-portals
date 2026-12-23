using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

// Checks a BUILT avatar (play mode after VRCFury, or the build clone): anything the menus animate on a wearer portal body
// must also reach its copy, and every material that can end up on a portal body must carry the cut.
// Earlier in-game misses (pink rings, uncut hair) were of this kind.
public static class PortalCheck
{
    // Compatibility for external editor scripts that ask about this specific family.
    public static bool IsPoiyomi(Material m) => PortalShaders.Poiyomi.Recognizes(m);

    // AAO reads the root component, then removes it during NDMF. Keep the warning for the play-mode check.
    internal static string AaoWarning(GameObject avatar)
    {
        try
        {
            var aao = avatar.GetComponents<MonoBehaviour>().FirstOrDefault(m => m && m.GetType().FullName == "Anatawa12.AvatarOptimizer.TraceAndOptimize");
            if (!aao) return null;
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            if (aao.GetType().GetField("removeUnusedObjects", flags)?.GetValue(aao) is true)
                return "WARNING AAO Trace And Optimize can remove the blue portal's frame (FrameA), which stops the build. " +
                    "Untick \"Remove unused Objects Automatically\" on the avatar before uploading.";
        }
        catch { }   // unknown AAO version
        return null;
    }

    public static string Run(GameObject avatar)
    {
        var sb = new StringBuilder();
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return "no portal rig";
        var notes = PortalRootBones.NotesFor(avatar);
        var aao = AaoWarning(avatar);
        if (aao != null && !notes.Contains(aao)) sb.AppendLine(aao);
        var copyRoot = rig.Find("PortalB/Copy");
        var installed = PortalBuilder.Wearers(root, rig);
        bool marked = PortalRootBones.Marked(rig);
        if (marked) installed.RemoveAll(w => PortalBuilder.EchoPuppet(w.transform, root));
        var wearer = PortalBuilder.ByPath(root, installed);
        // copies are paired by name (PortalBuilder.CopyPairs: a qualified "Back (Hair B)" next to a plain "Back")
        var exit1 = PortalBuilder.CopyPairs(copyRoot, installed, root);
        string CopyPath(SkinnedMeshRenderer s) => exit1.TryGetValue(s, out var c) ? AnimationUtility.CalculateTransformPath(c.transform, root) : null;
        var wearerOfCopy = new Dictionary<SkinnedMeshRenderer, SkinnedMeshRenderer>();
        var roots = PortalExits.Copies(rig);
        var copies = PortalBuilder.CopiesByWearer(roots, installed, root);
        foreach (var kv in copies) foreach (var c in kv.Value) wearerOfCopy[c] = kv.Key;

        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var clips = PortalBuildClips.Clips(d);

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
        var switches = new List<(AnimationClip clip, EditorCurveBinding binding)>();
        // Echo Easy's "nobody is swapped" clip leaves the copies to their toggles on purpose (PortalMirror)
        var swap = PortalMirror.EchoEasySwap(d);
        var shown = swap && swap.defaultState ? swap.defaultState.motion : null;
        foreach (var clip in clips)
        {
            var floats = AnimationUtility.GetCurveBindings(clip);
            var refs = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            var have = new HashSet<string>(floats.Concat(refs).Select(b => b.path + "|" + b.type.Name + "|" + b.propertyName));
            foreach (var b in floats.Where(b => PortalMirror.Active(b) || PortalMirror.Enabled(b) && !(shown && clip == shown))) switches.Add((clip, b));
            foreach (var b in floats.Concat(refs))
            {
                wearer.TryGetValue(b.path, out var s);
                if (s == null || PortalRigid.Wearer(s) && b.propertyName == "m_Enabled" && b.type != typeof(SkinnedMeshRenderer)) continue;
                bool interesting = b.propertyName == "m_IsActive" || b.propertyName == "m_Enabled" || b.propertyName.StartsWith("material.", StringComparison.Ordinal)
                                   || b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal);
                if (!interesting) continue;   // blendshapes are linked by VRCFury BlendShape Link
                if (shown && clip == shown && b.propertyName == "m_Enabled") continue;
                if (privateCurve(s, b) || PortalSps.BendGate(clip, b)) continue;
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

        var always = Always(d);
        // Match the complete writer set in both directions. Identical curves in the very same clips
        // follow the same layers, transitions and defaults. A second writer in any other clip fails.
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);
        var writers = switches.ToLookup(x => (x.binding.path, PortalMirror.Active(x.binding)));
        bool Same(string src, bool active, string dst, bool destActive, bool sameRest)
        {
            var a = writers[(src, active)];
            var b = writers[(dst, destActive)];
            // Both groups retain the same controller clip order.
            return (sameRest || a.Any(x => always.Contains(x.clip))) && a.Count() == b.Count() && a.Zip(b, (x, y) => x.clip == y.clip &&
                AnimationUtility.GetEditorCurve(x.clip, x.binding).keys.SequenceEqual(AnimationUtility.GetEditorCurve(y.clip, y.binding).keys)).All(match => match);
        }
        var warning = PortalMirror.Ambiguities(root, copies, out var ambiguous);
        foreach (var (w, parents, gated, _, hidden) in PortalMirror.Layout(root, installed, writers))
        {
            string wp = P(w.transform);
            foreach (var parent in parents) checkedCurves += writers[(P(parent), true)].Count();
            if (copies[w].Count != roots.Count) Miss($"{wp}: found {copies[w].Count} of {roots.Count} copies");
            foreach (var c in copies[w])
            {
                if (ambiguous.Contains(w) || ambiguous.Contains(c)) continue;
                string cp = P(c.transform);
                // Both sides can stay permanently hidden with the original flat bindings.
                if (hidden && roots.Contains(c.transform.parent) &&
                    (!c.gameObject.activeSelf && !writers.Contains((cp, true)) || !c.enabled && !writers.Contains((cp, false)))) continue;
                var t = c.transform.parent;
                if (gated)
                    foreach (var parent in parents.AsEnumerable().Reverse())
                    {
                        string path = P(parent);
                        if (!t || roots.Contains(t)) { Miss($"{w.name}: parent '{path}' missing gate for {cp}"); break; }
                        if (!Same(path, true, P(t), true, t.gameObject.activeSelf == parent.gameObject.activeSelf))
                            Miss($"{w.name}: parent '{path}' does not follow on {P(t)}");
                        t = t.parent;
                    }
                if (!roots.Contains(t)) Miss($"{wp}: unexpected gate on {cp}");
                if (!Same(wp, true, cp, true, c.gameObject.activeSelf == w.gameObject.activeSelf))
                    Miss($"{wp}: GameObject switch does not follow on {cp}");
                bool flatParent = !gated && parents.Count == 1;
                bool enabled = w.enabled && (gated || PortalBuilder.ActiveUnder(w.transform.parent, root));
                if (!Same(flatParent ? P(parents[0]) : wp, flatParent, cp, false, c.enabled == enabled))
                    Miss($"{w.name}: {(flatParent ? "parent " + P(parents[0]) : "renderer")} switch does not follow on {cp}");
            }
        }

        // materials: on portal bodies now and in swap keys
        var mats = new HashSet<Material>();
        foreach (var s in installed) foreach (var m in s.sharedMaterials) if (m) mats.Add(m);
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

        try { PortalRigid.Verify(avatar); }
        catch (Exception e) { Miss(e.Message); }
        sb.AppendLine($"portal bodies {installed.Count}, clips {clips.Length}, animated curves on them {checkedCurves}");
        if (warning.Length > 0) sb.AppendLine(warning);
        if (missing.Count > 0) sb.AppendLine($"MISSING on the copy ({missing.Count}):");
        else if (warning.Length == 0) sb.AppendLine("OK: every toggle / material curve on a wearer body has a twin on the copy");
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
        var whole = PortalBuilder.WholeParts(avatar, rig);
        var outside = root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => !s.transform.IsChildOf(rig) && !installed.Contains(s) && (!marked || !PortalBuilder.EchoPuppet(s.transform, root)) && s.sharedMesh && !whole.Contains(s) && !Sps(s.transform)
                        && s.sharedMaterials.Any(m => PortalShaders.Named(m) != null)
                        && CanShow(s.transform) && (s.enabled || toggled.Contains(AnimationUtility.CalculateTransformPath(s.transform, root))))
            .Select(s => s.name).ToList();
        sb.AppendLine(outside.Count == 0 ? "OK: no supported Poiyomi or lilToon skin outside the portal set can be shown"
                                         : $"NOT PORTAL BODIES but can be shown ({outside.Count}, never cut or copied): {string.Join(", ", outside)}");
        var rigid = PortalBuilder.RigidParts(avatar).Where(r => CanShow(r.transform) && (r.enabled || toggled.Contains(AnimationUtility.CalculateTransformPath(r.transform, root)))).Select(r => AnimationUtility.CalculateTransformPath(r.transform, root)).ToList();
        var results = PortalRigid.Report(avatar).ToList();
        rigid.AddRange(whole.Select(s => P(s.transform)));
        if (results.Count > 0 || rigid.Count > 0) sb.AppendLine(PortalRigid.Help);
        foreach (var result in results) sb.AppendLine("  " + result);
        if (rigid.Count > 0) sb.AppendLine($"  Still whole ({rigid.Count}): {string.Join(", ", rigid)}");
        // portal bodies another tool took off Echo's frame (PortalRootBones): the install made them, the build lost them
        var orphans = PortalRootBones.OrphanCopies(avatar);
        if (orphans.Count > 0) sb.AppendLine($"WARNING LOST PORTAL BODIES ({orphans.Count}): their copy exists, but the mesh isn't on Echo's frame, so it's never cut: {string.Join("; ", orphans)}. Remove Echo Portals from the avatar and install it again.");
        var cutOff = PortalRootBones.CutButNotBodies(avatar);
        if (cutOff.Count > 0) sb.AppendLine($"WARNING CUT MATERIAL OFF THE FRAME ({cutOff.Count}): these meshes wear a portal material but aren't portal bodies (another tool changed their root bone?): {string.Join(", ", cutOff)}");
        foreach (var note in notes) sb.AppendLine("last build: " + note);
        var local = PortalRestPose.NotesFor(avatar);
        if (local.Count > 0) sb.AppendLine($"LOCAL-SPACE ({local.Count}): Poiyomi features in local space (local UVs, a local dissolve, ...) follow the portal frame instead of the body here: {string.Join("; ", local)}");

        // dead curves caused by the portal: (a) a copy curve whose property is gone on the copy while the wearer's twin is
        // live; (b) a Thry renamed property (<prop>_<suffix>, tag 2) whose suffix no longer matches the material's (a copy named
        // "Eyes 3" locks as _Prop_Eyes3 while the clips say _Prop_Eyes). Curves on features the avatar has switched off are
        // no-ops on the original too: counted, not flagged.
        var bodies = PortalBuilder.ByPath(root, root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(x => x.rootBone && x.rootBone.IsChildOf(rig) && (x.rootBone.name == "FrameA" || x.rootBone.name == "FrameB")));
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

        // phase 4a: every extra orange exit carries the same copy bodies and the same mirrored / swap curves as exit 1
        var exitCopies = PortalExits.Copies(rig);
        if (exitCopies.Count > 1)
        {
            (int skins, int curves) Count(Transform c)
            {
                var pre = AnimationUtility.CalculateTransformPath(c, root) + "/";
                int n = clips.Sum(cl => AnimationUtility.GetCurveBindings(cl).Concat(AnimationUtility.GetObjectReferenceCurveBindings(cl)).Count(b => b.path.StartsWith(pre, StringComparison.Ordinal) && b.propertyName != "material." + PortalShaderPatch.HideProp));
                return (c.GetComponentsInChildren<SkinnedMeshRenderer>(true).Count(s => s.sharedMesh || !s.forceRenderingOff), n);
            }
            var first = Count(exitCopies[0]);
            var odd = exitCopies.Skip(1).Select(c => (c.parent.name, Count(c))).Where(x => x.Item2 != first).ToList();
            sb.AppendLine(odd.Count == 0 ? $"OK: {exitCopies.Count} copies (orange exits + clone bodies / clone exits), each {first.skins} copy skins and {first.curves} copy curves"
                                         : $"COPIES DIFFER from exit 1 ({first.skins} skins / {first.curves} curves): {string.Join(", ", odd.Select(x => $"{x.name} {x.Item2.skins}/{x.Item2.curves}"))}");
        }
        return sb.ToString();
    }

    internal static HashSet<AnimationClip> Always(VRCAvatarDescriptor d)
    {
        // A full-weight, unmasked single-state FX layer (e.g. Defaults) overrides the scene
        // value. Conditional writers still need matching rest values when their states exit.
        var always = new HashSet<AnimationClip>();
        var fx = d.baseAnimationLayers.FirstOrDefault(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX);
        if (fx.animatorController is AnimatorController controller && (!fx.mask || fx.mask.transformCount == 0))
        {
            var controls = PortalBuildBounds.Behaviours(d).ToList();
            bool playable = controls.OfType<VRC.SDKBase.VRC_PlayableLayerControl>()
                .Any(c => c.layer == VRC.SDKBase.VRC_PlayableLayerControl.BlendableLayer.FX);
            var controlled = new HashSet<int>(controls.OfType<VRC.SDKBase.VRC_AnimatorLayerControl>()
                .Where(c => c.playable == VRC.SDKBase.VRC_AnimatorLayerControl.BlendableLayer.FX).Select(c => c.layer));
            var layers = controller.layers;
            for (int i = 0; !playable && i < layers.Length; i++)
            {
                var layer = layers[i];
                if (controlled.Contains(i) || layer.syncedLayerIndex >= 0 || !layer.stateMachine || layer.blendingMode == AnimatorLayerBlendingMode.Additive ||
                    i > 0 && layer.defaultWeight != 1 || layer.avatarMask && layer.avatarMask.transformCount > 0) continue;
                var states = PortalBuildClips.AllStates(layer.stateMachine).Take(2).ToArray();
                if (states.Length == 1 && states[0].motion is AnimationClip clip) always.Add(clip);
            }
        }
        return always;
    }
}
