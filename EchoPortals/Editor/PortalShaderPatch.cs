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
    // A skinned mesh's object space follows the frame's position and rotation, but its units stay world metres.
    public const string ScaleProp = "_PortalScale";
    // full portaling: 1 = this body is hidden completely (the set cut at the other ring shows instead)
    public const string HideProp = "_PortalHide";

    public static bool IsPortalMaterial(Material m) => PortalShaders.Cut(m) != null;


    // ---- v7: Echo's own cut, independent of Poiyomi's Dissolve ----
    // Every fragment program of the user's locked shader gets the lilToon cut's properties and clip function, and the
    // fragment entry discards cut pixels first: Base, Add, Outline and ShadowCaster alike (an early discard also stops a
    // cut part from glowing under pixel lights or leaving a dithered ghost). i.localPos is the mesh's object space, which
    // for a portal body is its frame. The material's own Dissolve, render mode and queue are left as the user set them.
    const int CutVersion = 7;
    public const string CopyProp = "_PortalCopy";
    public const string CutMarker = "// EchoPortals cut v7";
    const float EdgeWidth = 0.024f;   // the edge glow fades over 2.4 cm from the plane, whatever the ring size
    static string G(float v) => v.ToString("0.0#####", CultureInfo.InvariantCulture);

    // EchoPortalClip, generated from Echo's constants. The same text as Shaders/lilToon/lilCustomShaderInsert.lilblock
    // lines 10-24 (ClipParity checks it), so the two shader families cut alike and share the clip, mirror and menu code.
    public static string[] ClipFunction() => new[]
    {
        "    float EchoPortalClip(float3 p)",
        "    {",
        $"        float radius = {G(PortalBuilder.RingRadius)} * lerp({G(PortalSize.Min)}, {G(PortalSize.Max)}, {SizeProp}) * {ScaleProp};",
        "        bool insideDisc = dot(p.xy, p.xy) <= radius * radius;",
        "        // Echo turns the exit skeleton through 180 degrees about Y.",
        "        // Undo that flip for the half-space test. The disc is unchanged.",
        $"        bool exitSide = {CopyProp} > 0.5;",
        $"        float plane = {G(PortalBuilder.D)} * {ScaleProp};",
        "        float depth = exitSide ? plane - p.z : p.z - plane;",
        "        bool through = depth >= 0.0 && insideDisc;",
        $"        if ({HideProp} >= 0.5 || through != exitSide) discard;",
        "",
        $"        // Fade over {G(EdgeWidth * 100)} cm from the plane, independent of ring size.",
        $"        return insideDisc ? saturate(1.0 - abs(depth) / {G(EdgeWidth)}) : 0.0;",
        "    }",
    };

    // lilblock: the text of lilCustomShaderInsert.lilblock. True if its lines 10-24 equal ClipFunction().
    public static bool ClipParity(string lilblock, out string detail)
    {
        var lines = lilblock.Replace("\r\n", "\n").Split('\n');
        var mine = ClipFunction();
        if (lines.Length < 9 + mine.Length) { detail = $"lilblock has {lines.Length} lines"; return false; }
        for (int i = 0; i < mine.Length; i++)
            if (lines[9 + i].TrimEnd() != mine[i].TrimEnd()) { detail = $"line {10 + i}: lilblock '{lines[9 + i].Trim()}' vs Poiyomi '{mine[i].Trim()}'"; return false; }
        detail = $"lines 10-24 equal ({mine.Length} lines)";
        return true;
    }

    static readonly Regex ProgramRx = new Regex(@"(?ms)^([ \t]*)(CGPROGRAM|HLSLPROGRAM)[ \t]*\r?\n(.*?)^[ \t]*(ENDCG|ENDHLSL)\b");
    static readonly Regex FragPragma = new Regex(@"(?m)^[ \t]*#pragma[ \t]+fragment[ \t]+frag\b");
    // the fragment entry; the outline's signature spans #ifdef / out SV_Coverage lines. The return type varies (Pro 11's
    // Early Z pass returns POI_DEPTH_FRAG_OUT); the input is VertexOut, or the geometry output of the Lil Fur shell passes
    static readonly Regex FragEntry = new Regex(@"\b\w+[ \t]+frag[ \t]*\(\s*(VertexOut|PoiGeoToFragLilFur)\s+i\b.*?\)\s*:\s*SV_Target\s*(?:/\*.*?\*/\s*)?\{", RegexOptions.Singleline);
    // the position the cut tests, in the body's object space (= its portal frame): VertexOut carries it; a fur shell has
    // only its world position, which the object's inverse transform turns into the same space (a skinned mesh's object
    // space is its root bone's position and rotation)
    static string CutPosition(string input) => input == "VertexOut" ? "i.localPos.xyz" : "mul(unity_WorldToObject, float4(i.worldPos.xyz, 1)).xyz";
    static readonly Regex FinalReturn = new Regex(@"(?m)^([ \t]*)(return float4\(poiFragData\.finalColor, poiFragData\.alpha\))");
    static readonly Regex PropertiesRx = new Regex(@"(?m)^([ \t]*Properties[ \t]*(\r?\n[ \t]*)?\{[ \t]*\r?)$");

    // Poiyomi's locked shader with the cut in every fragment program; throws (naming the program) if a program with a
    // fragment entry doesn't match exactly once
    public static string PatchSource(string src, out int sites) => PatchSource(src, false, out sites, out _);

    // ---- rest pose (local-space features follow the body) ----
    // A portal body's object space is its frame, so Poiyomi's local-space features (local UVs, a local dissolve, emission
    // scroll, ...) would slide over the body as the frame moves. PortalRestPose bakes each body's rest position (in its
    // original root bone's space) into mesh UV4; with rest, the shader reads that as poiMesh.localPos. The cut keeps
    // i.localPos. Guarded where Poiyomi itself uses TEXCOORD4 (motion vectors, tessellation). All or nothing per shader:
    // restApplied = false if any program that sets poiMesh.localPos lacks one of the anchors.
    const string RestGuard = "#if !defined(POI_PASS_MOTION_VECTORS) && !defined(POI_TESSELLATED)";
    static readonly Regex AppData = new Regex(@"struct appdata\s*\{.*?\n([ \t]*)\};", RegexOptions.Singleline);
    static readonly Regex VertexOutRx = new Regex(@"struct VertexOut\s*\{(.*?)\n([ \t]*)\};", RegexOptions.Singleline);
    static readonly Regex VertLocal = new Regex(@"(?m)^([ \t]*)o\.localPos = v\.vertex;[^\n]*$");
    static readonly Regex FragLocal = new Regex(@"(?m)^([ \t]*)poiMesh\.localPos = i\.localPos\.xyz;[^\n]*$");

    static string RestProgram(string body)
    {
        // tessellated programs reuse TEXCOORD4 and fur shells have no VertexOut in the fragment: no rest pose there
        if (body.Contains("#define POI_TESSELLATED") || FragEntry.Match(body).Groups[1].Value != "VertexOut") return null;
        if (FragLocal.Matches(body).Count != 1 || VertLocal.Matches(body).Count != 1 || AppData.Matches(body).Count != 1 || VertexOutRx.Matches(body).Count != 1) return null;
        var vo = VertexOutRx.Match(body);
        var used = new HashSet<int>(Regex.Matches(vo.Groups[1].Value, @"TEXCOORD(\d+)|_COORDS\(\s*(\d+)\s*\)").Cast<Match>()
            .Select(x => int.Parse(x.Groups[1].Success ? x.Groups[1].Value : x.Groups[2].Value)));
        int n = 15; while (used.Contains(n)) n++;
        string Guarded(string ind, string line) => "\n" + RestGuard + "\n" + ind + line + "\n#endif";
        body = AppData.Replace(body, a => a.Value.Substring(0, a.Value.Length - a.Groups[1].Length - 2) + Guarded(a.Groups[1].Value + "\t", "float3 echoRest : TEXCOORD4;") + "\n" + a.Groups[1].Value + "};", 1);
        body = VertexOutRx.Replace(body, a => a.Value.Substring(0, a.Value.Length - a.Groups[2].Length - 2) + Guarded(a.Groups[2].Value + "\t", $"float3 echoRest : TEXCOORD{n};") + "\n" + a.Groups[2].Value + "};", 1);
        body = VertLocal.Replace(body, a => a.Value + Guarded(a.Groups[1].Value, "o.echoRest = v.echoRest;"), 1);
        body = FragLocal.Replace(body, a => a.Value + Guarded(a.Groups[1].Value, "poiMesh.localPos = i.echoRest; " + RestMarker), 1);
        return body;
    }
    public const string RestMarker = "// EchoPortals rest";

    // Does this locked shader use the body's local position beyond setting it (a local dissolve, emission scroll, a texture
    // on local UVs, ...)? Only then is the rest pose worth a mesh copy. Poiyomi always fills its local-UV slot
    // (poiMesh.uv[n] = calculatelocalUV(...)); that counts only if uv[n] is read, directly or through a function that
    // takes the UV index as an argument (Thry passes the locked index as a literal).
    public static bool ReadsLocal(string src) => LocalUse(src) != null;

    // the first live use of local space (for the log), or null
    public static string LocalUse(string src)
    {
        src = LiveCode(src);
        foreach (var line in src.Split('\n'))
        {
            if (line.IndexOf("poiMesh.localPos", StringComparison.Ordinal) < 0) continue;
            if (Regex.IsMatch(line, @"^\s*poiMesh\.localPos\s*=[^=]") || Regex.IsMatch(line, @"^\s*localUVs\[\d+\]\s*=\s*poiMesh\.localPos\.[xyz]\s*;")) continue;
            return line.Trim();
        }
        // function headers (not if / switch / for / while blocks, whose condition also ends in ") {")
        var headers = Regex.Matches(src, @"\b(?!(?:if|switch|for|while|else|do|return)\b)([A-Za-z_]\w*)\s*\(([^;{}()]*)\)\s*\{").Cast<Match>().ToList();
        string FunctionAt(int pos) => headers.LastOrDefault(h => h.Index < pos)?.Groups[1].Value;
        var byIndex = Regex.Matches(src, @"poiMesh\.uv\[\s*([A-Za-z_]\w*)\s*\]").Cast<Match>().Select(x => FunctionAt(x.Index)).Where(f => f != null).Distinct().ToList();
        foreach (var l in Regex.Matches(src, @"poiMesh\.uv\[(\d+)\]\s*=\s*calculatelocalUV\s*\(").Cast<Match>().Select(x => x.Groups[1].Value).Distinct())
        {
            // the local UV channel read directly (a constant index, maybe cast), or through an index an animation can
            // change (a property left in the locked shader: it may select the local channel)
            var direct = Regex.Match(src, $@"poiMesh\.uv\[\s*(?:\(\s*\w+\s*\)\s*)?(?:{l}(?:\.0+)?|_\w+)\s*\](?!\s*=[^=])");
            if (direct.Success) return "local UVs: " + src.Substring(Math.Max(0, direct.Index - 80), Math.Min(160, src.Length - Math.Max(0, direct.Index - 80))).Trim();
            foreach (var f in byIndex)
                foreach (Match call in Regex.Matches(src, $@"\b{Regex.Escape(f)}\s*\("))
                    if (Arguments(src, call.Index + call.Length).Any(a => Regex.IsMatch(a, $@"^(?:\(\s*\w+\s*\)\s*)?{l}(?:\.0+)?$"))) return $"local UVs through {f}(...)";
        }
        return null;
    }

    // A locked shader keeps the code of features that are off: Thry turns their switches into constants
    // ("if (0.0 >= 0.5)", "switch(2.0)") and leaves #ifdef blocks of keywords that nothing defines. Drop what can never
    // run, roughly (anything unclear is kept), so only live code counts as a use of local space.
    static string LiveCode(string src)
    {
        // #ifdef / #ifndef on names nothing defines (no #define, no keyword pragma)
        var defined = new HashSet<string>(Regex.Matches(src, @"(?m)^[ \t]*#define[ \t]+(\w+)").Cast<Match>().Select(x => x.Groups[1].Value));
        foreach (Match p in Regex.Matches(src, @"(?m)^[ \t]*#pragma[ \t]+(?:multi_compile|shader_feature)\w*[ \t]+(.*)$"))
            foreach (var w in Regex.Split(p.Groups[1].Value.Trim(), @"\s+")) defined.Add(w);
        var sb = new System.Text.StringBuilder(src.Length);
        var stack = new List<int>();   // per #if level: 0 = never runs, 1 = always runs, 2 = can't tell
        foreach (var raw in src.Split('\n'))
        {
            var t = raw.TrimStart();
            Match d;
            if ((d = Regex.Match(t, @"^#ifdef\s+(\w+)")).Success) stack.Add(defined.Contains(d.Groups[1].Value) ? 2 : 0);
            else if ((d = Regex.Match(t, @"^#ifndef\s+(\w+)")).Success) stack.Add(defined.Contains(d.Groups[1].Value) ? 2 : 1);
            else if (t.StartsWith("#if", StringComparison.Ordinal)) stack.Add(2);
            else if (t.StartsWith("#elif", StringComparison.Ordinal)) { if (stack.Count > 0) stack[stack.Count - 1] = stack[stack.Count - 1] == 1 ? 0 : 2; }
            else if (t.StartsWith("#else", StringComparison.Ordinal)) { if (stack.Count > 0) stack[stack.Count - 1] = stack[stack.Count - 1] == 0 ? 1 : stack[stack.Count - 1] == 1 ? 0 : 2; }
            else if (t.StartsWith("#endif", StringComparison.Ordinal)) { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else if (!stack.Contains(0)) sb.Append(raw).Append('\n');
        }
        var s = sb.ToString();
        // if (constant comparison) that is false: drop its statement or block
        var ifRx = new Regex(@"\bif\s*\(\s*(-?\d+(?:\.\d+)?)\s*(?:(>=|<=|==|!=|>|<)\s*(-?\d+(?:\.\d+)?)\s*)?\)");
        for (int from = 0; ;)
        {
            var m = ifRx.Match(s, from);
            if (!m.Success) break;
            double a = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            bool truth = !m.Groups[2].Success ? a != 0 : Compare(a, m.Groups[2].Value, double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
            if (truth) { from = m.Index + m.Length; continue; }
            int end = StatementEnd(s, m.Index + m.Length);
            s = s.Remove(m.Index, end - m.Index);
            from = m.Index;
        }
        // switch (constant): keep the matching case (or default)
        var swRx = new Regex(@"\bswitch\s*\(\s*(-?\d+)(?:\.0+)?\s*\)\s*\{");
        for (int from = 0; ;)
        {
            var m = swRx.Match(s, from);
            if (!m.Success) break;
            int close = Matching(s, m.Index + m.Length - 1);
            if (close < 0) { from = m.Index + m.Length; continue; }
            var body = s.Substring(m.Index + m.Length, close - m.Index - m.Length);
            var labels = Regex.Matches(body, @"(?m)^\s*(?:case\s+(-?\d+)\s*:|default\s*:)").Cast<Match>().ToList();
            Match pick = labels.FirstOrDefault(l => l.Groups[1].Success && l.Groups[1].Value == m.Groups[1].Value) ?? labels.FirstOrDefault(l => !l.Groups[1].Success);
            string kept = "";
            if (pick != null)
            {
                int i = labels.IndexOf(pick);
                int stop = i + 1 < labels.Count ? labels[i + 1].Index : body.Length;
                kept = body.Substring(pick.Index + pick.Length, stop - pick.Index - pick.Length);
            }
            s = s.Substring(0, m.Index) + "{" + kept + "}" + s.Substring(close + 1);
            from = m.Index + 1;
        }
        return s;
    }

    static bool Compare(double a, string op, double b) =>
        op == ">=" ? a >= b : op == "<=" ? a <= b : op == ">" ? a > b : op == "<" ? a < b : op == "==" ? a == b : a != b;

    // the end of the statement or {block} that starts at or after i
    static int StatementEnd(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        if (i < s.Length && s[i] == '{') { int c = Matching(s, i); return c < 0 ? i : c + 1; }
        int depth = 0;
        for (; i < s.Length; i++)
        {
            if (s[i] == '(') depth++; else if (s[i] == ')') depth--;
            else if (s[i] == ';' && depth <= 0) return i + 1;
        }
        return s.Length;
    }

    // the index of the '}' that closes the '{' at open, or -1
    static int Matching(string s, int open)
    {
        int depth = 0;
        for (int i = open; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    // the top-level, comma-separated arguments of a call whose '(' ends just before start
    static IEnumerable<string> Arguments(string s, int start)
    {
        int depth = 0, from = start;
        for (int i = start; i < s.Length && i < start + 4000; i++)
        {
            char c = s[i];
            if (c == '(' || c == '[') depth++;
            else if ((c == ')' || c == ']') && depth > 0) depth--;
            else if (c == ')' || (c == ',' && depth == 0)) { yield return s.Substring(from, i - from).Trim(); from = i + 1; if (c == ')') yield break; }
        }
    }

    // can this shader take the rest pose? Every program that sets poiMesh.localPos must take the rest edits, or none does
    // (tessellated programs and Lil Fur shells can't)
    public static bool RestPossible(string src)
    {
        var bodies = ProgramRx.Matches(src).Cast<Match>().Select(x => x.Groups[3].Value).Where(b => FragPragma.IsMatch(b) && FragLocal.IsMatch(b)).ToList();
        return bodies.Count > 0 && bodies.All(b => RestProgram(b) != null);
    }

    public static string PatchSource(string src, bool rest, out int sites, out bool restApplied)
    {
        if (rest) rest = RestPossible(src);
        restApplied = rest;
        int n = 0, glows = 0, programs = 0;
        var outText = ProgramRx.Replace(src, mm =>
        {
            var body = mm.Groups[3].Value;
            int pragmas = FragPragma.Matches(body).Count;
            if (pragmas == 0) return mm.Value;   // no fragment program (a GrabPass has none at all)
            programs++;
            int entries = FragEntry.Matches(body).Count;
            if (pragmas != 1 || entries != 1)
                throw new Exception($"Echo Portals doesn't recognise this Poiyomi version: program {programs} has {pragmas} fragment pragma(s) and {entries} frag(VertexOut / PoiGeoToFragLilFur i) entr{(entries == 1 ? "y" : "ies")}");
            var ind = mm.Groups[1].Value + "\t";
            if (rest && FragLocal.IsMatch(body)) body = RestProgram(body);
            body = FragEntry.Replace(body, f => f.Value + "\n" + ind + $"\tfloat echoPortalEdge = EchoPortalClip({CutPosition(f.Groups[1].Value)}); " + CutMarker, 1);
            n++;
            body = FinalReturn.Replace(body, r =>
            {
                glows++;
                var i2 = r.Groups[1].Value;
                return i2 + "#if defined(POI_PASS_BASE) || defined(POI_PASS_OUTLINE)\n" +
                       i2 + "poiFragData.finalColor += " + EdgeGlow + " * (5.0 * echoPortalEdge * echoPortalEdge);\n" +
                       i2 + "#endif\n" + r.Value;
            });
            var head = ind + $"float {SizeProp}; float {ScaleProp}; float {HideProp}; float {CopyProp}; {CutMarker}\n" +
                       string.Join("\n", ClipFunction().Select(l => l.Length == 0 ? "" : ind + l)) + "\n";
            return mm.Value.Substring(0, mm.Value.IndexOf('\n') + 1) + head + body + mm.Value.Substring(mm.Groups[3].Index - mm.Index + mm.Groups[3].Length);
        });
        if (n == 0)
        {
            // enough to tell a custom shader, a leftover include and a damaged lock apart from the message alone
            string List(string rx) => string.Join(", ", Regex.Matches(src, rx).Cast<Match>().Select(x => x.Groups[1].Value.Trim()).Distinct().Take(5).DefaultIfEmpty("none"));
            throw new Exception($"Echo Portals can't add its portal cut to this shader: no fragment program named 'frag' found ({src.Length} characters, " +
                $"{Regex.Matches(src, @"(?m)^[ \t]*(?:CG|HLSL)PROGRAM\b").Count} programs, fragment: {List(@"#[ \t]*pragma[ \t]+(?:fragment|surface)[ \t]+(\w+)")}, " +
                $"includes with pragmas: {List(@"#[ \t]*include_with_pragmas([^\r\n]*)")})");
        }
        if (glows == 0) Debug.LogWarning("[Portal] no final colour line found for the portal edge glow (the cut still works)");
        int props = 0;
        outText = PropertiesRx.Replace(outText, mm => props++ == 0 ? mm.Value.TrimEnd('\r') +
            "\n\t\t[HideInInspector] " + SizeProp + " (\"Echo Portals ring size\", Float) = 0" +
            "\n\t\t[HideInInspector] " + ScaleProp + " (\"Echo Portals avatar scale\", Float) = 1" +
            "\n\t\t[HideInInspector] " + HideProp + " (\"Echo Portals hide\", Float) = 0" +
            "\n\t\t[HideInInspector] " + CopyProp + " (\"Echo Portals exit side\", Float) = 0" : mm.Value);
        if (props == 0) throw new Exception("Echo Portals: no Properties block found");
        sites = n;
        return outText;
    }

    // the lilToon cut's edge colour (lilCustomShaderInsert.lilblock): cyan at full strength, not white like 0.2.4's colour
    // under this added 5x HDR fade would be
    const string EdgeGlow = "float3(0.02, 0.7, 1.0)";

    // 0.2.5 and older took the material: the cut no longer reads anything from it
    [Obsolete("0.2.6: the cut doesn't depend on the material; use PatchSource(src, out sites)")]
    public static string PatchSource(string src, Material m, out int sites) => PatchSource(src, out sites);

    static readonly Dictionary<string, Shader> patchedShaders = new Dictionary<string, Shader>();

    // the patched shader for a locked portal material (one per locked source, with or without the rest pose)
    public static Shader PatchedShader(Material m) => PatchedShader(m, false);
    public static Shader PatchedShader(Material m, bool rest)
    {
        var shader = m.shader;
        if (shader.name.StartsWith("Hidden/Locked/PortalPatched/", StringComparison.Ordinal))
        {
            if (m.HasProperty(ScaleProp)) return shader;
            throw new Exception($"'{m.name}' uses an old build shader. Use the original portal material instead of the cached build copy.");
        }
        if (!shader.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal))
            throw new Exception($"material '{m.name}' isn't locked (Thry lock runs before this step on upload)");
        var srcPath = AssetDatabase.GetAssetPath(shader);
        if (string.IsNullOrEmpty(srcPath)) throw new Exception($"no source file for shader {shader.name}");
        // VRCFury from 1.1543 on (SPS 3) saves its patched shader as a binary asset: there is no source text to cut
        if (srcPath.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
        {
            try { return PatchBinarySps(m); }
            catch (Exception e)
            {
                throw new Exception($"material '{m.name}' has an SPS plug on it, and its shader <{shader.name}> comes as a compiled file ({srcPath}). " +
                    $"Echo Portals can't add the portal cut safely with SPS 3: {e.GetBaseException().Message}. " +
                    "It works with VRCFury 1.1437.0 (SPS 2): try that in a copy of your project.", e);
            }
        }
        var src = System.IO.File.ReadAllText(srcPath);
        // the material swap step (90) upgrades every older cut copy it finds; one that arrives here came from a later tool
        if (PortalPoiyomi.LegacyCut(m))
            throw new Exception($"material '{m.name}' is still cut by Poiyomi's Dissolve (made by Echo Portals 0.2.5 or older) and wasn't upgraded. " +
                                "Select the avatar and use Tools > Echo Portals > Upgrade materials, or remove Echo Portals and install it again.");
        if (src.Contains(CutMarker)) return shader;
        // VRCFury's SPS patch rewrote the vertex input: leave it alone (the cut itself only edits the fragment side)
        if (rest && (src.Contains("_SPS_Bake") || shader.name.StartsWith("Hidden/Locked/SPSPatched/", StringComparison.Ordinal)))
        { PortalRestPose.Note($"{m.name}: SPS-patched shader, local-space features follow the portal frame"); rest = false; }
        var have = Patched(m, shader, srcPath, src, rest, out bool restApplied, out string error);
        if (rest && (!have || !restApplied))
        {
            PortalRestPose.Note($"{m.name}: {(have ? "this Poiyomi version has no rest-pose anchors" : "the rest-pose variant didn't compile (" + error + ")")}, local-space features follow the portal frame");
            have = Patched(m, shader, srcPath, src, false, out _, out error);
        }
        return have ? have : throw new Exception(error);
    }

    // VRCFury names the compiled shader by the path and contents of the exact lock it patched, the SPS
    // includes and the patch options. Ask its own cache key function: a name or OriginalShaderGUID alone
    // could give us another material's baked constants, or even the unlocked shader.
    static Shader BeforeSps(Shader binary, Type patcher, bool blends)
    {
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic;
        var hash = patcher.GetMethod("GetPatchHash", flags);
        var sps = patcher.GetMethod("GetPathToSps", flags)?.Invoke(null, null) as string;
        if (hash == null || hash.GetParameters().Length != 6 || string.IsNullOrEmpty(sps))
            throw new Exception("this VRCFury version doesn't expose the SPS 3 shader cache key Echo needs");

        // The lock is usually still loaded. Only fall back to searching Thry's cache if it isn't.
        var loaded = Resources.FindObjectsOfTypeAll<Shader>().Where(s => s.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal)
            && s.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0).Select(s => AssetDatabase.GetAssetPath(s));
        IEnumerable<string> Cached()
        {
            foreach (var p in AssetDatabase.GetAllAssetPaths())
                if (p.Contains("/_LockedShaderCache/") || p.Contains("/OptimizedShaders/")) yield return p;
        }
        foreach (var path in loaded.Concat(Cached()).Distinct())
        {
            if (!path.EndsWith(".shader", StringComparison.OrdinalIgnoreCase) ||
                System.IO.Path.GetFileName(path).StartsWith("EchoPortals ", StringComparison.Ordinal) || !System.IO.File.Exists(path)) continue;
            // each candidate is read once per build, however many plugs and materials ask
            if (!spsKeys.TryGetValue((path, blends), out var key))
            {
                try { key = hash.Invoke(null, new object[] { path, sps, false, blends, null, null }) as string; }
                catch (Exception e) { key = null; spsUnread.Add($"{path}: {e.GetBaseException().Message}"); }   // maybe not ours: go on
                spsKeys[(path, blends)] = key;
            }
            if (binary.name != "Hidden/Locked/SPSPatched/" + key) continue;
            var locked = AssetDatabase.LoadAssetAtPath<Shader>(path);
            if (!locked || !locked.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal)
                || locked.name.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) < 0 || locked.FindPropertyIndex("_SPS_Bake") >= 0)
                throw new Exception($"the matching source isn't an unpatched Poiyomi lock ({path})");
            return locked;
        }
        throw new Exception("the exact pre-SPS locked .shader is missing or changed. Restore the Thry shader cache or rebuild from the original material" +
            (spsUnread.Count > 0 ? $" (couldn't read {string.Join("; ", spsUnread.Distinct().Take(5))})" : ""));
    }
    static readonly Dictionary<(string, bool), string> spsKeys = new Dictionary<(string, bool), string>();
    static readonly List<string> spsUnread = new List<string>();

    // One shader per lock and blendshape variant. The material values, including the bake, stay per material.
    static readonly Dictionary<(Shader, bool), Shader> combined = new Dictionary<(Shader, bool), Shader>();
    static Shader PatchBinarySps(Material m)
    {
        if (!PortalPoiyomi.BinarySps(m) || !m.HasProperty("_SPS_Bake") || !m.GetTexture("_SPS_Bake") || !m.HasProperty("_SPS_BlendshapeCount"))
            throw new Exception("expected a locked Poiyomi SPS 3 shader and its bake texture and blendshape count");
        if (PortalPoiyomi.LegacyCut(m)) throw new Exception("upgrade the old Dissolve cut with Tools > Echo Portals > Upgrade materials first");
        bool blends = m.GetFloat("_SPS_BlendshapeCount") > 0;
        var key = (m.shader, blends);
        if (!combined.TryGetValue(key, out var result) || !result)
        {
            var patch = PortalLegacy.FindSpsPatch(AppDomain.CurrentDomain.GetAssemblies());
            if (patch == null || patch.GetParameters().Length != 3) throw new Exception("VRCFury's SPS 3 patcher (SpsPatcher.Patch) wasn't found");
            var locked = BeforeSps(m.shader, patch.DeclaringType, blends);
            var tmp = new Material(locked) { name = m.name, shaderKeywords = m.shaderKeywords };
            try
            {
                tmp.shader = PatchedShader(tmp, false);
                patch.Invoke(null, new object[] { tmp, false, blends });
                if (!CombinedSps(tmp)) throw new Exception("VRCFury's patch didn't leave both the portal and SPS 3 properties on the shader");
                result = tmp.shader;
            }
            finally { UnityEngine.Object.DestroyImmediate(tmp); }
            Debug.Log($"[Portal] SPS 3: cut {AssetDatabase.GetAssetPath(locked)} before VRCFury's vertex patch -> {result.name}");
        }
        for (int i = 0; i < m.shader.GetPropertyCount(); i++)
        {
            var name = m.shader.GetPropertyName(i);
            if (!name.StartsWith("_SPS_", StringComparison.Ordinal)) continue;
            int j = result.FindPropertyIndex(name);
            if (j < 0 || result.GetPropertyType(j) != m.shader.GetPropertyType(i))
                throw new Exception($"SPS property {name} is missing or changed type");
        }
        if (!Compiles(result, m)) throw new Exception("the portal + SPS shader didn't compile: " + FirstError(result));
        return combined[key] = result;
    }

    internal static bool CombinedSps(Material m) => m && PortalPoiyomi.BinarySpsShader(m.shader)
        && m.HasProperty(CopyProp) && m.HasProperty(HideProp) && m.HasProperty(ScaleProp) && m.HasProperty(SizeProp)
        && m.HasProperty("_SPS_Bake") && m.HasProperty("_SPS_Enabled") && m.HasProperty("_SPS_ObjectEnabled")
        && m.HasProperty("_SPS_BakedLength") && m.HasProperty("_SPS_BakedRadius");

    // null (and error) if the patched shader doesn't compile
    static Shader Patched(Material m, Shader shader, string srcPath, string src, bool rest, out bool restApplied, out string error)
    {
        error = null;
        // the key is the generated text itself, so any change to the patch (constants, glow, rest edits) is a new file;
        // the text is made once per source text in a session (every build asks again for each material)
        var memoKey = $"{rest}|{Hash(src)}";
        if (!patchMemo.TryGetValue(memoKey, out var made))
        {
            string t; int n; bool r;
            try { t = PatchSource(src, rest, out n, out r); }
            catch (Exception e) { throw new Exception($"{e.Message}. Material '{m.name}', shader <{shader.name}>. Try another Poiyomi shader type on that material (for example Poiyomi Toon) and report this.", e); }
            patchMemo[memoKey] = made = (t, n, r, Hash($"{CutVersion}|{t}"));
        }
        var (text, sites, key) = (made.text, made.sites, made.key);
        restApplied = made.rest;
        if (patchedShaders.TryGetValue(key, out var cached) && cached) return cached;
        if (failedKeys.TryGetValue(key, out error)) return null;
        var name = "Hidden/Locked/PortalPatched/" + key;
        var outPath = System.IO.Path.GetDirectoryName(srcPath).Replace('\\', '/') + "/EchoPortals " + key + ".shader";
        var have = AssetDatabase.LoadAssetAtPath<Shader>(outPath);
        bool written = false;
        if (!have || ShaderUtil.ShaderHasError(have))
        {
            text = Regex.Replace(text, @"^(\s*Shader\s+)""[^""]*""", $"$1\"{name}\"", RegexOptions.None, TimeSpan.FromSeconds(5));
            System.IO.File.WriteAllText(outPath, text);
            AssetDatabase.ImportAsset(outPath, ImportAssetOptions.ForceSynchronousImport);
            have = AssetDatabase.LoadAssetAtPath<Shader>(outPath);
            if (!have) { failedKeys[key] = error = $"patched shader didn't import: {outPath}"; return null; }
            written = true;
        }
        // a file from an earlier session is compiled too before it is used: one that failed then never ships
        if (!Compiles(have, m)) { failedKeys[key] = error = $"patched shader has errors: {outPath} ({sites} fragment programs): {FirstError(have)}"; return null; }
        if (written) Debug.Log($"[Portal] patched {shader.name} -> {name} ({sites} fragment programs{(restApplied ? ", rest pose" : "")})");
        return patchedShaders[key] = have;
    }
    static readonly Dictionary<string, string> failedKeys = new Dictionary<string, string>();
    static readonly Dictionary<string, (string text, int sites, bool rest, string key)> patchMemo = new Dictionary<string, (string, int, bool, string)>();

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

    internal static string TextKey(string s) => Hash(s);
    static string Hash(string s)
    {
        using (var md5 = System.Security.Cryptography.MD5.Create())
            return string.Concat(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s)).Take(8).Select(b => b.ToString("x2")));
    }

    // build copy of a portal material on the patched shader, saved as an asset (the upload drops non-asset materials)
    // Two generated materials with equal values can still need different files (e.g. the rest-pose variant).
    static readonly Dictionary<string, Material> pathOwner = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);
    internal static void BeginBuild() { pathOwner.Clear(); combined.Clear(); spsKeys.Clear(); spsUnread.Clear(); }
    internal static string MaterialPath(Material m, string suffix)
    {
        PortalPaths.Ensure(PortalPaths.BuildCache);
        var name = string.Concat(m.name.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        // a saved SPS 3 swap variant keeps one file whatever plug it stands for: the original (its bake) belongs to the name too
        var original = PortalSwapBuild.SpsSource(m);
        var stem = $"{PortalPaths.BuildCache}/{name} {PortalBuildClips.Key(m)}{(original != m ? " " + PortalBuildClips.Key(original) : "")}{suffix}";
        var path = stem + ".mat";
        for (int n = 2; pathOwner.TryGetValue(path, out var owner) && owner != m; n++) path = $"{stem} {n}.mat";
        pathOwner[path] = m;
        return path;
    }

    // swap every portal material on the avatar (renderers + material-swap animations) for its patched build copy
    // the Poiyomi clip must stay the lilToon one (both are generated from the same constants): checked once per session
    static bool parityChecked;
    static void AssertClipParity()
    {
        if (parityChecked) return;
        var block = AssetDatabase.FindAssets("lilCustomShaderInsert").Select(AssetDatabase.GUIDToAssetPath)
            .FirstOrDefault(p => p.EndsWith(".lilblock", StringComparison.Ordinal) && (p.Contains("/EchoPortals/") || p.Contains("com.nexrush.echo-portals")));
        if (block != null && !ClipParity(System.IO.File.ReadAllText(block), out var detail))
            throw new Exception($"Echo Portals' Poiyomi and lilToon cuts differ ({block}: {detail}). Reimport or update Echo Portals.");
        parityChecked = true;
    }

    public static string Apply(GameObject avatar)
    {
        AssertClipParity();
        var scale = PortalSize.RootScale(avatar.transform, warn: true);
        // Two avatars in play mode can share a source material but have different resting scales.
        var suffix = scale == 1f ? "" : " x" + scale.ToString("R", CultureInfo.InvariantCulture);
        var buildCopies = new Dictionary<Material, Material>();
        Material BuildCopy(Material m)
        {
            var backend = PortalShaders.Cut(m);
            if (backend == null) return m;
            if (buildCopies.TryGetValue(m, out var c)) return c;
            c = backend.PatchAtBuild(m, MaterialPath(m, suffix));
            if (!c.HasProperty(ScaleProp))
                throw new Exception($"'{m.name}' uses an outdated portal cut. Reimport Echo Portals' shaders and build again.");
            c.SetFloat(ScaleProp, scale);
            EditorUtility.SetDirty(c);
            return buildCopies[m] = c;
        }
        int slots = 0, keys = 0;
        var whole = new HashSet<Renderer>(PortalBuilder.WholeParts(avatar, avatar.transform.Find(PortalBuilder.RigName)));
        foreach (var r in avatar.GetComponentsInChildren<Renderer>(true))
        {
            if (whole.Contains(r)) continue;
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
                    if (PortalShaders.Cut(m) == null)
                        throw new Exception($"uncut lilToon material '{m.name}' on {path}, slot {i}, resting: " +
                            (PortalSwapBuild.Why(m) ?? "the portal cut is missing after material conversion. Check the build steps and reimport Echo Portals' Shaders/lilToon folder (in Assets/EchoPortals or Packages/com.nexrush.echo-portals)."));
                }
            }
            var retired = PortalBuilder.RetiredPaths(root);
            retired.UnionWith(whole.Select(s => AnimationUtility.CalculateTransformPath(s.transform, root)));
            var uncut = new HashSet<string>();
            foreach (var clip in PortalBuildClips.Clips(d))
                foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal)))
                {
                    if (retired.Contains(b.path) && !bodies.Contains(b.path)) continue;
                    var frames = AnimationUtility.GetObjectReferenceCurve(clip, b);
                    // a menu that swaps an UNCUT material onto a portal body that the swap step (PortalSwapBuild, 90)
                    // couldn't convert = part of the body that never goes through the portal: stop the build instead of shipping it
                    if (bodies.Contains(b.path))
                        foreach (var k in frames)
                        {
                            if (!(k.value is Material um)) continue;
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
            foreach (var c in buildCopies.Values.Where(c => c && c.HasProperty(SizeProp)).Distinct())
            { c.SetFloat(SizeProp, sized ? 0f : PortalSize.DefaultSlider); EditorUtility.SetDirty(c); }
        }
        AssetDatabase.SaveAssets();
        return $"[Portal] shader patch: {slots} renderer slots + {keys} swap keys on {patchedShaders.Count} patched shaders";
    }
}

// After the shader patch: every Poiyomi and lilToon material on a portal body (resting slots and menu swaps) must carry the
// cut, or the build stops (a part that would show uncut on both sides of the portal). Other shaders are left as before.
public static class PortalCutGuard
{
    // a Poiyomi extra Thry can't lock and without point-to-point Dissolve (Fake Shadow, StencilInvis, MasterScanner): left
    // uncut on purpose, as in 0.2.4 (the build log and the check name them)
    public static bool AcceptedExtra(Material m) => m && !PortalPoiyomi.Tagged(m) && !PortalPoiyomi.LegacyCut(m) && PortalShaders.Poiyomi.Recognizes(m)
                                                    && !PortalPoiyomi.Lockable(m) && !PortalPoiyomi.HasP2PDissolve(m);

    public static string Uncut(Material m)
    {
        if (!m) return null;
        if (PortalPoiyomi.BinarySpsShader(m.shader) && !PortalPoiyomi.BinarySps(m) && !PortalLilToon.SpsPatched(m))
            return $"'{m.name}' <{m.shader.name}>: can't identify the locked SPS 3 shader on a portal body. Restore OriginalShader or OriginalShaderGUID";
        bool tagged = PortalPoiyomi.Tagged(m);
        if (tagged || PortalShaders.Poiyomi.Recognizes(m) || PortalPoiyomi.LegacyCut(m))
        {
            if (AcceptedExtra(m)) return null;
            if (PortalPoiyomi.CantLock(m) is string cant) return cant;
            var sh = m.shader;
            if (tagged && PortalShaderPatch.CombinedSps(m) && m.GetTexture("_SPS_Bake")) return null;
            if (sh && sh.name.StartsWith("Hidden/Locked/PortalPatched/", StringComparison.Ordinal) && m.HasProperty(PortalShaderPatch.CopyProp) && m.HasProperty(PortalShaderPatch.ScaleProp)) return null;
            return $"'{m.name}' <{(sh ? sh.name : "no shader")}> isn't on Echo's patched Poiyomi shader" +
                   (sh && sh.name.Contains("SPSPatched/") && !sh.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal)
                       ? " (an SPS patch on an unlocked shader, e.g. by an optimizer's lockdown: Echo can only cut Thry-locked Poiyomi)" : "");
        }
        if (PortalShaders.LilToon.Recognizes(m) && (PortalShaders.Cut(m) == null || !m.HasProperty(PortalShaderPatch.ScaleProp))) return $"'{m.name}' <{m.shader.name}> has no lilToon portal cut";
        return null;
    }

    // the extras accepted uncut, by slot ("" if none); throws if any part is left uncut otherwise
    public static string Check(GameObject avatar)
    {
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return "";
        var bad = new List<string>();
        var extras = new List<string>();
        var bodies = new HashSet<string>();
        foreach (var s in avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true))
        {
            if (!s.rootBone || (s.rootBone.name != "FrameA" && s.rootBone.name != "FrameB") || !s.rootBone.IsChildOf(rig)) continue;
            var path = AnimationUtility.CalculateTransformPath(s.transform, root);
            bodies.Add(path);
            var mats = s.sharedMaterials;
            for (int i = 0; i < mats.Length; i++)
            {
                if (Uncut(mats[i]) is string w) bad.Add($"{path} slot {i}: {w}");
                else if (AcceptedExtra(mats[i])) extras.Add($"{path} slot {i} '{mats[i].name}' <{mats[i].shader.name}>");
            }
        }
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        if (d)
            foreach (var clip in PortalBuildClips.Clips(d))
                foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => bodies.Contains(b.path) && b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal)))
                    foreach (var k in AnimationUtility.GetObjectReferenceCurve(clip, b))
                        if (k.value is Material m && Uncut(m) is string w) bad.Add($"{b.path} {b.propertyName.Replace("m_Materials.Array.data", "slot ")} in clip '{clip.name}': {w}");
        if (bad.Count > 0)
            throw new Exception($"{bad.Distinct().Count()} portal part material(s) reached the end of the build without the portal cut. " +
                "Another tool may have replaced them after Echo's shader step. " + string.Join("; ", bad.Distinct().Take(6)) + (bad.Distinct().Count() > 6 ? " (+more)" : ""));
        return string.Join("; ", extras.Distinct());
    }
}

public sealed class PortalCutGuardBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99860;   // right after the shader patch (99850)

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        try
        {
            var extras = PortalCutGuard.Check(avatar);
            Debug.Log("[Portal] cut guard: every cuttable Poiyomi and lilToon portal part is cut" + (extras.Length > 0 ? $"; extras left uncut (as in 0.2.4): {extras}" : ""));
            return true;
        }
        catch (Exception e) { PortalLog.Failed("cut guard", e); return false; }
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

// Rest pose for Poiyomi's local-space features (PortalShaderPatch.RestProgram). Before install a body's local space was
// its own root bone (usually the hips); on a portal body it is the portal frame, so local UVs, a local dissolve or an
// emission scroll in local space would slide over the body. After every other tool ran (optimizers included, so nothing
// strips the channel), each portal body that wears a Poiyomi cut gets its edit-pose position, in its ORIGINAL root bone's
// space, as mesh UV4, on the wearer and every copy of it. Materials whose every body is baked get the rest-pose variant.
// Limits: the rest pose is fixed (blendshapes and vertex offsets aren't followed); a mesh that already uses UV4 is left out.
public static class PortalRestPose
{
    public const string Folder = PortalPaths.BuildCache + "/Meshes";
    static readonly HashSet<Material> restOk = new HashSet<Material>();
    static readonly List<string> notes = new List<string>();
    static GameObject owner;

    public static bool Wants(Material m) => m && restOk.Contains(m);
    internal static void Note(string s) { if (!notes.Contains(s)) notes.Add(s); }
    // what the last build of this avatar left in frame space (for the check)
    public static IReadOnlyList<string> NotesFor(GameObject avatar) => owner && owner == avatar ? notes : (IReadOnlyList<string>)Array.Empty<string>();

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) || ch == '/' ? '_' : ch));

    // rest positions of a skin's vertices in space's position and rotation (a skinned mesh's local space has no scale)
    public static List<Vector3> RestPositions(SkinnedMeshRenderer skin, Transform space)
    {
        var tmp = new Mesh();
        try
        {
            skin.BakeMesh(tmp, true);
            var toWorld = skin.transform.localToWorldMatrix;
            var toSpace = Matrix4x4.TRS(space.position, space.rotation, Vector3.one).inverse * toWorld;
            return tmp.vertices.Select(v => toSpace.MultiplyPoint3x4(v)).ToList();
        }
        finally { UnityEngine.Object.DestroyImmediate(tmp); }
    }

    // bodies the rest pose had to skip although a material on them reads local space (logged as a warning)
    static readonly List<string> warnings = new List<string>();
    public static IReadOnlyList<string> Warnings => warnings;
    static void Warn(string s) { if (!warnings.Contains(s)) warnings.Add(s); Note(s); }

    // does this material's locked shader use local space beyond setting it? (only then a body needs the rest pose)
    static readonly Dictionary<string, bool> readsByShader = new Dictionary<string, bool>();   // this build, by file
    static readonly Dictionary<string, bool> readsByText = new Dictionary<string, bool>();     // the session, by file text
    static bool ReadsLocal(Material m)
    {
        var src = PortalPoiyomi.LockedSource(m);
        if (src.shader.name.Contains("SPSPatched/")) return false;   // SPS keeps frame space (PortalShaderPatch.PatchedShader)
        var path = AssetDatabase.GetAssetPath(src.shader);
        if (string.IsNullOrEmpty(path) || path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)) return false;
        if (readsByShader.TryGetValue(path, out var reads)) return reads;
        var text = System.IO.File.ReadAllText(path);
        var key = PortalShaderPatch.TextKey(text);
        // only a shader that can take the rest pose is worth a mesh copy (not tessellated, not Lil Fur)
        if (!readsByText.TryGetValue(key, out reads)) readsByText[key] = reads = PortalShaderPatch.ReadsLocal(text) && PortalShaderPatch.RestPossible(text);
        return readsByShader[path] = reads;
    }

    // a mesh file name of this build: never one this build already wrote, nor one a renderer outside this body still
    // shows (two wearers on one path, or two avatars of one name in a play session); the file is replaced, not
    // overwritten, because a mesh asset loaded in the editor keeps drawing its old vertex data when overwritten in place
    static readonly HashSet<string> written = new HashSet<string>();
    // rest meshes of these bodies that earlier builds left (a second file was needed while a play-mode copy still showed
    // the first): delete those no renderer shows any more, keep this build's and the first file of each body
    static int Clean(IEnumerable<string> stems)
    {
        int n = 0;
        var dir = System.IO.Path.GetFullPath(Folder);
        if (!System.IO.Directory.Exists(dir)) return 0;
        var shown = new HashSet<Mesh>(Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>().Where(r => !EditorUtility.IsPersistent(r) && r.sharedMesh).Select(r => r.sharedMesh));
        foreach (var stem in stems)
            foreach (var f in System.IO.Directory.GetFiles(dir, stem + " *.asset"))
            {
                var m = Regex.Match(System.IO.Path.GetFileName(f), "^" + Regex.Escape(stem) + @" (\d+)\.asset$");
                if (!m.Success || m.Groups[1].Value == "0") continue;
                var file = $"{Folder}/{System.IO.Path.GetFileName(f)}";
                if (written.Contains(file)) continue;
                var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(file);
                if (mesh && shown.Contains(mesh)) continue;
                if (AssetDatabase.DeleteAsset(file)) n++;
            }
        return n;
    }

    static string FreeFile(string stem, ICollection<SkinnedMeshRenderer> mine)
    {
        for (int i = 0; ; i++)
        {
            var file = $"{Folder}/{stem} {i}.asset";
            if (written.Contains(file)) continue;
            var old = AssetDatabase.LoadAssetAtPath<Mesh>(file);
            if (old && Resources.FindObjectsOfTypeAll<SkinnedMeshRenderer>().Any(r => r.sharedMesh == old && !EditorUtility.IsPersistent(r) && !mine.Contains(r))) continue;
            return file;
        }
    }

    public static string Apply(GameObject avatar)
    {
        owner = avatar; restOk.Clear(); notes.Clear(); warnings.Clear(); written.Clear(); readsByShader.Clear();
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return "no rig";
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);
        bool Poi(Material m) => m && PortalShaders.Cut(m) == PortalShaders.Poiyomi;
        var bodies = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => s.rootBone && (s.rootBone.name == "FrameA" || s.rootBone.name == "FrameB") && s.rootBone.IsChildOf(rig)).ToList();
        var wearers = bodies.Where(s => !s.transform.IsChildOf(rig) && s.rootBone.name == "FrameA").ToList();
        var copiesOf = PortalBuilder.CopiesByWearer(PortalExits.Copies(rig), wearers, root);
        var recorded = PortalLegacy.RecordedRootBones(avatar);
        // every Poiyomi material a body can wear: its slots, and what the menus swap onto it
        var on = new Dictionary<Material, List<Renderer>>();
        var wears = bodies.ToDictionary(r => (Renderer)r, r => new List<Material>());
        void Add(Material m, Renderer r) { if (!Poi(m)) return; if (!on.TryGetValue(m, out var l)) on[m] = l = new List<Renderer>(); l.Add(r); wears[r].Add(m); }
        foreach (var r in bodies) foreach (var m in r.sharedMaterials) Add(m, r);
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        if (d)
            foreach (var clip in PortalBuildClips.Clips(d))
                foreach (var b in AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => b.propertyName.StartsWith("m_Materials", StringComparison.Ordinal)))
                {
                    var t = root.Find(b.path); var r = t ? t.GetComponent<SkinnedMeshRenderer>() : null;
                    if (!r || !wears.ContainsKey(r)) continue;
                    foreach (var k in AnimationUtility.GetObjectReferenceCurve(clip, b)) if (k.value is Material m) Add(m, r);
                }
        bool Reads(Material m) { try { return ReadsLocal(m); } catch (Exception e) { Note($"{m.name}: {e.Message}"); return false; } }
        var readers = new HashSet<Material>(on.Keys.Where(Reads));
        var baked = new HashSet<Renderer>();
        int meshes = 0; long bytes = 0, sourceBytes = 0;
        var files = new List<string>();
        var stems = new HashSet<string>();
        foreach (var w in wearers)
        {
            var all = new List<SkinnedMeshRenderer> { w };
            if (copiesOf.TryGetValue(w, out var cs)) all.AddRange(cs);
            // only bodies whose materials use local space get a mesh copy
            if (!all.Any(r => wears.TryGetValue(r, out var ms) && ms.Any(readers.Contains)) || !w.sharedMesh) continue;
            var path = P(w.transform);
            var mesh = w.sharedMesh;
            if (mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord4)) { Note($"{path}: its mesh already uses UV4"); continue; }
            if (Application.isPlaying && !mesh.isReadable) { Note($"{path}: mesh without Read/Write (play mode only; uploads bake it)"); continue; }
            List<Vector3> rest;
            if (PortalRigid.Wearer(w)) rest = mesh.vertices.ToList();   // already in the original renderer's local space
            else
            {
                if (!recorded.TryGetValue(path, out var rb)) { Warn($"{path}: the install record has no original root bone for it (renamed avatar?)"); continue; }
                var space = root.Find(rb);
                if (!space) { Warn($"{path}: its original root bone {rb} is gone (an optimizer merged or removed it?)"); continue; }
                rest = RestPositions(w, space);
            }
            var made = new Dictionary<Mesh, Mesh>();
            foreach (var r in all.Where(r => r.sharedMesh))
            {
                var m = r.sharedMesh;
                if (m.vertexCount != rest.Count || m.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.TexCoord4)) { Note($"{P(r.transform)}: its mesh differs from its wearer's"); continue; }
                if (!made.TryGetValue(m, out var b))
                {
                    b = UnityEngine.Object.Instantiate(m); b.name = m.name;
                    b.SetUVs(4, rest);
                    PortalPaths.Ensure(Folder);
                    var stem = $"{Safe(avatar.name.Replace("(Clone)", "").Trim())} {Safe(path)}";
                    stems.Add(stem);
                    var file = FreeFile(stem, all);
                    if (AssetDatabase.LoadAssetAtPath<Mesh>(file)) AssetDatabase.DeleteAsset(file);
                    AssetDatabase.CreateAsset(b, file);
                    written.Add(file); files.Add(file);
                    // keep the source's Read/Write setting (uploads only: play-mode steps after this one read the mesh)
                    if (!m.isReadable && !Application.isPlaying)
                        using (var so = new SerializedObject(b)) { var p = so.FindProperty("m_IsReadable"); if (p != null) { p.boolValue = false; so.ApplyModifiedPropertiesWithoutUndo(); } }
                    var srcFile = AssetDatabase.GetAssetPath(m);
                    if (!string.IsNullOrEmpty(srcFile) && System.IO.File.Exists(srcFile)) sourceBytes += new System.IO.FileInfo(srcFile).Length;
                    made[m] = b; meshes++;
                }
                r.sharedMesh = b;
                baked.Add(r);
            }
        }
        // a material gets the rest variant only if it reads local space and every body that can wear it has the channel
        foreach (var kv in on) if (readers.Contains(kv.Key) && kv.Value.All(baked.Contains)) restOk.Add(kv.Key);
        var left = on.Keys.Where(m => readers.Contains(m) && !restOk.Contains(m)).Select(m => m.name).Distinct().ToList();
        if (left.Count > 0) Note($"not every body wearing {string.Join(", ", left.Take(6))}{(left.Count > 6 ? $" (+{left.Count - 6})" : "")} has the rest pose");
        AssetDatabase.SaveAssets();
        int stale = Clean(stems);
        foreach (var f in files) if (System.IO.File.Exists(f)) bytes += new System.IO.FileInfo(f).Length;
        return $"[Portal] rest pose: {baked.Count} portal bodies on {meshes} baked meshes (UV4, {bytes / 1048576.0:F1} MB written; their source files {sourceBytes / 1048576.0:F1} MB), " +
               $"{restOk.Count} Poiyomi materials read it ({readers.Count} of {on.Count} use local space)" + (stale > 0 ? $", {stale} old rest meshes deleted" : "") +
               (notes.Count > 0 ? "; local-space features follow the portal frame for: " + string.Join("; ", notes) : "");
    }
}

public sealed class PortalRestPoseBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99840;   // after VRCFury, NDMF and its optimizers, the mirror (99800); before the shader patch (99850)

    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        PortalPoiyomi.BeginBuild();
        PortalShaderPatch.BeginBuild();
        try
        {
            var line = PortalRestPose.Apply(avatar);
            if (PortalRestPose.Warnings.Count > 0) Debug.LogWarning("[Portal] WARNING rest pose skipped for: " + string.Join("; ", PortalRestPose.Warnings));
            Debug.Log(line);
            return true;
        }
        catch (Exception e)
        {
            // the rest pose is a nicety: never stop a build for it (the cut doesn't use it)
            Debug.LogWarning("[Portal] WARNING rest pose skipped, local-space Poiyomi features follow the portal frame: " + e.Message);
            return true;
        }
    }
}
