using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.SDK3.Avatars.Components;

// Build-time clip edits (mirror curves, patched-material keys) must never touch the user's own clip assets. Clips that
// VRCFury/NDMF generated for this build are edited in place; any other clip gets a build clone in Assets/_PortalPatched/Clips
// and the built controllers are rewired to it (blend trees that are user assets are cloned on the way).
// One clone map per build (mirror and patch share it), so a clip edited by both steps is cloned once.
public static class PortalBuildClips
{
    public const string Folder = "Assets/_PortalPatched/Clips";

    static GameObject mapOwner;
    static string output = Folder;
    static Dictionary<AnimationClip, AnimationClip> buildMap = new Dictionary<AnimationClip, AnimationClip>();

    // A play-mode build can reuse the same avatar object.
    internal static void Begin(GameObject avatar)
    {
        mapOwner = avatar;
        buildMap = new();
        output = Folder;
    }

    public static Dictionary<AnimationClip, AnimationClip> MapFor(GameObject avatar)
    {
        if (mapOwner != avatar) Begin(avatar);
        return buildMap;
    }

    // A late gate must never retarget a clone already written to the shared folder.
    internal static bool IsolateGates(GameObject avatar)
    {
        var map = MapFor(avatar);
        if (output != Folder) return true;
        if (map.Count != 0) return false;
        Isolate(avatar);
        return true;
    }

    internal static void Isolate(GameObject avatar)
    {
        MapFor(avatar);
        if (output != Folder) return;
        // Include hidden and inactive build copies, even when the emulator has stripped the descriptor.
        IEnumerable<T> Live<T>() where T : Component => Resources.FindObjectsOfTypeAll<T>().Where(c => c.gameObject.scene.IsValid());
        var controllers = Live<VRCAvatarDescriptor>().SelectMany(Controllers)
            .Concat(Live<Animator>().Select(a => a.runtimeAnimatorController));
        var busy = new HashSet<string>(controllers.Where(c => c).Distinct().SelectMany(c => c.animationClips)
            .Where(c => c).Distinct().Select(AssetDatabase.GetAssetPath).Where(p => p.StartsWith(Folder + "/", StringComparison.Ordinal))
            .Select(p => p.Substring(0, p.LastIndexOf('/'))));
        int i = 0;
        do { output = $"{Folder}/Rigid {++i}"; } while (busy.Contains(output));
    }

    // A cached clip or tree from a different build is an input, even though Echo generated it.
    static bool Editable(Motion motion)
    {
        if (!Generated(motion)) return false;
        if (output == Folder) return true;
        var path = AssetDatabase.GetAssetPath(motion);
        return !path.StartsWith(Folder + "/", StringComparison.Ordinal) || path.StartsWith(output + "/", StringComparison.Ordinal);
    }

    public static bool Generated(UnityEngine.Object o)
    {
        var p = AssetDatabase.GetAssetPath(o);
        return string.IsNullOrEmpty(p)
            || p.StartsWith("Packages/com.vrcfury.temp", StringComparison.Ordinal)
            || p.StartsWith("Packages/nadena.dev.ndmf/__Generated", StringComparison.Ordinal)
            || p.StartsWith(Folder + "/", StringComparison.Ordinal);
    }

    public static IEnumerable<RuntimeAnimatorController> Controllers(VRCAvatarDescriptor d) =>
        d.baseAnimationLayers.Concat(d.specialAnimationLayers).Select(l => l.animatorController).Where(c => c).Distinct();

    public static AnimationClip[] Clips(VRCAvatarDescriptor d) => Controllers(d).SelectMany(c => c.animationClips).Distinct().ToArray();

    internal static IEnumerable<AnimationClip> LayerClips(AnimatorControllerLayer[] layers, AnimatorControllerLayer layer)
    {
        int i = layer.syncedLayerIndex;
        var sm = i < 0 ? layer.stateMachine : layers[i].stateMachine;
        if (!sm) yield break;
        foreach (var st in AllStates(sm))
        {
            var motion = i < 0 ? null : layer.GetOverrideMotion(st);
            foreach (var clip in PortalBuildBounds.Clips(motion ? motion : st.motion)) yield return clip;
        }
    }

    // clips a build clone can't replace: Rewire leaves these controllers alone and would stop the build
    internal static HashSet<AnimationClip> Unwirable(VRCAvatarDescriptor d) =>
        new HashSet<AnimationClip>(Controllers(d).Where(rc => !Generated(rc) || !(rc is AnimatorController || rc is AnimatorOverrideController))
            .SelectMany(rc => rc.animationClips).Where(c => c && !Editable(c)));

    // Only reject parts that need a new binding in a restricted clip. Never edit a user's mask.
    internal static Dictionary<AnimationClip, string> RigidBlocks(VRCAvatarDescriptor d)
    {
        var blocked = new Dictionary<AnimationClip, string>();
        foreach (var slot in d.baseAnimationLayers.Concat(d.specialAnimationLayers))
        {
            var rc = slot.animatorController;
            if (!rc) continue;
            void Block(string reason) { foreach (var c in rc.animationClips) if (c) blocked[c] = reason; }
            if (!Generated(rc) || !(rc is AnimatorController || rc is AnimatorOverrideController))
                Block($"controller '{rc.name}' can't be rewired safely");
            else if (slot.mask && slot.mask.transformCount > 0) Block($"avatar layer {slot.type} has a transform mask");
            else
            {
                var ctrl = rc;
                while (ctrl is AnimatorOverrideController oc) ctrl = oc.runtimeAnimatorController;
                if (!(ctrl is AnimatorController ac)) { Block($"controller '{rc.name}' has no usable base"); continue; }
                var layers = ac.layers;
                foreach (var layer in layers.Where(l => l.avatarMask && l.avatarMask.transformCount > 0))
                {
                    string reason = $"layer '{layer.name}' has a transform mask that may exclude the portal copies";
                    if (rc != ctrl) { Block(reason); break; }
                    foreach (var clip in LayerClips(layers, layer)) blocked[clip] = reason;
                }
            }
        }
        return blocked;
    }

    // a clip that's safe to edit for this build: the clip itself if generated, else a build clone (recorded in map)
    public static AnimationClip Writable(AnimationClip clip, Dictionary<AnimationClip, AnimationClip> map)
    {
        if (Editable(clip)) return clip;
        if (map.TryGetValue(clip, out var c) && c) return c;
        PortalPaths.Ensure(output);
        c = Reuse(clip, $"{output}/{Safe(clip.name)} {Key(clip)}.anim");
        return map[clip] = c;
    }

    // point every state / synced-layer override / blend tree child / override-controller entry in the built controllers at
    // the clones; throws if an original that has a clone is still reachable afterwards (its edits would be lost)
    public static int Rewire(VRCAvatarDescriptor d, Dictionary<AnimationClip, AnimationClip> map)
    {
        if (map.Count == 0) return 0;
        int n = 0;
        var trees = new Dictionary<BlendTree, BlendTree>();
        Motion M(Motion m)
        {
            if (m is AnimationClip a) { if (map.TryGetValue(a, out var c)) { n++; return c; } return m; }
            if (!(m is BlendTree t)) return m;
            if (trees.TryGetValue(t, out var done)) return done;
            var ch = t.children; bool changed = false;
            for (int i = 0; i < ch.Length; i++) { var x = M(ch[i].motion); if (x != ch[i].motion) { ch[i].motion = x; changed = true; } }
            if (!changed) return trees[t] = t;
            var w = t;
            if (!Editable(t))
            {
                PortalPaths.Ensure(output);
                w = Reuse(t, $"{output}/{Safe(t.name)} {Key(t)}.asset");
            }
            w.children = ch; EditorUtility.SetDirty(w);
            return trees[t] = w;
        }
        foreach (var rc in Controllers(d))
        {
            if (!Generated(rc)) { Debug.LogWarning($"[Portal] controller '{rc.name}' isn't a build copy; left alone"); continue; }
            if (rc is AnimatorOverrideController oc)
            {
                var pairs = new List<KeyValuePair<AnimationClip, AnimationClip>>();
                oc.GetOverrides(pairs);
                bool changed = false;
                for (int i = 0; i < pairs.Count; i++)
                {
                    var cur = pairs[i].Value ? pairs[i].Value : pairs[i].Key;
                    if (cur && map.TryGetValue(cur, out var c)) { pairs[i] = new KeyValuePair<AnimationClip, AnimationClip>(pairs[i].Key, c); changed = true; n++; }
                }
                if (changed) { oc.ApplyOverrides(pairs); EditorUtility.SetDirty(oc); }
                continue;
            }
            if (rc is AnimatorController ac) RewireController(ac, M);
        }
        var left = Clips(d).Where(map.ContainsKey).Select(c => c.name).ToArray();
        if (left.Length > 0) throw new Exception($"build clones not wired in for: {string.Join(", ", left.Take(8))} (the build would keep the uncloned clips)");
        return n;
    }

    // states (nested machines) and synced-layer override motions of one controller
    public static void RewireController(AnimatorController ac, Func<Motion, Motion> M)
    {
        void Walk(AnimatorStateMachine sm)
        {
            foreach (var s in sm.states) { var x = M(s.state.motion); if (x != s.state.motion) { s.state.motion = x; EditorUtility.SetDirty(s.state); } }
            foreach (var s in sm.stateMachines) Walk(s.stateMachine);
        }
        var layers = ac.layers; bool overrides = false;
        foreach (var l in layers) if (l.stateMachine) Walk(l.stateMachine);
        for (int i = 0; i < layers.Length; i++)
        {
            int src = layers[i].syncedLayerIndex;
            if (src < 0 || src >= layers.Length || !layers[src].stateMachine) continue;
            foreach (var st in AllStates(layers[src].stateMachine))
            {
                var om = layers[i].GetOverrideMotion(st);
                if (!om) continue;
                var x = M(om);
                if (x != om) { layers[i].SetOverrideMotion(st, x); overrides = true; }
            }
        }
        if (overrides) { ac.layers = layers; EditorUtility.SetDirty(ac); }
    }

    public static IEnumerable<AnimatorState> AllStates(AnimatorStateMachine sm) =>
        sm.states.Select(s => s.state).Concat(sm.stateMachines.SelectMany(s => AllStates(s.stateMachine)));

    // build outputs get a fixed name per source object and are overwritten in place by the next build (same GUID), so the
    // cache folder doesn't grow with every play / upload
    public static string Key(UnityEngine.Object o)
    {
        // a user asset: its GUID + local id; a build copy (in memory, or VRCFury's per-build temp files, which get new GUIDs
        // every build): its values
        string id = !Generated(o) && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(o, out string guid, out long lid) && !string.IsNullOrEmpty(guid)
            ? guid + ":" + lid : o is Material m ? MaterialId(m) : o.name + ":" + EditorJsonUtility.ToJson(o);
        using (var md5 = System.Security.Cryptography.MD5.Create())
            return string.Concat(md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(id)).Take(4).Select(b => b.ToString("x2")));
    }

    // stable identity of a build-copy material: every SAVED value (not just what the locked shader still lists - Thry drops
    // unused properties, and wearer/copy can differ only there), object references by name, tags; same every build
    static string MaterialId(Material m)
    {
        var sb = new System.Text.StringBuilder(m.name).Append('|').Append(m.shader ? m.shader.name : "").Append('|').Append(m.renderQueue);
        foreach (var k in m.shaderKeywords.OrderBy(k => k)) sb.Append("|k:").Append(k);
        foreach (var n in m.GetPropertyNames(MaterialPropertyType.Float).OrderBy(n => n)) sb.Append('|').Append(n).Append('=').Append(m.GetFloat(n).ToString("R"));
        foreach (var n in m.GetPropertyNames(MaterialPropertyType.Int).OrderBy(n => n)) sb.Append('|').Append(n).Append('=').Append(m.GetInteger(n));
        foreach (var n in m.GetPropertyNames(MaterialPropertyType.Vector).OrderBy(n => n)) sb.Append('|').Append(n).Append('=').Append(m.GetVector(n).ToString("R"));
        // textures by asset GUID where they have one (two textures can share a name), with their tiling and offset
        foreach (var n in m.GetPropertyNames(MaterialPropertyType.Texture).OrderBy(n => n))
        {
            var t = m.GetTexture(n);
            var id = TextureId(t);
            sb.Append('|').Append(n).Append('=').Append(id).Append('@').Append(m.GetTextureScale(n).ToString("R")).Append(m.GetTextureOffset(n).ToString("R"));
        }
        var tags = new SerializedObject(m).FindProperty("stringTagMap");
        if (tags != null)
            for (int i = 0; i < tags.arraySize; i++)
            {
                var e = tags.GetArrayElementAtIndex(i); var k = e.FindPropertyRelative("first").stringValue;
                if (k == "AllLockedGUIDS") continue;   // Thry bookkeeping: grows by one GUID on every lock
                sb.Append("|t:").Append(k).Append('=').Append(e.FindPropertyRelative("second").stringValue);
            }
        return sb.ToString();
    }

    // A user's texture: its GUID. A texture a build tool writes fresh every build (VRCFury's or NDMF's temp folders, a texture
    // compressor) gets a new GUID each time, so the same material got a new cache file on every build: identify it by its
    // contents. If they can't be read, keep the GUID (never let two different textures look the same).
    static string TextureId(Texture t)
    {
        if (!t) return "-";
        bool known = AssetDatabase.TryGetGUIDAndLocalFileIdentifier(t, out string tg, out long tl) && !string.IsNullOrEmpty(tg);
        if (known && !Generated(t)) return tg + ":" + tl;
        var h = t.imageContentsHash;
        // the sampler settings belong to the identity too: two copies with the same pixels but other filtering or wrapping
        // must not share a cache file
        string look = $"#{t.width}x{t.height}#{t.graphicsFormat}#{t.filterMode}{t.anisoLevel}{t.wrapModeU}{t.wrapModeV}{t.wrapModeW}{t.mipMapBias:R}";
        if (t is Texture2D tm) look += "#" + tm.ignoreMipmapLimit;
        if (h.isValid && contents.TryGetValue(t, out var done) && done.Item1 == h) return done.Item2 + look;
        string id = known ? tg + ":" + tl : t.name;
        if (h.isValid) id = $"{t.name}#{h}";
        else if (t is Texture2D t2 && t2.isReadable)
            try
            {
                using (var md5 = System.Security.Cryptography.MD5.Create())
                    id = $"{t.name}#{string.Concat(md5.ComputeHash(t2.GetRawTextureData()).Select(b => b.ToString("x2")))}";
            }
            catch (Exception) { }
        if (h.isValid)   // only a valid hash shows a later pixel edit; without one, read the texture again every time
        {
            if (contents.Count > 4096) contents.Clear();   // drop entries of textures destroyed by earlier builds
            contents[t] = (h, id);
        }
        return id + look;
    }
    // per editor session, only for textures with a valid contents hash; a texture whose hash changes is read again
    static readonly Dictionary<Texture, (Hash128, string)> contents = new Dictionary<Texture, (Hash128, string)>();

    public static T Reuse<T>(T source, string path) where T : UnityEngine.Object
    {
        var existing = AssetDatabase.LoadAssetAtPath<T>(path);
        if (existing)
        {
            var n = existing.name;
            EditorUtility.CopySerialized(source, existing);
            existing.name = n; EditorUtility.SetDirty(existing);
            return existing;
        }
        var c = UnityEngine.Object.Instantiate(source);
        c.name = System.IO.Path.GetFileNameWithoutExtension(path);
        AssetDatabase.CreateAsset(c, path);
        return c;
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
}
