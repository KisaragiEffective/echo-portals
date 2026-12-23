using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using Object = UnityEngine.Object;

// The rig remembers a path and the mesh it meant. Only the build clone trades its renderer for a skin.
internal sealed class PortalRigid
{
    const string Settings = "Echo Rigid Parts";
    const string Size = "material." + PortalShaderPatch.SizeProp;
    internal const string Description = "Rigid parts are parts without bones (plain meshes such as a halo, glasses or bangles).";
    internal const string Help = Description + " To send them through the portal: Tools > Echo Portals > Planner, click Show rigid parts (if shown), tick them and click Apply.";
    readonly Transform root, rig, hips, selectors;
    readonly List<Part> parts = new();
    readonly Dictionary<Material, string> tested = new();
    readonly List<string> report = new();
    internal PortalBoneParents.Spaces spaces;
    readonly HashSet<Transform> scaled = new();
    readonly List<Exit> exits = new();
    // Several avatars can be built in one play session. Keep each one's check and nested copy pairs available.
    static readonly ConditionalWeakTable<GameObject, PortalRigid> builds = new();
    static readonly ConditionalWeakTable<SkinnedMeshRenderer, Part> wearers = new();

    sealed class Part
    {
        public string path, reason, copyName;
        public readonly Dictionary<string, Transform> original = new();
        public Renderer source;
        public Transform pivot;
        public Material[] previewMats;
        public Mesh mesh;
        public bool selected, saved;
        public int slots;
        public readonly List<(AnimationClip clip, EditorCurveBinding binding, AnimationCurve curve)> expected = new();
        public readonly List<(AnimationClip clip, EditorCurveBinding binding, float[] times)> swaps = new();
        public SkinnedMeshRenderer wearer;
        public readonly List<SkinnedMeshRenderer> copies = new();
        public readonly List<(Component on, string field)> references = new();
        public readonly Dictionary<string, (Transform source, List<Transform> copies)> gates = new();
    }

    sealed class Exit
    {
        public Transform container, frame;
        public Dictionary<Transform, Transform> bones;
    }

    string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);
    static Mesh MeshOf(Renderer r) => r is SkinnedMeshRenderer s ? s.sharedMesh : r && r.TryGetComponent<MeshFilter>(out var f) ? f.sharedMesh : null;

    // A mesh reference survives scene saves and avatar duplication, including FBX sub-assets with identical names.
    static bool IsSettings(Transform folder) => folder && folder.childCount > 0 && !folder.gameObject.activeSelf
        && folder.name == Settings && folder.parent.Cast<Transform>().Count(t => t.name == Settings) == 1
        && folder.GetComponents<Component>().Length == 1 && folder.Cast<Transform>().All(t =>
            t.childCount == 0 && t.GetComponent<MeshFilter>() && t.GetComponents<Component>().Length == 2
            && t.name.Contains("%2F") && Uri.EscapeDataString(Uri.UnescapeDataString(t.name)) == t.name);

    internal static bool HasSelection(Transform rig) => IsSettings(rig.Find(Settings));

    static IEnumerable<(string path, Mesh mesh)> Saved(Transform rig)
    {
        var folder = rig.Find(Settings);
        if (IsSettings(folder))
            foreach (Transform t in folder)
                yield return (Uri.UnescapeDataString(t.name).TrimStart('/'), t.GetComponent<MeshFilter>().sharedMesh);
    }

    internal static IEnumerable<Renderer> Selected(Transform rig)
    {
        foreach (var (path, mesh) in Saved(rig))
        {
            var t = rig.parent.Find(path);
            if (t && mesh && t.TryGetComponent<Renderer>(out var r) && MeshOf(r) == mesh) yield return r;
        }
    }

    internal void CheckSave()
    {
        if (EditorUtility.IsPersistent(rig)) throw new InvalidOperationException("Select a scene avatar.");
        if (rig.Find(Settings) != selectors || selectors && !IsSettings(selectors))
            throw new InvalidOperationException($"Check the {Settings} folder on this rig before applying.");
        if (selectors && PrefabUtility.GetCorrespondingObjectFromSource(selectors))
            throw new InvalidOperationException($"The prefab owns {Settings}. Edit its selection in Prefab Mode.");
    }

    internal void Save()
    {
        CheckSave();
        if (selectors) Undo.DestroyObjectImmediate(selectors.gameObject);
        if (!parts.Any(p => p.selected)) return;
        var folder = new GameObject(Settings).transform;
        folder.SetParent(rig, false);
        folder.gameObject.SetActive(false);
        foreach (var p in parts.Where(p => p.selected))
        {
            // Accept the original relative paths too. The slash identifies even a single-segment path.
            var mark = new GameObject(Uri.EscapeDataString("/" + p.path));
            mark.transform.SetParent(folder, false);
            mark.AddComponent<MeshFilter>().sharedMesh = p.mesh;
        }
        Undo.RegisterCreatedObjectUndo(folder.gameObject, "Select rigid portal parts");
    }

    PortalRigid(Transform rig, bool planning)
    {
        this.rig = rig;
        selectors = rig.Find(Settings);
        root = rig.parent;
        var anim = root.GetComponent<Animator>();
        hips = anim && anim.isHuman ? anim.GetBoneTransform(HumanBodyBones.Hips) : null;
        var saved = Saved(rig).ToList();
        var installed = planning ? PortalInstaller.PreviewWhole(rig) : new();
        foreach (var r in PortalBuilder.RigidParts(root.gameObject, all: true).Cast<Renderer>()
            .Concat(PortalBuilder.WholeParts(root.gameObject, rig)).Concat(installed.Keys))
        {
            var path = P(r.transform);
            var mesh = MeshOf(r);
            // An Echo Easy clone's parts never go through, not even when an older version let you tick them.
            if (PortalBuilder.EchoPuppet(r.transform, root)) { saved.Remove((path, mesh)); continue; }
            bool selected = saved.Remove((path, mesh));
            if (!planning && !selected) continue;
            var p = new Part { path = path, mesh = mesh, source = r, selected = selected, saved = selected };
            parts.Add(p);
            // Haptic plugs disappear when VRCFury bakes them. Never let a later replacement inherit their selection.
            try
            {
                if (r is SkinnedMeshRenderer skin && installed.TryGetValue(skin, out var original))
                {
                    if (!original.pivot) { p.reason = "reinstall Echo Portals on this avatar first"; continue; }
                    p.pivot = original.pivot;
                    p.previewMats = original.mats;
                }
                p.reason = Geometry(p);
                if (!planning && p.reason == null)
                    for (var t = r.transform; t != root; t = t.parent) p.original.Add(P(t), t);
            }
            catch (Exception e) { p.reason = "couldn't inspect renderer: " + e.Message; }
        }
        foreach (var (path, mesh) in saved)
            parts.Add(new Part { path = path, mesh = mesh, selected = true, saved = true, reason = "missing part or changed mesh (untick and select again)" });
    }

    internal static void Begin(GameObject avatar)
    {
        if (!builds.TryGetValue(avatar, out var old)) return;
        foreach (var p in old.parts) if (p.wearer) wearers.Remove(p.wearer);
        builds.Remove(avatar);
    }

    internal static void Capture(Transform rig) => builds.Add(rig.parent.gameObject, new PortalRigid(rig, false));
    internal static bool Wearer(SkinnedMeshRenderer s) => s && wearers.TryGetValue(s, out _);
    internal static IEnumerable<Transform> GateParents(SkinnedMeshRenderer s) => wearers.TryGetValue(s, out var p) ? p.gates.Values.Select(g => g.source) : null;
    internal static SkinnedMeshRenderer Copy(SkinnedMeshRenderer s, Transform container) =>
        wearers.TryGetValue(s, out var p) ? p.copies.FirstOrDefault(c => c && c.transform.IsChildOf(container)) : null;
    internal static PortalRigid Get(GameObject avatar) => builds.TryGetValue(avatar, out var data) ? data : null;
    internal static bool Active(GameObject avatar) => Get(avatar)?.parts.Any(p => p.wearer) == true;
    internal static int AddedConstraints(GameObject avatar) => Get(avatar)?.spaces?.chosen ?? 0;

    internal static bool Unique(Transform t, Transform root)
    {
        for (; t && t != root; t = t.parent)
            if (!t.parent || string.IsNullOrEmpty(t.name) || t.name.Contains("/") || t.parent.Cast<Transform>().Any(x => x != t && x.name == t.name)) return false;
        return t == root;
    }

    string Geometry(Part p)
    {
        var r = p.source;
        if (!r || !r.transform.IsChildOf(root) || r.transform.IsChildOf(rig)) return "renderer removed or merged by another tool";
        var t = r.transform;
        if (!Unique(t, root) || t.GetComponents<Renderer>().Length != 1) return "ambiguous renderer path (check duplicate names and slashes)";
        var pivot = p.previewMats != null ? p.pivot : r is SkinnedMeshRenderer skin && skin.rootBone ? skin.rootBone : t;
        if (t == root || pivot.IsChildOf(rig) || !Unique(pivot, root) || !ReferenceEquals(p.pivot, null) && p.pivot != pivot) return "missing, ambiguous or changed root bone";
        p.pivot = pivot;
        if (PortalBuilder.IsSpsPlug(t, root) || t.GetComponentsInParent<Transform>(true).Any(x => x.name == "BakedSpsPlug")
            || t.parent.GetComponentsInChildren<Transform>(true).Any(x => x.name == "BakedSpsPlug")) return "SPS toy";
        if (!p.mesh || MeshOf(r) != p.mesh) return "mesh changed or merged by another tool";
        if (!p.mesh.isReadable) return "mesh needs Read/Write enabled";
        if (r.isPartOfStaticBatch || GameObjectUtility.AreStaticEditorFlagsSet(r.gameObject, StaticEditorFlags.BatchingStatic)) return "static batching";
        if (r is SkinnedMeshRenderer s && (!PortalBuilder.Whole(s) || p.mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.BlendWeight)
            || p.mesh.HasVertexAttribute(UnityEngine.Rendering.VertexAttribute.BlendIndices))) return "mesh has skin weights or bone indices";
        if (r is MeshRenderer mr && (mr.additionalVertexStreams || mr.enlightenVertexStream)) return "additional vertex streams";
        foreach (var start in new[] { t, pivot })
        for (var x = start; x; x = x.parent)
        {
            if (x != root && (x.TryGetComponent<Animation>(out _) || x.TryGetComponent<Animator>(out var animator) && animator.runtimeAnimatorController))
                return $"animation outside the avatar controllers on {x.name}";
            if (Mathf.Min(x.localScale.x, Mathf.Min(x.localScale.y, x.localScale.z)) <= 0) return $"negative or zero scale on {x.name}";
            var m = x.localToWorldMatrix;
            Vector3 a = m.GetColumn(0), b = m.GetColumn(1), c = m.GetColumn(2);
            bool Shear(Vector3 u, Vector3 v) => Mathf.Abs(Vector3.Dot(u.normalized, v.normalized)) > 1e-4f;
            if (Shear(a, b) || Shear(a, c) || Shear(b, c)) return $"sheared scale on {x.name}";
            if (x == root) break;
        }
        if (r is SkinnedMeshRenderer) return null;
        foreach (var component in r.GetComponents<Component>().Where(c => c))
            foreach (RequireComponent req in component.GetType().GetCustomAttributes(typeof(RequireComponent), true))
                if (new[] { req.m_Type0, req.m_Type1, req.m_Type2 }.Any(type => type != null && type.IsAssignableFrom(typeof(MeshRenderer))))
                    return $"{component.GetType().Name} requires a renderer on this object";
        return null;
    }

    // Check surviving references once. Only plain Renderer fields can safely point at the new component.
    void References(bool planning, Dictionary<Renderer, Part> byRenderer)
    {
        foreach (var c in root.GetComponentsInChildren<Component>(true))
        {
            if (!c || c is Transform || c is MeshFilter || planning && c.GetType().Namespace?.StartsWith("VF.", StringComparison.Ordinal) == true) continue;
            if (c is VRCScaleConstraint sc) scaled.Add(sc.TargetTransform ? sc.TargetTransform : sc.transform);
            using var so = new SerializedObject(c);
            var it = so.GetIterator();
            var seen = new HashSet<long>();
            bool enter = true;
            while (it.Next(enter))
            {
                enter = it.propertyType == SerializedPropertyType.Generic ||
                    it.propertyType == SerializedPropertyType.ManagedReference && seen.Add(it.managedReferenceId);
                if (it.propertyType != SerializedPropertyType.ObjectReference || !(it.objectReferenceValue is MeshRenderer r)
                    || !byRenderer.TryGetValue(r, out var p)) continue;
                if (!it.editable || c is LODGroup || it.type != "PPtr<$Renderer>" && it.type != "PPtr<Renderer>")
                    p.reason = $"can't remap {c.GetType().Name}.{it.propertyPath} on {P(c.transform)}";
                else if (!planning) p.references.Add((c, it.propertyPath));
            }
        }
    }

    // Exercise the same detached cut as the swap pass, without saving anything or unlocking the original.
    string MaterialProblem(Material m)
    {
        if (!m || !m.shader) return "empty material or missing shader";
        if (tested.TryGetValue(m, out var result)) return result;
        var cut = PortalShaders.Cut(m);
        var backend = cut ?? PortalShaders.Named(m);
        if (m.HasProperty("_SPS_Bake") || PortalLilToon.SpsPatched(m)) return $"{m.name} is an SPS toy material";
        if (backend == null) return $"{m.name} uses unsupported shader {m.shader.name}";
        if (backend == PortalShaders.Poiyomi && PortalPoiyomi.LegacyCut(m)) return $"{m.name} uses a legacy portal cut";
        if (cut?.Inverted(m) == true) return $"{m.name} is already an exit material";
        // Poiyomi 9.3's Grab Pass shaders don't compile once locked with their Grab Pass off, and a chosen part must not stop the build
        if (m.shader.name.Contains("Grab Pass") && m.HasProperty("_EnableGrabpass") && m.GetFloat("_EnableGrabpass") == 0)
            return $"{m.name} uses a Grab Pass shader with Grab Pass switched off. Switch it on, or use Poiyomi Toon or Pro without Grab Pass";
        if (cut != null && m.HasProperty(PortalShaderPatch.SizeProp) && m.GetFloat(PortalShaderPatch.SizeProp) != 0) return $"{m.name} has a different resting Size";
        if (cut != null && !PortalPoiyomi.Locked(m)) return null;
        Material tmp = null;
        try
        {
            tmp = backend.NewBuildCopy(m);
            if (cut == null && (!PortalShaders.TryEnableCut(backend, tmp, new CutContext(CutStage.BuildSwap, m)) || !backend.IsCut(tmp)))
                result = $"{m.name} can't take the portal cut";
        }
        catch (Exception e) { result = $"{m.name}: {e.Message}"; }
        finally { if (tmp) Object.DestroyImmediate(tmp); }
        return tested[m] = result;
    }

    sealed class Motion
    {
        public AnimationClip clip;
        public EditorCurveBinding[] floats, objects;
        public AnimationCurve size;
        public string blocked;
    }

    readonly List<Motion> motions = new();
    static bool Scale(EditorCurveBinding b) => b.type == typeof(Transform) && b.propertyName.StartsWith("m_LocalScale", StringComparison.Ordinal);
    static bool Toggle(EditorCurveBinding b) => b.type == typeof(GameObject) && b.propertyName == "m_IsActive";
    static bool RendererCurve(EditorCurveBinding b) => b.type == typeof(MeshRenderer) || b.type == typeof(Renderer);
    static bool MaterialCurve(EditorCurveBinding b) => b.propertyName.StartsWith("material.", StringComparison.Ordinal);
    static bool Same(AnimationCurve a, AnimationCurve b) => a != null && b != null && a.keys.SequenceEqual(b.keys);

    string Inspect(VRCAvatarDescriptor d, bool planning)
    {
        var blue = rig.Find("PortalA");
        var frame = blue ? PortalBuilder.Frame(blue) : null;
        var installed = new HashSet<string>(root.GetComponentsInChildren<SkinnedMeshRenderer>(true)
            .Where(s => frame && s.rootBone == frame && !s.transform.IsChildOf(rig)).Select(s => P(s.transform)));
        if (!planning && installed.Count == 0)
            installed.UnionWith(parts.Where(p => p.reason == null && p.source is SkinnedMeshRenderer s && PortalRootBones.RecordedWhole(root, s))
                .Select(p => p.path));
        if (!frame || frame.name != "FrameA" || !Unique(frame, root) || installed.Count == 0) return "missing or ambiguous installed FrameA body";
        if (!hips) return "no humanoid hips";
        foreach (var e in PortalExits.All(rig))
        {
            var container = e.Find("Copy");
            var f = PortalBuilder.Frame(e);
            var flip = e.Find("Flip");
            var h = flip ? flip.Find(hips.name) : null;
            if (!container || !Unique(container, root) || !f || f.name != "FrameB" || !h || !Unique(h, root))
                return $"missing or ambiguous copy, frame or hips at {e.name}";
            exits.Add(new Exit { container = container, frame = f, bones = PortalBoneParents.Copies(root, rig, hips, h) });
        }
        if (exits.Count == 0) return "no orange exit";
        var byRenderer = parts.Where(p => p.reason == null).ToDictionary(p => p.source);
        References(planning, byRenderer);
        var blocked = planning ? null : PortalBuildClips.RigidBlocks(d);
        foreach (var clip in PortalBuildClips.Clips(d))
        {
            var m = new Motion { clip = clip, floats = AnimationUtility.GetCurveBindings(clip), objects = AnimationUtility.GetObjectReferenceCurveBindings(clip) };
            motions.Add(m);
            foreach (var b in m.objects)
                foreach (var k in AnimationUtility.GetObjectReferenceCurve(clip, b))
                    if (k.value is MeshRenderer r && byRenderer.TryGetValue(r, out var part))
                        part.reason = $"{clip.name} uses this renderer as an object key on {b.path}";
            blocked?.TryGetValue(clip, out m.blocked);
            foreach (var b in m.floats.Where(Scale)) if (b.path.Length > 0) scaled.Add(root.Find(b.path));
            foreach (var b in m.floats.Where(b => b.propertyName == Size && installed.Contains(b.path)))
            {
                var curve = AnimationUtility.GetEditorCurve(clip, b);
                if (m.size != null && !Same(m.size, curve)) return $"conflicting Size curves in {clip.name}";
                m.size = curve;
            }
        }
        // The exit skeleton starts at the hips. Anything above it has no local scale follower.
        for (var t = hips; t != root; t = t.parent)
            if (scaled.Contains(t) || t.GetComponent<UnityEngine.Animations.ScaleConstraint>()) return $"can't follow animated scale on {P(t)} at or above the hips";
        if (!planning && !motions.Any(m => m.size != null)) return "no built Size curve on an installed body";
        return null;
    }

    string Problem(Part p, Func<Material, Material> upgrade)
    {
        var mats = p.previewMats ?? p.source.sharedMaterials;
        if (mats.Length == 0) return "no material slots";
        for (int i = 0; i < mats.Length; i++)
            if (MaterialProblem(mats[i]) is string why) return $"slot {i}: {why}";
        var chain = new Dictionary<string, Transform> { [p.path] = p.source.transform };
        for (var t = p.source.transform.parent; t != root; t = t.parent)
        {
            var path = P(t);
            chain.Add(path, t);
            if (!t.gameObject.activeSelf) p.gates[path] = (t, new());
        }
        foreach (var m in motions)
        {
            bool touched = m.size != null;
            var props = new HashSet<string>();
            foreach (var b in m.floats.Concat(m.objects))
            {
                chain.TryGetValue(b.path, out var source);
                if (p.original.TryGetValue(b.path, out var old) && (Toggle(b) || Scale(b) || (RendererCurve(b) || b.type == typeof(SkinnedMeshRenderer)) && old == p.source.transform)
                    && (!old || source != old))
                    return $"{m.clip.name}: {b.propertyName} still targets the old path {b.path}";
                if (!source && Scale(b) && b.path.Length > 0 && root.Find(b.path) is Transform x && p.pivot.IsChildOf(x)) source = x;
                if (!source) continue;
                if (Scale(b) && AnimationUtility.GetEditorCurve(m.clip, b).keys.Any(k => k.value <= 0))
                    return $"{m.clip.name}: negative or zero scale on {b.path}";
                if (Toggle(b))
                {
                    touched = true;
                    if (b.path != p.path && !p.gates.ContainsKey(b.path)) p.gates[b.path] = (source, new());
                }
                if (b.path != p.path) continue;
                string Bad(string why) => $"{m.clip.name}: {b.propertyName} ({why})";
                bool skinCurve = b.type == typeof(SkinnedMeshRenderer) && p.source is SkinnedMeshRenderer;
                if (b.type == typeof(MeshFilter) || b.type.IsSubclassOf(typeof(Renderer)) && !b.type.IsInstanceOfType(p.source)) return Bad("mesh animation or conflicting renderer binding");
                if (!RendererCurve(b) && !skinCurve) continue;
                if (!props.Add(b.propertyName)) return Bad("conflicting bindings");
                touched = true;
                if (!b.isPPtrCurve)
                {
                    // also shapes this mesh doesn't have: clips often keep old names, and they do nothing on you or the copy
                    if (skinCurve && b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal)) continue;
                    if (skinCurve && b.propertyName == Size && Same(m.size, AnimationUtility.GetEditorCurve(m.clip, b))) continue;
                    if (b.propertyName != "m_Enabled" && (!MaterialCurve(b) || PortalShaders.Poiyomi.OwnsCurve(b.propertyName)))
                        return Bad("unsupported renderer property");
                    continue;
                }
                var match = PortalSwapBuild.SlotRx.Match(b.propertyName);
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int slot) || slot >= mats.Length)
                    return Bad("only material swaps on existing slots are supported");
                foreach (var k in AnimationUtility.GetObjectReferenceCurve(m.clip, b))
                    if (MaterialProblem(upgrade == null ? k.value as Material : upgrade(k.value as Material)) is string why) return Bad(why);
            }
            if (touched && m.blocked != null) return $"{m.clip.name}: {m.blocked}";
        }
        return null;
    }

    void Preflight(bool planning, Func<Material, Material> upgrade = null)
    {
        string common;
        try { common = Inspect(root.GetComponent<VRCAvatarDescriptor>(), planning); }
        catch (Exception e) { common = "couldn't check references or clips: " + e.Message; }
        foreach (var p in parts.Where(p => p.reason == null))
        {
            try { p.reason = common ?? Problem(p, upgrade); }
            catch (Exception e) { p.reason = e.Message; }
        }
    }

    internal static PortalRigid Preview(Transform rig, PortalRigid previous)
    {
        var plan = new PortalRigid(rig, true);
        if (previous?.rig == rig)
            foreach (var old in previous.parts.Where(p => p.selected != p.saved))
                foreach (var p in plan.parts.Where(p => p.path == old.path && p.mesh == old.mesh)) p.selected = old.selected;
        if (plan.parts.Any(p => p.reason == null)) plan.Preflight(true);
        return plan;
    }

    internal bool Changed => parts.Any(p => p.selected != p.saved);

    internal void Draw(PortalPlanner.Cost cost, int count, bool clone, bool full)
    {
        if (parts.Count == 0) { EditorGUILayout.LabelField("No rigid parts found."); return; }
        EditorGUILayout.Space(6);
        EditorGUILayout.LabelField("Rigid parts", EditorStyles.boldLabel);
        EditorGUILayout.LabelField("Off by default. Tick the parts to send through the portal, then click Apply. Echo checks the final meshes and swaps again at build time.", EditorStyles.wordWrappedMiniLabel);
        EditorGUILayout.LabelField("Automatic repairs come first. Parts that exceed the constraint limit stay whole.", EditorStyles.wordWrappedMiniLabel);
        int Extra(Transform t) => !exits[0].bones.TryGetValue(t, out var copy) ? 2
            : copy.GetComponent<VRCScaleConstraint>() ? 0
            : scaled.Contains(t) ? (copy.name == t.name ? 0 : 1)
            : t.GetComponent<UnityEngine.Animations.ScaleConstraint>() ? 1 : 0;
        foreach (var p in parts)
        {
            string reason = clone || full ? "requires ordinary exits without clone or full portaling" : p.reason;
            bool skin = p.source is SkinnedMeshRenderer;
            using (new EditorGUI.DisabledScope(reason != null && !p.selected))
                p.selected = EditorGUILayout.ToggleLeft($"{(skin ? "Skin without bones" : "Rigid mesh")} — {p.path}", p.selected);
            if (reason != null)
            {
                EditorGUILayout.LabelField("Skipped: " + reason, EditorStyles.wordWrappedMiniLabel);
                continue;
            }
            bool outside = !p.pivot.IsChildOf(hips);
            int constraints = outside ? count + 1 : 0;
            for (var t = p.pivot; t != (outside ? root : hips); t = t.parent)
            {
                int extra = count * Extra(t);
                constraints += extra;
            }
            int slots = p.source.sharedMaterials.Length * count, tris = PortalPlanner.Tris(p.mesh) * count;
            EditorGUILayout.LabelField($"{(outside ? "Outside hips" : "Under hips")}. +{count + (skin ? 0 : 1)} skinned, +{slots} slots, +{tris:N0} triangles, up to {constraints} constraints before trim.", EditorStyles.wordWrappedMiniLabel);
            if (!p.selected) continue;
            cost.skins += count + (skin ? 0 : 1); cost.slots += slots; cost.tris += tris;
        }
    }

    internal static PortalRigid ForBuild(GameObject avatar)
    {
        var build = Get(avatar);
        if (build != null && (PortalSwapBuildStep.Building != avatar || !PortalGuard.Repairable(avatar)))
            throw new InvalidOperationException("Rigid parts require Echo's build callback on an avatar build copy.");
        return build;
    }

    internal void Prepare(Func<Material, Material> upgrade)
    {
        string mode = PortalExits.Clones(rig).Count > 0 ? "clone installed" : PortalExits.FullParts(rig).Count > 0 ? "full portaling installed" : null;
        foreach (var p in parts)
        {
            try { p.reason = mode ?? p.reason ?? Geometry(p); }
            catch (Exception e) { p.reason = "couldn't inspect built renderer: " + e.Message; }
            if (p.reason == null) p.path = P(p.source.transform);
        }
        if (parts.Any(p => p.reason == null)) Preflight(false, upgrade);
        var names = new HashSet<string>(exits.SelectMany(e => e.container.Cast<Transform>()).Select(t => t.name));
        foreach (var e in exits)
        {
            string prefix = P(e.container) + "/";
            foreach (var b in motions.SelectMany(m => m.floats.Concat(m.objects)))
                if (b.path.StartsWith(prefix, StringComparison.Ordinal)) names.Add(b.path.Substring(prefix.Length).Split('/')[0]);
        }
        foreach (var p in parts.Where(p => p.reason == null))
        {
            p.copyName = PortalBuilder.NewCopyName(p.source, root, names);
            if (p.copyName != null) continue;
            var stem = PortalBuilder.QualifiedName(p.source.transform, root);
            int n = 1;
            do { p.copyName = $"{stem} {++n}"; } while (!names.Add(p.copyName));
        }
        tested.Clear();
        if (parts.Any(p => p.reason == null)) PortalBuildClips.Isolate(root.gameObject);
        else motions.Clear();
    }

    internal void Convert(VRCAvatarDescriptor d)
    {
        var avatar = d.gameObject;
        if (ForBuild(avatar) != this) throw new InvalidOperationException("Wrong avatar for rigid conversion.");
        // The selectors have served their purpose. Don't ship a second reference to each original mesh.
        if (selectors && selectors.parent == rig && IsSettings(selectors)) Object.DestroyImmediate(selectors.gameObject);
        int count = 0;
        if (parts.Any(p => p.reason == null))
        {
            // Decide before changing a renderer or binding. Include SPS and reserve the late FrameA follow.
            if (PortalBoneParents.Apply(avatar) is string note) Debug.Log(note);
            Debug.Log(PortalSps.Apply(avatar, beforeProbes: true));
            spaces = new PortalBoneParents.Spaces { reserve = PortalBuilder.Frame(rig.Find("PortalA")).GetComponent<VRCParentConstraint>() ? 0 : 1 };
            foreach (var e in exits)
            {
                var h = e.bones[hips];
                spaces.maps[h.parent] = e.bones = PortalBoneParents.Copies(root, rig, hips, h)
                    .Where(k => k.Key.IsChildOf(hips)).ToDictionary(k => k.Key, k => k.Value);
            }
            Debug.Log(PortalBoneTrim.Apply(avatar));
            count = avatar.GetComponentsInChildren<VRC.Dynamics.VRCConstraintBase>(true).Length;
            count += spaces.automatic = PortalBoneParents.Outside(avatar, rig, count, out spaces.skipped, spaces);
        }
        foreach (var p in parts)
        {
            if (p.reason == null) try
            {
                spaces.chosen += PortalBoneParents.Outside(avatar, rig, count + spaces.chosen, out _, spaces, p.pivot);
                Replace(p);
            }
            catch (Exception e) when (p.source && !p.wearer)
            {
                foreach (var exit in exits) if (exit.container.Find(p.copyName) is Transform copy) Object.DestroyImmediate(copy.gameObject);
                p.copies.Clear();
                p.reason = e.Message;
            }
            if (p.reason != null)
            {
                report.Add($"skipped {p.path}: {p.reason}");
                Debug.LogWarning("[Portal] Part without bones " + report.Last());
                continue;
            }
            try
            {
                PortalRootBones.RegisterLate(avatar, p.wearer, p.copies);
                wearers.Add(p.wearer, p);
                report.Add($"converted {p.path} ({p.copies.Count} exits)");
                Debug.Log("[Portal] rigid part " + report.Last());
            }
            catch (Exception e) { throw new InvalidOperationException($"rigid part '{p.path}': {e.Message}", e); }
        }
        if (!parts.Any(p => p.wearer)) return;
        var map = PortalBuildClips.MapFor(avatar);
        foreach (var m in motions)
            if (map.TryGetValue(m.clip, out var upgraded)) m.clip = upgraded;
        foreach (var p in parts.Where(p => p.wearer))
            try { Bind(p, map); }
            catch (Exception e) { throw new InvalidOperationException($"rigid part '{p.path}' animations: {e.Message}", e); }
        PortalBuildClips.Rewire(d, map);
        motions.Clear();
    }

    static void SettingsFrom(Renderer r, SkinnedMeshRenderer s)
    {
        s.enabled = r.enabled;
        s.shadowCastingMode = r.shadowCastingMode;
        s.receiveShadows = r.receiveShadows;
        s.motionVectorGenerationMode = r.motionVectorGenerationMode;
        s.lightProbeUsage = r.lightProbeUsage;
        s.reflectionProbeUsage = r.reflectionProbeUsage;
        s.lightProbeProxyVolumeOverride = r.lightProbeProxyVolumeOverride;
        s.allowOcclusionWhenDynamic = r.allowOcclusionWhenDynamic;
        s.renderingLayerMask = r.renderingLayerMask;
        s.rendererPriority = r.rendererPriority;
        s.sortingLayerID = r.sortingLayerID;
        s.sortingOrder = r.sortingOrder;
        s.forceRenderingOff = r.forceRenderingOff;
        s.rayTracingMode = r.rayTracingMode;
    }

    void Replace(Part p)
    {
        var r = p.source;
        var go = r.gameObject;
        r.SetPropertyBlock(null);   // never uploaded; a tool that samples the avatar's clips during the build leaves one
        var mats = r.sharedMaterials;
        for (int i = 0; i < mats.Length; i++) r.SetPropertyBlock(null, i);
        p.slots = mats.Length;
        if (mats.Any(PortalPoiyomi.SdfFace)) Debug.LogWarning($"[Portal] rigid part {p.path}: SDF face shading will turn with the portal frame.");
        var anchor = r.probeAnchor ? r.probeAnchor : p.pivot;
        var mesh = Object.Instantiate(p.mesh);
        mesh.name = p.mesh.name + " (portal)";
        mesh.bindposes = new[] { Matrix4x4.identity };
        mesh.boneWeights = Enumerable.Repeat(new BoneWeight { weight0 = 1 }, mesh.vertexCount).ToArray();
        foreach (var e in exits)
        {
            // The copied hips follow InA for position and rotation only. Include static armature scale.
            if (p.pivot.IsChildOf(hips)) e.bones[hips].localScale = (root.worldToLocalMatrix * hips.localToWorldMatrix).lossyScale;
            var bone = e.bones[p.pivot];

            var parent = PortalBuilder.ParentGates(e.container, p.copyName, p.gates.Values.Select(g => g.source),
                (source, gate) => p.gates[P(source)].copies.Add(gate));
            var copy = new GameObject(p.copyName) { layer = go.layer };
            copy.transform.SetParent(parent, false);
            copy.SetActive(go.activeSelf);
            var s = copy.AddComponent<SkinnedMeshRenderer>();
            SettingsFrom(r, s);
            s.sharedMesh = mesh; s.bones = new[] { bone };
            PortalBuilder.Setup(s, new Material[mats.Length], e.frame, e.bones.TryGetValue(anchor, out var probe) && probe ? probe : bone);
            p.copies.Add(s);
        }

        // Unity allows only one renderer here. Keep the filter, colliders, transform, children and active state.
        if (r is MeshRenderer) Object.DestroyImmediate(r);
        if (r is MeshRenderer && r) throw new Exception("another component needs the Mesh Renderer");
        var w = p.wearer = r as SkinnedMeshRenderer ?? go.AddComponent<SkinnedMeshRenderer>();
        if (!r) EditorUtility.CopySerialized(p.copies[0], w);
        var weights = r ? Enumerable.Range(0, mesh.blendShapeCount).Select(w.GetBlendShapeWeight).ToArray() : Array.Empty<float>();
        w.sharedMesh = mesh; w.bones = new[] { p.pivot };
        for (int i = 0; i < weights.Length; i++) w.SetBlendShapeWeight(i, weights[i]);
        PortalBuilder.Setup(w, mats, PortalBuilder.Frame(rig.Find("PortalA")), anchor);
        foreach (var (on, field) in p.references)
        {
            using var so = new SerializedObject(on);
            so.FindProperty(field).objectReferenceValue = w;
            so.ApplyModifiedPropertiesWithoutUndo();
            so.Update();
            if (so.FindProperty(field).objectReferenceValue != w) throw new Exception($"couldn't remap {on.name}.{field}");
        }
    }

    static EditorCurveBinding Skin(EditorCurveBinding b)
    {
        b.type = typeof(SkinnedMeshRenderer);
        return b;
    }

    void Bind(Part p, Dictionary<AnimationClip, AnimationClip> map)
    {
        foreach (var m in motions)
        {
            AnimationClip target = null;
            AnimationClip Write() => target ??= PortalBuildClips.Writable(m.clip, map);
            // The slider's zero pose is the material default (PortalLilToon.EnableCut / PortalShaderPatch).
            // Copy every built writer, including the defaults clip when write defaults are off.
            void Put(EditorCurveBinding binding, AnimationCurve curve)
            {
                AnimationUtility.SetEditorCurve(Write(), binding, curve);
                p.expected.Add((target, binding, curve));
            }
            if (m.size != null) Put(EditorCurveBinding.FloatCurve(p.path, typeof(SkinnedMeshRenderer), Size), m.size);
            foreach (var b in m.floats)
            {
                if (Toggle(b) && p.gates.TryGetValue(b.path, out var gates))
                    foreach (var t in gates.copies)
                        Put(EditorCurveBinding.FloatCurve(P(t), b.type, b.propertyName), AnimationUtility.GetEditorCurve(m.clip, b));
                if (b.path != p.path || !RendererCurve(b)) continue;
                var curve = AnimationUtility.GetEditorCurve(m.clip, b);
                AnimationUtility.SetEditorCurve(Write(), b, null);
                Put(Skin(b), curve);
            }
            foreach (var b in m.objects.Where(b => b.path == p.path && RendererCurve(b)))
            {
                var keys = AnimationUtility.GetObjectReferenceCurve(m.clip, b);
                AnimationUtility.SetObjectReferenceCurve(Write(), b, null);
                AnimationUtility.SetObjectReferenceCurve(target, Skin(b), keys);
                p.swaps.Add((target, Skin(b), keys.Select(k => k.time).ToArray()));
            }
        }
    }

    // In a mixed controller Echo can add a resting clip after Mirror. Match the ring there too.
    internal static void Rest(GameObject avatar, AnimationClip rest)
    {
        var build = Get(avatar);
        var ring = rest ? build?.rig.Find("PortalA/Ring") : null;
        if (!ring) return;
        var scale = AnimationUtility.GetEditorCurve(rest, EditorCurveBinding.FloatCurve(build.P(ring), typeof(Transform), "m_LocalScale.x"));
        if (scale == null) return;
        var value = Mathf.InverseLerp(PortalSize.Min, PortalSize.Max, scale.Evaluate(0));
        var curve = AnimationCurve.Constant(0, 1f / 60f, value);
        foreach (var p in build.parts.Where(p => p.wearer))
            foreach (var s in p.copies.Prepend(p.wearer))
            {
                var b = EditorCurveBinding.FloatCurve(build.P(s.transform), typeof(SkinnedMeshRenderer), Size);
                AnimationUtility.SetEditorCurve(rest, b, curve);
                p.expected.Add((rest, b, curve));
            }
    }

    internal static IEnumerable<string> Report(GameObject avatar) => Get(avatar)?.report ?? Enumerable.Empty<string>();

    internal static void Verify(GameObject avatar, bool building = false)
    {
        var data = Get(avatar);
        if (data == null || !data.parts.Any(p => p.copies.Count > 0)) return;
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var clips = PortalBuildClips.Clips(d);
        // Echo Easy's "nobody is swapped" clip has no on/off for the copies: the mirror (FreeCopies) leaves them to their toggles
        var swap = PortalMirror.EchoEasySwap(d);
        var free = swap && swap.defaultState ? swap.defaultState.motion as AnimationClip : null;
        foreach (var p in data.parts.Where(p => p.copies.Count > 0))
            try { data.Check(p, clips, building, free); }
            catch (Exception e) { throw new Exception($"rigid part '{p.path}': {e.Message}", e); }
    }

    void Check(Part p, AnimationClip[] clips, bool building, AnimationClip free)
    {
        void Cut(Material mat, string path, bool inverted)
        {
            var backend = PortalShaders.Cut(mat);
            if (backend == null || backend.Inverted(mat) != inverted || !mat.HasProperty(PortalShaderPatch.SizeProp))
                throw new Exception($"missing or wrong portal cut on {path}");
            if (building && mat.GetFloat(PortalShaderPatch.SizeProp) != 0) throw new Exception($"wrong resting Size on {path}");
        }
        var paths = new HashSet<string>();
        for (int i = -1; i < exits.Count; i++)
        {
            var s = i < 0 ? p.wearer : p.copies[i];
            if (!s || !s.sharedMesh || !s.rootBone || s.rootBone != (i < 0 ? PortalBuilder.Frame(rig.Find("PortalA")) : exits[i].frame)
                || s.bones.Length != 1 || !s.bones[0] || s.bones[0] != (i < 0 ? p.pivot : exits[i].bones[p.pivot]))
                throw new Exception($"missing renderer, frame or bone ({(i < 0 ? "wearer" : $"exit {i + 1}")})");
            var path = P(s.transform);
            if (s.sharedMaterials.Length != p.slots || !paths.Add(path)) throw new Exception($"changed slots or duplicate path at {path}");
            foreach (var m in s.sharedMaterials) Cut(m, path, i >= 0);
        }
        foreach (var (on, field) in p.references)
        {
            if (!on) continue;
            using var so = new SerializedObject(on);
            if (so.FindProperty(field)?.objectReferenceValue != p.wearer) throw new Exception($"lost reference on {on.name}.{field}");
        }
        var reachable = new HashSet<AnimationClip>(clips);
        foreach (var (clip, binding, curve) in p.expected)
            if (!reachable.Contains(clip) || !Same(curve, AnimationUtility.GetEditorCurve(clip, binding)))
                throw new Exception($"lost {binding.propertyName} on {binding.path} in {clip.name}");
        foreach (var (clip, binding, times) in p.swaps)
            foreach (var path in paths)
            {
                var at = binding; at.path = path;
                var keys = AnimationUtility.GetObjectReferenceCurve(clip, at);
                if (!reachable.Contains(clip) || keys == null || !times.SequenceEqual(keys.Select(k => k.time)))
                    throw new Exception($"lost swap keys on {path} in {clip.name}");
            }
        int sized = 0;
        foreach (var clip in clips)
        {
            var floats = AnimationUtility.GetCurveBindings(clip);
            var refs = AnimationUtility.GetObjectReferenceCurveBindings(clip);
            foreach (var b in floats.Concat(refs).Where(b => paths.Contains(b.path)))
            {
                if (RendererCurve(b)) throw new Exception($"stale {b.type.Name} binding in {clip.name}");
                if (b.isPPtrCurve && b.type == typeof(SkinnedMeshRenderer))
                    foreach (var k in AnimationUtility.GetObjectReferenceCurve(clip, b)) Cut(k.value as Material, b.path, b.path != p.path);
                if (b.path != p.path || !(Toggle(b) || b.type == typeof(SkinnedMeshRenderer))) continue;
                // a shape the mesh doesn't have does nothing on you, and the mirror copies no curve for it
                if (b.propertyName.StartsWith("blendShape.", StringComparison.Ordinal) && p.wearer.sharedMesh.GetBlendShapeIndex(b.propertyName.Substring("blendShape.".Length)) < 0) continue;
                if (free && clip == free && b.type == typeof(SkinnedMeshRenderer) && b.propertyName == "m_Enabled") continue;
                if (b.propertyName == Size) sized++;
                foreach (var c in p.copies)
                {
                    var other = b; other.path = P(c.transform);
                    if (b.isPPtrCurve ? !refs.Contains(other) : !Same(AnimationUtility.GetEditorCurve(clip, b), AnimationUtility.GetEditorCurve(clip, other)))
                        throw new Exception($"missing {b.propertyName} on {other.path} in {clip.name}");
                }
            }
            foreach (var b in floats.Where(b => Toggle(b) && p.gates.ContainsKey(b.path)))
                foreach (var t in p.gates[b.path].copies)
                {
                    var other = b; other.path = P(t);
                    if (!Same(AnimationUtility.GetEditorCurve(clip, b), AnimationUtility.GetEditorCurve(clip, other)))
                        throw new Exception($"missing parent toggle for {b.path} in {clip.name}");
                }
        }
        if (sized == 0) throw new Exception("missing Size animation");
    }
}
