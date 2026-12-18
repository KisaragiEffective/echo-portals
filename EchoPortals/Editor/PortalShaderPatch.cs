using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// Echo Portals: the ring-limited cut needs one extra line in Poiyomi's point-to-point dissolve code. Poiyomi Pro's licence
// forbids shipping its files (even modified), so nothing of Poiyomi is shipped: at build time, after Thry has locked the
// avatar's materials, this reads the user's OWN locked shader, inserts the ring line and saves it next to it as
// "Hidden/Locked/PortalPatched/<hash>". Build-only material copies use it; the user's materials and Poiyomi install stay
// as they are. Same idea as VRCFury's SPS patcher.
public static class PortalShaderPatch
{
    public const string Marker = "// EchoPortals ring";
    const int Version = 5;   // bump when the inserted code changes (2: dither guard, 3: animatable ring size, 4: hide switch, 5: discard cut pixels)
    // Size slider: the baked radius is multiplied by lerp(PortalSize.Min, PortalSize.Max, _PortalRingSize); the property is
    // added to the patched shader (default 0 = smallest; the menu slider's default puts it at 1x)
    public const string SizeProp = "_PortalRingSize";
    // full portaling: 1 = this body is hidden completely (the set cut at the other ring shows instead)
    public const string HideProp = "_PortalHide";

    // Poiyomi Pro / Toon 10 and 11: gradient along start->end; our line ramps it to "not cut" outside the ring radius
    static readonly Regex Gradient = new Regex(@"(?m)^([ \t]*)float gradient = projection / \(lineLength \+ EPSILON\);[ \t]*\r?$");
    // Poiyomi Toon 9.3: the local-space branch ends with edgeAlpha *= 1 - dissolveAlpha;
    static readonly Regex Toon93 = new Regex(@"(?m)^([ \t]*)distanceTo = dot\(pos - currentPos, direction\)[^\n]*\n[^\n]*\n[^\n]*\n[ \t]*edgeAlpha \*= 1 - dissolveAlpha;[ \t]*\r?$");

    // alpha dithering lifts a fully dissolved alpha of 0 up to ~0.019, over the 0.01 clip: a faint dithered ghost of the cut part
    // (seen on a fishnet bodysuit). Guard: dithering leaves (near-)zero alpha alone.
    static readonly Regex Dither = new Regex(@"(?m)^([ \t]*)(poiFragData\.alpha = saturate\(poiFragData\.alpha - \(dither \* \(1 - poiFragData\.alpha\) \* [^;\n]+\)\);)");
    public const string DitherMarker = "// EchoPortals dither";

    // Poiyomi Pro / Toon 10 and 11: a cut pixel only gets alpha 0. Cutout and fade materials then drop it in every pass, but
    // shaders whose light (ForwardAdd) pass blends One One with no alpha clip - the Grab Pass shader on eyes/mouth - still
    // add each pixel light's colour over it: the cut-away eyes floated, lit, in worlds with pixel lights. Fix: discard a
    // pixel the dissolve fully hides, in every pass.
    static readonly Regex DissolveApply = new Regex(@"(?m)^([ \t]*)(poiFragData\.alpha = lerp\(poiFragData\.alpha, dissolveToTexture\.a, dissolveAlpha \* DISSOLVE_BLEND_MAX\);|poiFragData\.alpha \*= targetAlpha;)[ \t]*\r?$");
    public const string DiscardMarker = "// EchoPortals discard";

    public static bool IsPortalMaterial(Material m) => PortalShaders.Cut(m) != null;

    static string F(float v) => v.ToString("0.######", CultureInfo.InvariantCulture);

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

    // patched source text, or throws if this Poiyomi version isn't recognised
    public static string PatchSource(string src, Material m, out int sites)
    {
        float r0 = -Float(m, "_SphericalDissolveRadius", -PortalBuilder.RingRadius);
        string R = $"({F(r0)} * lerp({F(PortalSize.Min)}, {F(PortalSize.Max)}, {SizeProp}))";
        bool inv = PortalShaders.Poiyomi.Inverted(m);
        float a = Float(m, "_DissolveAlpha", 0.5f);
        int n = 0;
        string outText;
        if (Gradient.IsMatch(src))
        {
            outText = Gradient.Replace(src, mm =>
            {
                n++;
                var ind = mm.Groups[1].Value;
                var ringG = $"float ringG = {F(a)} + ({R} - length(cross(pos - start, direction))) / (lineLength + EPSILON);";
                var apply = (inv ? "gradient = min(gradient, ringG);" : $"gradient = max(gradient, {F(2 * a)} - ringG);") + $" gradient = lerp(gradient, -1, step(0.5, {HideProp}));";
                return mm.Value.TrimEnd('\r') + "\n" + ind + "{ " + ringG + " " + apply + " } " + Marker;
            });
        }
        else if (Toon93.IsMatch(src))
        {
            var s = m.HasProperty("_DissolveStartPoint") ? m.GetVector("_DissolveStartPoint") : new Vector4(0, 0, PortalBuilder.D + 1, 0);
            float e = m.HasProperty("_DissolveP2PEdgeLength") ? m.GetFloat("_DissolveP2PEdgeLength") : 0.025f;
            outText = Toon93.Replace(src, mm =>
            {
                n++;
                var ind = mm.Groups[1].Value;
                var d2 = inv ? "min(distanceTo, ringD)" : "max(distanceTo, -ringD)";
                return mm.Value.TrimEnd('\r') + "\n" + ind + $"{{ float ringD = {R} - length(cross(pos - float3({F(s.x)}, {F(s.y)}, {F(s.z)}), direction)); float d2 = {d2}; d2 = lerp(d2, -1, step(0.5, {HideProp})); " +
                       $"edgeAlpha = smoothstep({F(e)} + .00001, 0, d2); dissolveAlpha = step(d2, 0); edgeAlpha *= 1 - dissolveAlpha; }} " + Marker;
            });
        }
        else throw new Exception("Echo Portals doesn't recognise this Poiyomi version's dissolve code");
        // the size property: declared in Properties and as a uniform in every program block
        int props = 0;
        outText = Regex.Replace(outText, @"(?m)^([ \t]*Properties[ \t]*(\r?\n[ \t]*)?\{[ \t]*\r?)$", mm => props++ == 0 ? mm.Value.TrimEnd('\r') + "\n\t\t[HideInInspector] " + SizeProp + " (\"Echo Portals ring size\", Float) = 0\n\t\t[HideInInspector] " + HideProp + " (\"Echo Portals hide\", Float) = 0" : mm.Value);
        if (props == 0) throw new Exception("Echo Portals: no Properties block found");
        outText = Regex.Replace(outText, @"(?m)^([ \t]*)(CGPROGRAM|HLSLPROGRAM)[ \t]*\r?$", mm => mm.Value.TrimEnd('\r') + "\n" + mm.Groups[1].Value + "float " + SizeProp + "; float " + HideProp + ";");
        int dithers = 0;
        outText = Dither.Replace(outText, mm => { dithers++; return mm.Groups[1].Value + "if (poiFragData.alpha > 0.001) " + mm.Groups[2].Value + " " + DitherMarker; });
        int discards = 0;
        outText = DissolveApply.Replace(outText, mm => { discards++; return mm.Value.TrimEnd('\r') + " if (dissolveAlpha > 0.999 && poiFragData.alpha < 0.001) discard; " + DiscardMarker; });
        if (Gradient.IsMatch(src) && discards == 0) Debug.LogWarning($"[Portal] {m.name}: no dissolve-alpha line found to guard - under pixel lights a cut part may still glow on shaders without alpha clipping");
        int ditherCalls = Regex.Matches(src, @"dither = calcDither\(").Count;
        if (ditherCalls != dithers) Debug.LogWarning($"[Portal] {m.name}: {ditherCalls} dithering blocks but {dithers} guarded - a fully cut part may show a faint dithered ghost");
        sites = n;
        return outText;
    }

    static readonly Dictionary<string, Shader> patchedShaders = new Dictionary<string, Shader>();

    static float Float(Material m, string property, float fallback) => m.HasProperty(property) ? m.GetFloat(property) : fallback;

    // the patched shader for a locked portal material (cached per source + values)
    public static Shader PatchedShader(Material m)
    {
        var shader = m.shader;
        if (shader.name.StartsWith("Hidden/Locked/PortalPatched/", StringComparison.Ordinal)) return shader;
        if (!shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal))
            throw new Exception($"material '{m.name}' isn't locked (Thry lock runs before this step on upload)");
        var srcPath = AssetDatabase.GetAssetPath(shader);
        if (string.IsNullOrEmpty(srcPath)) throw new Exception($"no source file for shader {shader.name}");
        var src = System.IO.File.ReadAllText(srcPath);
        if (PortalPoiyomi.LegacyCut(m)) return PatchedShaderV5(m, shader, srcPath, src);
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

    // 0.2.4's patch (ring line in Poiyomi's point-to-point Dissolve) for materials still cut by Dissolve
    static Shader PatchedShaderV5(Material m, Shader shader, string srcPath, string src)
    {
        if (src.Contains("PortalLab ring") || src.Contains(Marker)) return shader;   // already carries a ring patch (an older hand patch)
        float r = -Float(m, "_SphericalDissolveRadius", -PortalBuilder.RingRadius);
        // the same inputs PatchSource reads, with its fallbacks: a Thry-renamed animated property (e.g. _DissolveAlpha_Body)
        // leaves the plain name off the locked shader, and Get* on a missing name logs an error
        var key = Hash($"{Version}|{srcPath}|{src.Length}|{src.GetHashCode()}|{r}|{Float(m, "_SphericalDissolveInvert", 0)}|{Float(m, "_DissolveAlpha", 0.5f)}|{(m.HasProperty("_DissolveStartPoint") ? m.GetVector("_DissolveStartPoint").ToString("F4") : "")}|{(m.HasProperty("_DissolveP2PEdgeLength") ? m.GetFloat("_DissolveP2PEdgeLength") : 0)}");
        if (patchedShaders.TryGetValue(key, out var cached) && cached) return cached;
        var name = "Hidden/Locked/PortalPatched/" + key;
        var outPath = System.IO.Path.GetDirectoryName(srcPath).Replace('\\', '/') + "/EchoPortals " + key + ".shader";
        var existing = AssetDatabase.LoadAssetAtPath<Shader>(outPath);
        if (!existing || ShaderUtil.ShaderHasError(existing))
        {
            var text = PatchSource(src, m, out int sites);
            text = Regex.Replace(text, @"^(\s*Shader\s+)""[^""]*""", $"$1\"{name}\"", RegexOptions.None, TimeSpan.FromSeconds(5));
            System.IO.File.WriteAllText(outPath, text);
            AssetDatabase.ImportAsset(outPath, ImportAssetOptions.ForceSynchronousImport);
            existing = AssetDatabase.LoadAssetAtPath<Shader>(outPath);
            if (!existing) throw new Exception($"patched shader didn't import: {outPath}");
            if (ShaderUtil.ShaderHasError(existing)) throw new Exception($"patched shader has errors: {outPath} ({sites} sites)");
            Debug.Log($"[Portal] patched {shader.name} -> {name} ({sites} sites)");
        }
        return patchedShaders[key] = existing;
    }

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
