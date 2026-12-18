using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// Echo Portals: Poiyomi gets Echo's own ring cut (the lilToon one) at the start of every fragment program. Poiyomi Pro's
// licence forbids shipping its files (even modified), so nothing of Poiyomi is shipped: at build time, after Thry has
// locked the avatar's materials, this reads the user's OWN locked shader, inserts the cut and saves it next to it as
// "Hidden/Locked/PortalPatched/<hash>". Build-only material copies use it; the user's materials and Poiyomi install stay
// as they are. Same idea as VRCFury's SPS patcher (an SPS-patched locked shader is patched the same way).
public static class PortalShaderPatch
{
    // Size slider: the baked radius is multiplied by lerp(PortalSize.Min, PortalSize.Max, _PortalRingSize); the property is
    // added to the patched shader (default 0 = smallest; the menu slider's default puts it at 1x)
    public const string SizeProp = "_PortalRingSize";
    // full portaling: 1 = this body is hidden completely (the set cut at the other ring shows instead)
    public const string HideProp = "_PortalHide";

    public static bool IsPortalMaterial(Material m) => PortalShaders.Cut(m) != null;


    // ---- v6: Echo's own cut, independent of Poiyomi's Dissolve ----
    // Every fragment program of the user's locked shader gets the lilToon cut's properties and clip function, and the
    // fragment entry discards cut pixels first: Base, Add, Outline and ShadowCaster alike (an early discard also stops a
    // cut part from glowing under pixel lights or leaving a dithered ghost). i.localPos is the mesh's object space, which
    // for a portal body is its frame. The material's own Dissolve, render mode and queue are left as the user set them.
    const int CutVersion = 6;
    public const string CopyProp = "_PortalCopy";
    public const string CutMarker = "// EchoPortals cut v6";
    const float EdgeWidth = 0.024f;   // the edge glow fades over 2.4 cm from the plane, whatever the ring size
    static string G(float v) => v.ToString("0.0#####", CultureInfo.InvariantCulture);

    // EchoPortalClip, generated from Echo's constants. The same text as Shaders/lilToon/lilCustomShaderInsert.lilblock
    // lines 10-23 (ClipParity checks it), so the two shader families cut alike and share the clip, mirror and menu code.
    public static string[] ClipFunction() => new[]
    {
        "    float EchoPortalClip(float3 p)",
        "    {",
        $"        float radius = {G(PortalBuilder.RingRadius)} * lerp({G(PortalSize.Min)}, {G(PortalSize.Max)}, {SizeProp});",
        "        bool insideDisc = dot(p.xy, p.xy) <= radius * radius;",
        "        // Echo turns the exit skeleton through 180 degrees about Y.",
        "        // Undo that flip for the half-space test. The disc is unchanged.",
        $"        bool exitSide = {CopyProp} > 0.5;",
        $"        float depth = exitSide ? {G(PortalBuilder.D)} - p.z : p.z - {G(PortalBuilder.D)};",
        "        bool through = depth >= 0.0 && insideDisc;",
        $"        if ({HideProp} >= 0.5 || through != exitSide) discard;",
        "",
        $"        // Fade over {G(EdgeWidth * 100)} cm from the plane, independent of ring size.",
        $"        return insideDisc ? saturate(1.0 - abs(depth) / {G(EdgeWidth)}) : 0.0;",
        "    }",
    };

    // lilblock: the text of lilCustomShaderInsert.lilblock. True if its lines 10-23 equal ClipFunction().
    public static bool ClipParity(string lilblock, out string detail)
    {
        var lines = lilblock.Replace("\r\n", "\n").Split('\n');
        var mine = ClipFunction();
        if (lines.Length < 23) { detail = $"lilblock has {lines.Length} lines"; return false; }
        for (int i = 0; i < mine.Length; i++)
            if (lines[9 + i].TrimEnd() != mine[i].TrimEnd()) { detail = $"line {10 + i}: lilblock '{lines[9 + i].Trim()}' vs Poiyomi '{mine[i].Trim()}'"; return false; }
        detail = $"lines 10-23 equal ({mine.Length} lines)";
        return true;
    }

    static readonly Regex ProgramRx = new Regex(@"(?ms)^([ \t]*)(CGPROGRAM|HLSLPROGRAM)[ \t]*\r?\n(.*?)^[ \t]*(ENDCG|ENDHLSL)\b");
    static readonly Regex FragPragma = new Regex(@"(?m)^[ \t]*#pragma[ \t]+fragment[ \t]+frag\b");
    // the fragment entry; the outline's signature spans #ifdef / out SV_Coverage lines
    static readonly Regex FragEntry = new Regex(@"float4 frag\(VertexOut i\b.*?\)\s*:\s*SV_Target\s*\{", RegexOptions.Singleline);
    static readonly Regex FinalReturn = new Regex(@"(?m)^([ \t]*)(return float4\(poiFragData\.finalColor, poiFragData\.alpha\))");
    static readonly Regex PropertiesRx = new Regex(@"(?m)^([ \t]*Properties[ \t]*(\r?\n[ \t]*)?\{[ \t]*\r?)$");

    // Poiyomi's locked shader with the cut in every fragment program; throws (naming the program) if a program with a
    // fragment entry doesn't match exactly once
    public static string PatchSource(string src, out int sites)
    {
        int n = 0, glows = 0, programs = 0;
        var outText = ProgramRx.Replace(src, mm =>
        {
            var body = mm.Groups[3].Value;
            int pragmas = FragPragma.Matches(body).Count;
            if (pragmas == 0) return mm.Value;   // no fragment program (a GrabPass has none at all)
            programs++;
            int entries = FragEntry.Matches(body).Count;
            if (pragmas != 1 || entries != 1)
                throw new Exception($"Echo Portals doesn't recognise this Poiyomi version: program {programs} has {pragmas} fragment pragma(s) and {entries} frag(VertexOut i) entr{(entries == 1 ? "y" : "ies")}");
            var ind = mm.Groups[1].Value + "\t";
            body = FragEntry.Replace(body, f => f.Value + "\n" + ind + "\tfloat echoPortalEdge = EchoPortalClip(i.localPos.xyz); " + CutMarker, 1);
            n++;
            body = FinalReturn.Replace(body, r =>
            {
                glows++;
                var i2 = r.Groups[1].Value;
                return i2 + "#if defined(POI_PASS_BASE) || defined(POI_PASS_OUTLINE)\n" +
                       i2 + "poiFragData.finalColor += " + EdgeGlow + " * (5.0 * echoPortalEdge * echoPortalEdge);\n" +
                       i2 + "#endif\n" + r.Value;
            });
            var head = ind + $"float {SizeProp}; float {HideProp}; float {CopyProp}; {CutMarker}\n" +
                       string.Join("\n", ClipFunction().Select(l => l.Length == 0 ? "" : ind + l)) + "\n";
            return mm.Value.Substring(0, mm.Value.IndexOf('\n') + 1) + head + body + mm.Value.Substring(mm.Groups[3].Index - mm.Index + mm.Groups[3].Length);
        });
        if (n == 0) throw new Exception("Echo Portals doesn't recognise this Poiyomi version: no fragment program found");
        if (glows == 0) Debug.LogWarning("[Portal] no final colour line found for the portal edge glow (the cut still works)");
        int props = 0;
        outText = PropertiesRx.Replace(outText, mm => props++ == 0 ? mm.Value.TrimEnd('\r') +
            "\n\t\t[HideInInspector] " + SizeProp + " (\"Echo Portals ring size\", Float) = 0" +
            "\n\t\t[HideInInspector] " + HideProp + " (\"Echo Portals hide\", Float) = 0" +
            "\n\t\t[HideInInspector] " + CopyProp + " (\"Echo Portals exit side\", Float) = 0" : mm.Value);
        if (props == 0) throw new Exception("Echo Portals: no Properties block found");
        sites = n;
        return outText;
    }

    // Poiyomi's old Dissolve edge colour (Echo set it on every cut material up to 0.2.4)
    const string EdgeGlow = "float3(0.3, 0.85, 1.0)";

    // 0.2.4 and older took the material: the cut no longer reads anything from it
    [Obsolete("0.2.5: the cut doesn't depend on the material; use PatchSource(src, out sites)")]
    public static string PatchSource(string src, Material m, out int sites) => PatchSource(src, out sites);

    static readonly Dictionary<string, Shader> patchedShaders = new Dictionary<string, Shader>();

    // the patched shader for a locked portal material (one per locked source)
    public static Shader PatchedShader(Material m)
    {
        var shader = m.shader;
        if (shader.name.StartsWith("Hidden/Locked/PortalPatched/", StringComparison.Ordinal)) return shader;
        if (!shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal))
            throw new Exception($"material '{m.name}' isn't locked (Thry lock runs before this step on upload)");
        var srcPath = AssetDatabase.GetAssetPath(shader);
        if (string.IsNullOrEmpty(srcPath)) throw new Exception($"no source file for shader {shader.name}");
        var src = System.IO.File.ReadAllText(srcPath);
        // the material swap step (90) upgrades every 0.2.4 cut copy it finds; one that arrives here came from a later tool
        if (PortalPoiyomi.LegacyCut(m))
            throw new Exception($"material '{m.name}' is still cut by Poiyomi's Dissolve (made by Echo Portals 0.2.4 or older) and wasn't upgraded. " +
                                "Select the avatar and use Tools > Echo Portals > Upgrade materials, or remove Echo Portals and install it again.");
        if (src.Contains(CutMarker)) return shader;
        var key6 = Hash($"{CutVersion}|{srcPath}|{Hash(src)}");
        if (patchedShaders.TryGetValue(key6, out var cached6) && cached6) return cached6;
        var name6 = "Hidden/Locked/PortalPatched/" + key6;
        var outPath6 = System.IO.Path.GetDirectoryName(srcPath).Replace('\\', '/') + "/EchoPortals " + key6 + ".shader";
        var have = AssetDatabase.LoadAssetAtPath<Shader>(outPath6);
        if (!have || ShaderUtil.ShaderHasError(have))
        {
            var text = PatchSource(src, out int sites);
            text = Regex.Replace(text, @"^(\s*Shader\s+)""[^""]*""", $"$1\"{name6}\"", RegexOptions.None, TimeSpan.FromSeconds(5));
            System.IO.File.WriteAllText(outPath6, text);
            AssetDatabase.ImportAsset(outPath6, ImportAssetOptions.ForceSynchronousImport);
            have = AssetDatabase.LoadAssetAtPath<Shader>(outPath6);
            if (!have) throw new Exception($"patched shader didn't import: {outPath6}");
            if (!Compiles(have, m)) throw new Exception($"patched shader has errors: {outPath6} ({sites} fragment programs): {FirstError(have)}");
            Debug.Log($"[Portal] patched {shader.name} -> {name6} ({sites} fragment programs)");
        }
        return patchedShaders[key6] = have;
    }

    // compile every pass for the material's keywords now (import alone compiles nothing), then ask for errors
    static bool Compiles(Shader s, Material like)
    {
        var t = new Material(s) { shaderKeywords = like.shaderKeywords };
        try { for (int i = 0; i < t.passCount; i++) ShaderUtil.CompilePass(t, i, true); }
        finally { UnityEngine.Object.DestroyImmediate(t); }
        return !ShaderUtil.ShaderHasError(s);
    }

    static string FirstError(Shader s) =>
        ShaderUtil.GetShaderMessages(s).Where(x => x.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
            .Select(x => $"{x.message} (line {x.line})").FirstOrDefault() ?? "(no message)";

    static string Hash(string s)
    {
        using (var md5 = System.Security.Cryptography.MD5.Create())
            return string.Concat(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s)).Take(8).Select(b => b.ToString("x2")));
    }

    // build copy of a portal material on the patched shader, saved as an asset (the upload drops non-asset materials)
    static readonly Dictionary<Material, Material> buildCopies = new Dictionary<Material, Material>();
    static Material BuildCopy(Material m)
    {
        var backend = PortalShaders.Cut(m);
        if (backend == null) return m;
        if (buildCopies.TryGetValue(m, out var c) && c) return c;
        c = backend.PatchAtBuild(m);
        if (!c) return m;
        return buildCopies[m] = c;
    }

    // swap every portal material on the avatar (renderers + material-swap animations) for its patched build copy
    public static string Apply(GameObject avatar)
    {
        buildCopies.Clear();
        int slots = 0, keys = 0;
        foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
        {
            var mats = r.sharedMaterials; bool changed = false;
            for (int i = 0; i < mats.Length; i++) { var c = BuildCopy(mats[i]); if (c != mats[i]) { mats[i] = c; changed = true; slots++; } }
            if (changed) r.sharedMaterials = mats;
        }
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        if (d)
        {
            var map = PortalBuildClips.MapFor(avatar);
            var root = avatar.transform;
            var bodies = new HashSet<string>();
            var rig = root.Find(PortalBuilder.RigName);
            bool hasLilToon = false;
            foreach (var s in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!s.rootBone || (s.rootBone.name != "FrameA" && s.rootBone.name != "FrameB")) continue;
                var path = AnimationUtility.CalculateTransformPath(s.transform, root);
                bodies.Add(path);
                // only Echo's own frames: an unrelated bone that happens to be called FrameA/FrameB isn't a portal body
                bool inRig = rig && s.rootBone.IsChildOf(rig);
                // A later build step could have replaced a resting slot after swap conversion.
                var mats = s.sharedMaterials;
                for (int i = 0; i < mats.Length; i++)
                {
                    var m = mats[i];
                    if (!PortalShaders.LilToon.Recognizes(m) || !inRig) continue;
                    hasLilToon = true;
                    if (PortalShaders.Cut(m) == null)
                        throw new Exception($"uncut lilToon material '{m.name}' on {path}, slot {i}, resting: " +
                            (PortalSwapBuild.Why(m) ?? "the portal cut is missing after material conversion. Check the build steps and reimport Echo Portals' Shaders/lilToon folder (in Assets/EchoPortals or Packages/com.nexrush.echo-portals)."));
                }
            }
            var uncut = new HashSet<string>();
            foreach (var clip in PortalBuildClips.Clips(d))
                foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal)))
                {
                    var frames = AnimationUtility.GetObjectReferenceCurve(clip, b);
                    // a menu that swaps an UNCUT material onto a portal body that the swap step (PortalSwapBuild, 90)
                    // couldn't convert = part of the body that never goes through the portal: stop the build instead of shipping it
                    if (bodies.Contains(b.path))
                        foreach (var k in frames)
                        {
                            if (!(k.value is Material um)) continue;
                            if (PortalShaders.LilToon.Recognizes(um)) hasLilToon = true;
                            if (PortalShaders.NeedsCut(um))
                                uncut.Add($"'{um.name}' on {b.path}, {b.propertyName.Replace("m_Materials.Array.data", "slot ")}, clip '{clip.name}'" +
                                          (PortalSwapBuild.Why(um) is string w ? $": {w}" : ": not converted (did the material swap step run?)"));
                        }
                    bool changed = false;
                    for (int i = 0; i < frames.Length; i++)
                        if (frames[i].value is Material m) { var c = BuildCopy(m); if (c != m) { frames[i].value = c; changed = true; keys++; } }
                    // never edit the user's own clip (e.g. the installer's swap clips): write into a build clone
                    if (changed) AnimationUtility.SetObjectReferenceCurve(PortalBuildClips.Writable(clip, map), b, frames);
                }
            if (uncut.Count > 0) throw new Exception("a menu swaps in a material the portal can't cut, on a part that goes through the portal. " +
                $"Switch that material swap off, or use {PortalShaders.Names}. Reinstalling Echo Portals won't change this. " +
                string.Join("; ", uncut.Take(6)) + (uncut.Count > 6 ? $" (+{uncut.Count - 6} more)" : ""));
            PortalBuildClips.Rewire(d, map);
            // ring size: with the Size slider the animator drives the property from 0 (smallest); an install from before the
            // slider has no curve for it, so its patched materials must sit at the 1x value or the cut would be half the ring
            bool sized = PortalBuildClips.Clips(d).Any(c => AnimationUtility.GetCurveBindings(c).Any(b => b.propertyName == "material." + SizeProp));
            // lilToon skips patching, so these can be shared authoring materials. Never resize them in place.
            if (!sized && hasLilToon)
                throw new Exception("this Echo Portals install has no Size slider. For lilToon portal parts, remove and install again so the cut matches the ring.");
            foreach (var c in buildCopies.Values.Where(c => c && c.HasProperty(SizeProp)).Distinct())
            { c.SetFloat(SizeProp, sized ? 0f : PortalSize.DefaultSlider); EditorUtility.SetDirty(c); }
        }
        AssetDatabase.SaveAssets();
        return $"[Portal] shader patch: {slots} renderer slots + {keys} swap keys on {patchedShaders.Count} patched shaders";
    }
}

public sealed class PortalShaderPatchBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99850;   // after Thry's lock-on-upload (100), VRCFury and NDMF; before the bounds step (99900)

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        try { Debug.Log(PortalShaderPatch.Apply(avatar)); return true; }
        catch (Exception e)
        {
            // never upload a portal avatar whose cut doesn't work
            PortalLog.Failed("shader patch", e);
            return false;
        }
    }
}
