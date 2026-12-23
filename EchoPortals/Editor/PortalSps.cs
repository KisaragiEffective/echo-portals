using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using VRC.Dynamics;
using VRC.SDK3.Avatars.Components;
using VRC.SDK3.Dynamics.Constraint.Components;
using VRC.SDK3.Dynamics.Contact.Components;
using VRC.SDK3.Dynamics.PhysBone.Components;
using VRC.SDKBase.Editor.BuildPipeline;

// SPS through the portal (after VRCFury has baked the avatar's SPS: BakedSpsSocket / BakedSpsPlug = SPS markers, lights,
// contacts). The copy out of B is a whole body that is only partly shown, so it gets its own SPS pieces, the way Echo's
// clones do, and each piece "goes through" as a whole:
// - every socket, and the plug with its mesh, bones and PhysBones, is copied onto the copy's bones inside a gate object
//   ("PortalSps <piece>"): lights + senders + markers, and only the receivers that bend the mesh;
// - every curve VRCFury's clips write on the wearer's piece (socket toggles, ids, erection, TPS switches) is mirrored onto
//   the copy, so the copy's piece looks and behaves like the wearer's;
// - gate: a probe sender at the piece (a sibling of its bake, so the avatar's own toggle on the bake doesn't move it; for a
//   socket VRCFury moved out of a non-uniform scale, on the target it left behind) and a
//   receiver just past ring A, one collision tag per piece, not local-only (every client computes the same gate). While the
//   piece is through: the copy's piece is on and the wearer's own piece is off (SPS keeps one entry per socket identity,
//   and the wearer's piece is cut away past A anyway), the wearer's plug mesh too;
// - a plug that is part of a portal body has no mesh of its own to switch: the cut does it (SPS 3);
// - SPS 3 (VRCFury 1.1543+): the copied receivers write only to the copy's materials on orange exit 1;
// - SPS 2 identity: the copy counts as another SPS player (a constant offset on its player id, written by the clip that sets
//   the ids) and its senders carry both bare and _SelfNotOnHips tags, so the wearer and the copy can interact (the plug's
//   "ignore my own hips" rule only holds inside one body). Same approach as Echo Easy.
public static class PortalSps
{
    public const string ParamPrefix = "EchoPortals/Sps";
    const string TagPrefix = "EchoPortalsSps";
    const string SpsIdLow = "material._SPS_IdLow", SpsIdHigh = "material._SPS_IdHigh", SpsPlayerHigh = "material._SPS_PlayerIdHigh";
    const float PlayerOffset = 7f;

    sealed class Piece
    {
        public string Name; public bool Plug;
        public List<Transform> Bakes = new List<Transform>();
        public List<SkinnedMeshRenderer> Skins = new List<SkinnedMeshRenderer>();
        public List<Transform> Wrappers = new List<Transform>();
    }

    // two under one parent: VRCFury calls the second BakedSpsSocket_2
    static bool Baked(Transform t, string name) => t.name == name || t.name.StartsWith(name + "_", StringComparison.Ordinal) && t.name.Skip(name.Length + 1).All(char.IsDigit);
    static bool IsSocket(Transform t) => Baked(t, "BakedSpsSocket");
    static bool IsPlug(Transform t) => Baked(t, "BakedSpsPlug");
    internal static bool IsBake(Transform t) => IsSocket(t) || IsPlug(t);

    internal static bool PlugSkin(SkinnedMeshRenderer w, Transform[] bones, Transform hips, Transform root, Transform[] bakes)
    {
        var plugs = bakes.Where(IsPlug);
        return PortalBuilder.IsSpsPlug(w.transform, root) || SpsTargets(plugs).Contains(w)
            || w.sharedMaterials.Any(m => m && (m.HasProperty("_SPS_Bake") || PortalLilToon.SpsPatched(m) || PortalPoiyomi.BinarySps(m)))
            || plugs.Any(p => !hips.IsChildOf(p.parent) && bones.Any(b => b && b.IsChildOf(p.parent)));
    }

    // the bones that move at least one vertex (all of them for a mesh play mode can't read)
    static List<Transform> Weighted(SkinnedMeshRenderer s)
    {
        var bones = s.bones;
        IEnumerable<int> used = Enumerable.Range(0, bones.Length);
        if (s.sharedMesh.isReadable || !Application.isPlaying) used = s.sharedMesh.GetAllBoneWeights().Where(w => w.weight > 0).Select(w => w.boneIndex).Distinct();
        return used.Where(i => i < bones.Length && bones[i]).Select(i => bones[i]).ToList();
    }

    const string SpsObjectEnabled = "material._SPS_ObjectEnabled";

    // The plug gate writes the two sides independently. The avatar's own curves still go to both.
    internal static bool BendGate(AnimationClip clip, EditorCurveBinding b) => b.propertyName == SpsObjectEnabled
        && clip.name.StartsWith("PortalSps Plug ", StringComparison.Ordinal)
        && AnimationUtility.GetCurveBindings(clip).Any(x => PortalMirror.Active(x) && x.path.Contains("/PortalSps Plug "));

    // The material writer fields aren't in SDK 3.10.5.
    static readonly System.Reflection.FieldInfo writes = typeof(VRCContactReceiver).GetField("writeToMaterials"),
        shaderParameter = typeof(VRCContactReceiver).GetField("separateShaderParameter"),
        targets = typeof(VRCContactReceiver).GetField("shaderTargetRenderers"),
        advanced = typeof(VRCContactReceiver).GetField("advancedParameters");
    static Renderer[] Targets(VRCContactReceiver r) => targets?.GetValue(r) as Renderer[] ?? Array.Empty<Renderer>();
    static bool SpsWriter(ContactBase c) => c is VRCContactReceiver && writes?.GetValue(c) is true
        && shaderParameter?.GetValue(c) is "SPS_Self" or "SPS_Others" or "SPS_Path";

    internal static HashSet<Renderer> SpsTargets(IEnumerable<Transform> plugs) =>
        new HashSet<Renderer>(plugs.SelectMany(p => p.GetComponentsInChildren<VRCContactReceiver>(true))
            .Where(SpsWriter).SelectMany(Targets).Where(r => r));

    internal static VRCContactReceiver[] CopyWriters(Transform rig) =>
        rig.Find("PortalB/Flip")?.GetComponentsInChildren<VRCContactReceiver>(true)
            .Where(r => SpsWriter(r) && r.GetComponentsInParent<Transform>(true).Any(t => t.name.StartsWith("PortalSps ", StringComparison.Ordinal)))
            .ToArray() ?? Array.Empty<VRCContactReceiver>();

    // Check again at the final count in case a later build step added contacts.
    internal static int DropIfOver(int total, ICollection<VRCContactReceiver> writers)
    {
        if (total <= PortalPlanner.ContactCap || writers.Count == 0) return 0;
        Debug.LogWarning($"[Portal] The SPS 3 plug at orange exit 1 stays straight. Its {writers.Count} receivers would bring the avatar to {total} contacts (limit 256).");
        foreach (var r in writers) UnityEngine.Object.DestroyImmediate(r);
        return writers.Count;
    }

    // Look at the bake, not the installed VRCFury version. Include inactive channel variants.
    internal static bool IsSps3(GameObject avatar)
    {
        foreach (var c in avatar.GetComponentsInChildren<ContactBase>(true))
        {
            if (c.collisionTags != null && c.collisionTags.Any(t => t != null &&
                (t.StartsWith("SPS/Socket/", StringComparison.Ordinal) || t.StartsWith("SPS/Plug/", StringComparison.Ordinal)
                 || t.StartsWith("SPS/SocketPath/", StringComparison.Ordinal)))) return true;
            if (SpsWriter(c)) return true;
        }
        return false;
    }

    public static string Apply(GameObject avatar) => Apply(avatar, false);

    internal static string Apply(GameObject avatar, bool beforeProbes)
    {
        var root = avatar.transform;
        var rig = root.Find(PortalBuilder.RigName);
        if (!rig) return null;
        bool marked = PortalRootBones.Marked(rig);
        bool OnRig(Transform t) => t == rig || t.IsChildOf(rig) || marked && PortalBuilder.EchoPuppet(t, root);
        var allBakes = root.GetComponentsInChildren<Transform>(true).Where(t => IsBake(t) && !OnRig(t)).ToArray();
        if (allBakes.Length == 0) return "[Portal] SPS: none on this avatar";
        var anim = avatar.GetComponent<Animator>();
        var hips = anim.GetBoneTransform(HumanBodyBones.Hips);
        var flip = rig.Find("PortalB/Flip"); var ringA = rig.Find("PortalA/Ring");
        var d = avatar.GetComponent<VRCAvatarDescriptor>();
        var fx = d.baseAnimationLayers.FirstOrDefault(l => l.type == VRCAvatarDescriptor.AnimLayerType.FX).animatorController as AnimatorController;
        if (!fx) throw new Exception("built FX controller missing");
        if (!PortalBuildClips.Generated(fx)) throw new Exception("the built FX controller isn't a VRCFury / NDMF build copy, so Echo Portals won't edit it: " + AssetDatabase.GetAssetPath(fx) + " (another build tool, e.g. an avatar optimizer, rebuilt it before Echo Portals ran)");

        // the copy's body bones: wearer bone under hips -> copy under Flip (same relative path from hips' parent)
        Transform BodyCopy(Transform w)
        {
            if (!w || !w.IsChildOf(hips)) return null;
            return w == hips ? flip.Find(hips.name) : flip.Find(AnimationUtility.CalculateTransformPath(w, hips.parent));
        }
        string P(Transform t) => AnimationUtility.CalculateTransformPath(t, root);
        bool Relocated(Transform bake) => bake.parent && bake.parent.name == "Nonuniform SPS Sockets";
        IEnumerable<Transform> Sources(Transform bake) => bake.GetComponents<VRCConstraintBase>()
            .SelectMany(c => Enumerable.Range(0, c.Sources.Count).Select(i => c.Sources[i].SourceTransform)).Where(t => t && t.IsChildOf(root) && !OnRig(t));

        // pieces: one per socket; the plug together with everything riding on its own armature (e.g. a socket on the plug)
        bool sps3 = IsSps3(avatar);
        var plugBakes = allBakes.Where(IsPlug).ToArray();
        var plugArmature = new HashSet<Transform>();   // plug-chain transforms the copy body doesn't have (not the armature above the hips: every socket sits under it)
        foreach (var pb in plugBakes) for (var x = pb.parent; x && x != root && !BodyCopy(x) && !hips.IsChildOf(x); x = x.parent) plugArmature.Add(x);
        bool RidesOnPlug(Transform b) { for (var x = b.parent; x && x != root; x = x.parent) if (plugArmature.Contains(x)) return true; return false; }
        var pieces = new List<Piece>();
        var bent = SpsTargets(plugBakes);
        var bendCopies = new Dictionary<Renderer, Renderer>();
        var otherCopies = new List<SkinnedMeshRenderer>();
        var writers = new List<VRCContactReceiver>();
        var pathRoots = new HashSet<string>();
        if (plugBakes.Length > 0)
        {
            var plug = new Piece { Name = "Plug " + PieceName(plugBakes[0]), Plug = true };
            plug.Bakes.AddRange(plugBakes);
            plug.Bakes.AddRange(allBakes.Where(b => IsSocket(b) && RidesOnPlug(b)));
            // A plug bone in a cut body mustn't put the whole body under the plug's renderer gate. SPS 3's receivers name the
            // renderers they bend, whatever material a toggle puts there.
            if (sps3)
            {
                var exit1 = rig.Find("PortalB/Copy");
                foreach (var kv in PortalBuilder.CopiesByWearer(PortalExits.Copies(rig), PortalBuilder.Wearers(root, rig), root))
                {
                    if (!bent.Contains(kv.Key)) continue;
                    // the bake counts vertices: another mesh of that name would bend in the wrong place
                    var first = kv.Value.FirstOrDefault(c => exit1 && c.transform.IsChildOf(exit1) && PortalRootBones.SameRecordedMesh(root, kv.Key, c)
                        && SameVertices(kv.Key.sharedMesh, c.sharedMesh));
                    bendCopies[kv.Key] = first;   // even without a match, never switch the whole body as a toy
                    otherCopies.AddRange(kv.Value.Where(c => c != first));
                }
            }
            // Also a mesh that hangs only on bones below the plug's object (not a harness that is on the hips too), and one
            // without bones (a plain toy mesh), which VRCFury rigs with bones below the mesh itself. Never a portal body: the
            // cut takes care of those.
            var plugObjects = plugBakes.Select(pb => pb.parent).Where(p => p != root && !hips.IsChildOf(p) && !BodyCopy(p)).ToArray();
            bool OnPlug(SkinnedMeshRenderer s)
            {
                if (s.rootBone && OnRig(s.rootBone)) return false;
                var auto = s.transform.Cast<Transform>().Where(t => Baked(t, "SpsAutoRig")).ToArray();
                if (auto.Length > 0 && s.bones.Any(b => b && auto.Any(b.IsChildOf))) return true;
                if (plugObjects.Length == 0) return false;
                var bones = Weighted(s);
                return bones.Count > 0 && bones.All(b => plugObjects.Any(b.IsChildOf));
            }
            // the plug mesh: skins bound to the plug's own armature (not body skins)
            plug.Skins.AddRange(root.GetComponentsInChildren<SkinnedMeshRenderer>(true).Where(s => !OnRig(s.transform) && s.sharedMesh
                && (s.bones.Any(b => b && plugArmature.Contains(b)) || OnPlug(s)) && !bendCopies.ContainsKey(s)));
            pieces.Add(plug);
        }
        foreach (var b in allBakes.Where(b => IsSocket(b) && !RidesOnPlug(b)))
            pieces.Add(new Piece { Name = PieceName(b), Bakes = { b } });
        // the name is also the gate clips' file name and the wrappers' path: two sockets called "SPS Socket" need their own
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var piece in pieces)
        {
            var name = piece.Name;
            for (int n = 2; !names.Add(Safe(piece.Name)); n++) piece.Name = $"{name} {n}";
        }

        var report = new StringBuilder();
        // wearer path -> its copies' paths: two sockets under one object of their own each get a copy of that object
        var pathMap = new Dictionary<string, List<string>>();
        void Map(Transform w, Transform c)
        {
            if (!pathMap.TryGetValue(P(w), out var to)) pathMap[P(w)] = to = new List<string>();
            if (!to.Contains(P(c))) to.Add(P(c));
        }
        // Flip holds the hips as portal A sees them. A bake outside the hips needs the avatar root as portal A sees it.
        Transform rootSpace = null;
        Transform RootSpace()
        {
            if (rootSpace) return rootSpace;
            var input = new GameObject("PortalSpsInput").transform; input.SetParent(rig.Find("PortalA"), false);
            input.SetPositionAndRotation(root.position, root.rotation);
            PortalBoneParents.Follow(input, root, false);
            rootSpace = new GameObject("PortalSpsRoot").transform; rootSpace.SetParent(flip, false);
            rootSpace.SetLocalPositionAndRotation(input.localPosition, input.localRotation);
            PortalBoneParents.Follow(rootSpace, input, true);
            return rootSpace;
        }
        // one that a world-space parent constraint holds in place (its copy gets the same) needs no help
        bool Loose(Transform bake)
        {
            if (Relocated(bake)) return false;
            for (var x = bake.parent; x && x != root; x = x.parent)
                if (BodyCopy(x) || x.TryGetComponent<VRCParentConstraint>(out var c) && !c.SolveInLocalSpace) return false;
            return true;
        }
        var skipped = new List<string>();
        int constraints = 0, phys = 0, receiversDropped = 0;
        var built = new List<Piece>();
        foreach (var piece in pieces)
        {
            var copies = new Dictionary<Transform, Transform>();
            var wrapperOf = new Dictionary<Transform, Transform>();   // copy anchor -> this piece's wrapper under it
            bool loose = piece.Bakes.Any(Loose);
            var spsRoot = loose ? RootSpace() : flip;
            bool failed = false;
            Transform Wrapper(Transform anchorCopy)
            {
                if (wrapperOf.TryGetValue(anchorCopy, out var w)) return w;
                w = new GameObject("PortalSps " + piece.Name).transform; w.SetParent(anchorCopy, false);
                w.gameObject.SetActive(false);
                piece.Wrappers.Add(w);
                return wrapperOf[anchorCopy] = w;
            }
            Transform Copy(Transform w)
            {
                if (!w) return null;
                if (copies.TryGetValue(w, out var c)) return c;
                var body = BodyCopy(w);
                if (body) return copies[w] = body;
                if (w == root || !w.IsChildOf(root)) return null;
                var parentCopy = w.parent == root || !loose && w.parent == hips.parent ? Wrapper(spsRoot) : Copy(w.parent);
                if (!parentCopy) return null;
                // first level under a body bone: inside this piece's wrapper
                var under = BodyCopy(w.parent) ? Wrapper(parentCopy) : parentCopy;
                c = new GameObject(w.name).transform; c.SetParent(under, false);
                c.localPosition = w.localPosition; c.localRotation = w.localRotation; c.localScale = w.localScale;
                c.gameObject.SetActive(w.gameObject.activeSelf);
                copies[w] = c;
                Map(w, c);
                return c;
            }
            foreach (var bake in piece.Bakes)
            {
                // a plug or socket right on a body bone: that bone's copy is always there, the gate switches a wrapper under it
                var bone = BodyCopy(bake.parent);
                var parentCopy = bone ? Wrapper(bone) : Copy(bake.parent);
                if (!parentCopy) { failed = true; break; }
                var inst = UnityEngine.Object.Instantiate(bake.gameObject, parentCopy, false); inst.name = bake.name;
                var src = bake.GetComponentsInChildren<Transform>(true); var dst = inst.GetComponentsInChildren<Transform>(true);
                if (src.Length != dst.Length) throw new Exception("SPS copy hierarchy mismatch at " + P(bake));
                for (int i = 0; i < src.Length; i++) { copies[src[i]] = dst[i]; Map(src[i], dst[i]); }
                // VRCFury switches this parent from the wearer's socket parameters. Only mirror the channel switches below it.
                if (sps3 && IsPlug(bake) && inst.transform.Find("SPS Path Receivers") is Transform paths)
                {
                    paths.gameObject.SetActive(true);
                    pathRoots.Add(P(paths));
                }
                foreach (var r in inst.GetComponentsInChildren<VRCContactReceiver>(true))
                    if (SpsWriter(r)) writers.Add(r);
                    else { UnityEngine.Object.DestroyImmediate(r); receiversDropped++; }
            }
            foreach (var skin in piece.Skins)
            {
                var t = Copy(skin.transform);
                if (!t) { failed = true; break; }
                var target = t.gameObject.AddComponent<SkinnedMeshRenderer>();
                if (bent.Contains(skin)) bendCopies[skin] = target;
                EditorUtility.CopySerialized(skin, target);
                target.sharedMesh = skin.sharedMesh; target.sharedMaterials = skin.sharedMaterials;
                target.bones = skin.bones.Select(b => Copy(b)).ToArray();
                target.rootBone = Copy(skin.rootBone);
                target.probeAnchor = skin.probeAnchor ? Copy(skin.probeAnchor) : null;
                target.updateWhenOffscreen = true;
                for (int i = 0; i < skin.sharedMesh.blendShapeCount; i++) target.SetBlendShapeWeight(i, skin.GetBlendShapeWeight(i));
                if (target.bones.Any(b => !b) || (skin.rootBone && !target.rootBone)) { failed = true; break; }
            }
            if (failed)
            {
                foreach (var kv in copies.Where(kv => kv.Value && !BodyCopy(kv.Key)))
                    if (pathMap.TryGetValue(P(kv.Key), out var to) && to.Remove(P(kv.Value)) && to.Count == 0) pathMap.Remove(P(kv.Key));
                foreach (var w in piece.Wrappers) if (w) UnityEngine.Object.DestroyImmediate(w.gameObject);
                skipped.Add(piece.Name);
                continue;
            }
            // the objects between a non-uniformly scaled socket and its body bone, now: their constraints and PhysBones come next
            foreach (var bake in piece.Bakes.Where(Relocated)) foreach (var s in Sources(bake)) Copy(s);
            // constraints and PhysBones on the transforms this piece created (not inside the bakes: those were copied whole)
            var bakeSet = new HashSet<Transform>(piece.Bakes.SelectMany(b => b.GetComponentsInChildren<Transform>(true)));
            foreach (var pair in copies.ToList())
            {
                if (BodyCopy(pair.Key) || bakeSet.Contains(pair.Key)) continue;
                foreach (var con in pair.Key.GetComponents<VRCConstraintBase>())
                {
                    var dup = (VRCConstraintBase)pair.Value.gameObject.AddComponent(con.GetType());
                    EditorUtility.CopySerialized(con, dup);
                    for (int i = 0; i < dup.Sources.Count; i++)
                    {
                        var s = dup.Sources[i];
                        if (s.SourceTransform && s.SourceTransform.IsChildOf(root) && !OnRig(s.SourceTransform)) { s.SourceTransform = Copy(s.SourceTransform); dup.Sources[i] = s; }
                    }
                    if (dup.TargetTransform && dup.TargetTransform.IsChildOf(root) && !OnRig(dup.TargetTransform)) dup.TargetTransform = Copy(dup.TargetTransform);
                    constraints++;
                }
                foreach (var pb in pair.Key.GetComponents<VRCPhysBone>())
                {
                    foreach (var bone in (pb.rootTransform ? pb.rootTransform : pb.transform).GetComponentsInChildren<Transform>(true)) Copy(bone);
                    var tp = pair.Value.gameObject.AddComponent<VRCPhysBone>();
                    EditorUtility.CopySerialized(pb, tp);
                    tp.rootTransform = pb.rootTransform ? Copy(pb.rootTransform) : null;
                    tp.ignoreTransforms = pb.ignoreTransforms == null ? new List<Transform>() : pb.ignoreTransforms.Where(x => x).Select(Copy).Where(x => x).ToList();
                    tp.colliders?.Clear(); tp.parameter = "";
                    phys++;
                }
            }
            // PhysBones that move this piece's own bones but sit elsewhere (a PhysBones holder object): copied too
            var created = new HashSet<Transform>(copies.Keys.Where(k => !BodyCopy(k)));
            foreach (var pb in root.GetComponentsInChildren<VRCPhysBone>(true).Where(x => !OnRig(x.transform)))
            {
                var pbRoot = pb.rootTransform ? pb.rootTransform : pb.transform;
                if (!created.Contains(pbRoot) || created.Contains(pb.transform) && copies[pb.transform].GetComponents<VRCPhysBone>().Length > 0) continue;
                foreach (var bone in pbRoot.GetComponentsInChildren<Transform>(true)) Copy(bone);
                var holderCopy = Copy(pb.transform);
                if (!holderCopy) continue;
                var tp = holderCopy.gameObject.AddComponent<VRCPhysBone>();
                EditorUtility.CopySerialized(pb, tp);
                tp.rootTransform = Copy(pbRoot);
                tp.ignoreTransforms = pb.ignoreTransforms == null ? new List<Transform>() : pb.ignoreTransforms.Where(x => x).Select(Copy).Where(x => x).ToList();
                tp.colliders?.Clear(); tp.parameter = "";
                phys++;
            }
            // constraints inside the copied bakes: sources that pointed at the wearer now point at the copy
            foreach (var bake in piece.Bakes)
                foreach (var con in copies[bake].GetComponentsInChildren<VRCConstraintBase>(true))
                    for (int i = 0; i < con.Sources.Count; i++)
                    {
                        var s = con.Sources[i];
                        if (s.SourceTransform && s.SourceTransform.IsChildOf(root) && !OnRig(s.SourceTransform)) { s.SourceTransform = Copy(s.SourceTransform); con.Sources[i] = s; }
                    }
            built.Add(piece);
        }

        // Only now are the plug skins there. Keep references: the mirror may move a body copy under a new parent.
        writers.RemoveAll(r => !r);
        foreach (var r in writers.ToArray())
        {
            var mapped = Targets(r).Where(s => s && bendCopies.ContainsKey(s)).Select(s => bendCopies[s]).Where(c => c).ToArray();
            if (mapped.Length == 0) { writers.Remove(r); UnityEngine.Object.DestroyImmediate(r); receiversDropped++; continue; }
            targets.SetValue(r, mapped);
            r.parameter = "";
            if (advanced != null && advanced.FieldType.IsValueType) advanced.SetValue(r, Activator.CreateInstance(advanced.FieldType));   // default flags: no depth or haptics outputs
        }
        // Two contacts per gate below. Rigid parts run this step before full portaling adds its body probes.
        if (writers.Count > 0)
        {
            int total = root.GetComponentsInChildren<ContactBase>(true).Length + 2 * built.Count;
            if (beforeProbes && PortalFull.Installed(rig)) total += PortalFull.ContactsFor(avatar) - 1;
            int dropped = DropIfOver(total, writers);
            if (dropped > 0) { receiversDropped += dropped; writers.Clear(); }
        }
        var receiving = new HashSet<Renderer>(writers.SelectMany(Targets));
        var missing = bent.Where(s => !bendCopies.TryGetValue(s, out var c) || !c).Select(s => P(s.transform)).ToList();
        if (missing.Count > 0)
            Debug.LogWarning($"[Portal] No matching plug mesh at orange exit 1 for {string.Join(", ", missing)}: the plug stays straight there. If you changed that mesh, remove Echo Portals and install it again.");

        // mirror every curve the avatar's clips write on the wearer's SPS pieces onto the copies
        var map = PortalBuildClips.MapFor(avatar);
        int mirrored = 0;
        foreach (var clip in PortalBuildClips.Clips(d))
        {
            var floats = AnimationUtility.GetCurveBindings(clip).Where(b => pathMap.ContainsKey(b.path)).ToArray();
            var refs = AnimationUtility.GetObjectReferenceCurveBindings(clip).Where(b => pathMap.ContainsKey(b.path)).ToArray();
            if (floats.Length + refs.Length == 0) continue;
            var target = PortalBuildClips.Writable(clip, map);
            foreach (var b in floats) foreach (var to in pathMap[b.path])
            {
                if (PortalMirror.Active(b) && pathRoots.Contains(to)) continue;
                var x = b; x.path = to; AnimationUtility.SetEditorCurve(target, x, AnimationUtility.GetEditorCurve(clip, b)); mirrored++;
            }
            foreach (var b in refs) foreach (var to in pathMap[b.path]) { var x = b; x.path = to; AnimationUtility.SetObjectReferenceCurve(target, x, AnimationUtility.GetObjectReferenceCurve(clip, b)); mirrored++; }
        }
        // SPS identity: the copy is another SPS player = player id + a constant, written by the one clip that sets the ids
        string identity;
        {
            var clips = PortalBuildClips.Clips(d).Select(c => map.TryGetValue(c, out var m) ? m : c).Distinct().ToArray();
            var copyPlayers = clips.SelectMany(c => AnimationUtility.GetCurveBindings(c)).Where(b => b.propertyName == SpsPlayerHigh && pathMap.Values.Any(to => to.Contains(b.path)))
                .GroupBy(b => b.path).Select(g => g.First()).ToArray();
            var idClips = clips.Where(c => AnimationUtility.GetCurveBindings(c).Any(b => (b.propertyName == SpsIdLow || b.propertyName == SpsIdHigh)
                && AnimationUtility.GetEditorCurve(c, b).keys.Any(k => k.value != 0f))).ToArray();
            if (copyPlayers.Length == 0) identity = sps3 ? "SPS 3 material contacts" : "no SPS player curves (older VRCFury): copy keeps the wearer's player id";
            else if (idClips.Length != 1) identity = $"WARNING {idClips.Length} clips set SPS ids, player offset not written (the wearer and the copy may ignore each other's hips)";
            else
            {
                var target = PortalBuildClips.Writable(idClips[0], map);
                foreach (var b in copyPlayers) AnimationUtility.SetEditorCurve(target, EditorCurveBinding.FloatCurve(b.path, b.type, SpsPlayerHigh), new AnimationCurve(new Keyframe(0f, PlayerOffset)));
                identity = $"copy = SPS player +{PlayerOffset} on {copyPlayers.Length} parts";
            }
        }
        if (writers.Count > 0) identity += $", {writers.Count} on orange exit 1";
        PortalBuildClips.Rewire(d, map);

        // hip avoidance tags (Echo Easy's rule): wearer plug senders bare, its Self receivers suffixed; copy senders both
        string tags = HipTags(avatar, OnRig) + (sps3 ? Sps3HipTags(avatar, OnRig) : "");

        // gates
        PortalPaths.Ensure(PortalBuildClips.Folder);
        // (path, property) pairs the avatar's own clips write: a gate's Off state leaves those to them (they write every frame);
        // anything else gets its resting value back in Off (with write defaults off, On's value would otherwise stick)
        var driven = new HashSet<(string, string)>(PortalBuildClips.Clips(d).SelectMany(c => AnimationUtility.GetCurveBindings(c)).Select(b => (b.path, b.propertyName)));
        int index = 0;
        foreach (var piece in built)
        {
            string tag = TagPrefix + index, param = ParamPrefix + index;
            index++;
            var main = piece.Plug ? piece.Bakes.First(IsPlug) : piece.Bakes[0];
            // VRCFury 1.1543+ bakes a socket under a non-uniform scale into a container at the root and constrains it to a
            // target where the socket is: only the target moves with the body while the bake is off
            var target = Relocated(main) ? Sources(main).FirstOrDefault() : null;
            var probe = new GameObject("PortalSpsProbe").transform; probe.SetParent(target ? target : main.parent, false);
            // the bake keeps the pose it was built in until its constraint runs, so take the target itself
            if (!target) probe.SetPositionAndRotation(main.position, main.rotation);
            var snd = probe.gameObject.AddComponent<VRCContactSender>();
            snd.shapeType = ContactBase.ShapeType.Sphere; snd.radius = 0.01f; snd.collisionTags.Add(tag);
            var sense = new GameObject("PortalSpsSense " + piece.Name).transform; sense.SetParent(ringA, false);
            var rcv = sense.gameObject.AddComponent<VRCContactReceiver>();
            rcv.shapeType = ContactBase.ShapeType.Capsule; rcv.radius = PortalBuilder.RingRadius * 0.9f; rcv.height = 1.6f;
            rcv.position = new Vector3(0, 0, 0.8f + 0.005f); rcv.rotation = Quaternion.Euler(90, 0, 0);   // capsule axis -> portal +z
            rcv.collisionTags.Add(tag); rcv.allowSelf = true; rcv.allowOthers = false; rcv.localOnly = false;
            rcv.receiverType = ContactReceiver.ReceiverType.Constant; rcv.parameter = param;

            var on = new List<(string path, Type type, string prop, float v)>();
            var off = new List<(string path, Type type, string prop, float v)>();
            foreach (var w in piece.Wrappers) { on.Add((P(w), typeof(GameObject), "m_IsActive", 1)); off.Add((P(w), typeof(GameObject), "m_IsActive", 0)); }
            foreach (var b in piece.Bakes)   // the wearer's own piece rests while through
            {
                on.Add((P(b), typeof(GameObject), "m_IsActive", 0));
                if (!driven.Contains((P(b), "m_IsActive"))) off.Add((P(b), typeof(GameObject), "m_IsActive", b.gameObject.activeSelf ? 1 : 0));
            }
            foreach (var sk in piece.Skins)
            {
                on.Add((P(sk.transform), typeof(SkinnedMeshRenderer), "m_Enabled", 0));
                if (!driven.Contains((P(sk.transform), "m_Enabled"))) off.Add((P(sk.transform), typeof(SkinnedMeshRenderer), "m_Enabled", sk.enabled ? 1 : 0));
            }
            // Disabled receivers leave their last bend behind. Zero the resting side; on the live side leave VRCFury's
            // plug toggle alone (pathMap for a separate mesh, PortalMirror for a body). Without a writer restore 1 explicitly.
            if (piece.Plug)
            {
                foreach (var pair in bendCopies)
                {
                    var s = pair.Key; var c = pair.Value;
                    bool animated = driven.Contains((P(s.transform), SpsObjectEnabled));
                    on.Add((P(s.transform), s.GetType(), SpsObjectEnabled, 0));
                    if (!animated) off.Add((P(s.transform), s.GetType(), SpsObjectEnabled, 1));
                    if (!c) continue;
                    off.Add((P(c.transform), c.GetType(), SpsObjectEnabled, 0));
                    bool canBend = receiving.Contains(c);
                    if (!canBend || !animated) on.Add((P(c.transform), c.GetType(), SpsObjectEnabled, canBend ? 1 : 0));
                }
                foreach (var c in otherCopies)
                {
                    off.Add((P(c.transform), typeof(SkinnedMeshRenderer), SpsObjectEnabled, 0));
                    on.Add((P(c.transform), typeof(SkinnedMeshRenderer), SpsObjectEnabled, 0));
                }
            }
            AddGate(fx, param, piece.Name, on, off);
            report.AppendLine($"  {piece.Name}: {piece.Bakes.Count} bake(s), {piece.Skins.Count} mesh(es), {piece.Wrappers.Count} gate object(s)");
        }
        EditorUtility.SetDirty(fx);
        AssetDatabase.SaveAssets();

        int contacts = root.GetComponentsInChildren<ContactBase>(true).Length;
        int cons = root.GetComponentsInChildren<VRCConstraintBase>(true).Length;
        string line = $"[Portal] SPS: {built.Count} pieces through the portal ({receiversDropped} receivers left off the copy, {constraints} constraints, {phys} PhysBones, {mirrored} curves mirrored); "
            + $"{identity}; {tags}; avatar now {contacts} contacts, {cons} constraints"
            + (skipped.Count > 0 ? "; skipped: " + string.Join(", ", skipped) : "") + "\n" + report;
        if (contacts > 256)
        {
            Debug.LogWarning(line);   // the numbers behind it, for the build log
            throw new Exception($"Your avatar has {contacts} contacts, VRChat allows 256. Turn full portaling off in the Planner if you use it, or remove contacts (SPS sockets, touch toys) from the avatar.");
        }
        // constraints are checked at the end of the build (PortalBuildBounds), after PortalBoneTrim removed the static ones
        return line;
    }

    // the piece's own name: after baking, "[VFnnn] <name>/Original Object/Baked..." or "<name>/Baked..."
    static string PieceName(Transform bake)
    {
        var p = bake.parent;
        if (p && p.name == "Original Object" && p.parent) p = p.parent;
        var n = p ? p.name : bake.name;
        return System.Text.RegularExpressions.Regex.Replace(n, @"^\[VF\d+\]\s*", "");
    }

    // same vertices in the same order (by triangles and UV; play mode can't read every mesh, there the count has to do)
    static bool SameVertices(Mesh a, Mesh b)
    {
        if (a == b || !a || !b || a.vertexCount != b.vertexCount) return a && a == b;
        if (Application.isPlaying && !(a.isReadable && b.isReadable)) return true;
        var ua = new List<Vector2>(); var ub = new List<Vector2>();
        a.GetUVs(0, ua); b.GetUVs(0, ub);
        return ua.SequenceEqual(ub) && a.subMeshCount == b.subMeshCount
            && Enumerable.Range(0, a.subMeshCount).All(s => a.GetIndices(s).SequenceEqual(b.GetIndices(s)));
    }

    // The plug that went through may meet the wearer's own hips. Not the other way round: VRCFury reads parameters (depth,
    // haptics, radius) from every receiver on the wearer. The shader's indexed Others tags stay in order.
    static string Sps3HipTags(GameObject avatar, Func<Transform, bool> isCopy)
    {
        const string avoid = "SPS/Socket/nothips/self/", shared = "SPS/Socket/_public/self/";
        var senders = avatar.GetComponentsInChildren<Transform>(true).Where(IsSocket)
            .SelectMany(t => t.GetComponentsInChildren<VRCContactSender>(true)).ToList();
        int paired = 0;
        foreach (var r in avatar.GetComponentsInChildren<VRCContactReceiver>(true))
        {
            if (!SpsWriter(r) || !r.allowSelf || r.allowOthers || (string)shaderParameter.GetValue(r) != "SPS_Self") continue;
            var channel = r.collisionTags?.FirstOrDefault(t => t != null && t.StartsWith(avoid, StringComparison.Ordinal));
            if (channel == null || r.collisionTags.Count >= 16 || !isCopy(r.transform) || !r.GetComponentsInParent<Transform>(true).Any(IsPlug)) continue;
            // a plug that is on its own private channels only isn't meant for public sockets
            var bake = r.GetComponentsInParent<Transform>(true).First(IsPlug);
            if (!bake.GetComponentsInChildren<VRCContactReceiver>(true).Any(o => SpsWriter(o) && o.collisionTags?.Contains("SPS/Socket/_public") == true)) continue;
            string id = channel.Substring(avoid.Length);
            string tag = TagPrefix + "/Wearer/" + id;
            foreach (var s in senders)
            {
                var tags = s.collisionTags;
                if (isCopy(s.transform) || tags == null || !tags.Contains(shared + id) || tags.Contains(channel)) continue;
                if (!tags.Contains(tag))
                {
                    if (tags.Count >= 16) continue;
                    tags.Add(tag);
                }
                if (!r.collisionTags.Contains(tag)) { r.collisionTags.Add(tag); paired++; }
            }
        }
        return $", {paired} SPS 3 receivers on the copy also find the wearer's hips";
    }

    static string HipTags(GameObject avatar, Func<Transform, bool> isCopy)
    {
        const string Sfx = "_SelfNotOnHips";
        bool Spsy(string t) => t.StartsWith("TPS_", StringComparison.Ordinal) || t.StartsWith("SPSLL_", StringComparison.Ordinal) || t.StartsWith("SPS_", StringComparison.Ordinal);
        bool Suffixed(string t) => t.EndsWith(Sfx, StringComparison.Ordinal);
        string Bare(string t) => Suffixed(t) ? t.Substring(0, t.Length - Sfx.Length) : t;
        bool InPlug(Transform t) { for (var x = t; x && x != avatar.transform; x = x.parent) if (IsPlug(x)) return true; return false; }
        int ws = 0, wr = 0, cs = 0;
        foreach (var s in avatar.GetComponentsInChildren<VRCContactSender>(true))
        {
            var tags = s.collisionTags ?? new List<string>();
            List<string> want;
            if (isCopy(s.transform)) want = tags.SelectMany(t => Spsy(t) ? new[] { Bare(t), Bare(t) + Sfx } : new[] { t }).Distinct().ToList();
            else if (InPlug(s.transform)) want = tags.Where(t => !(Spsy(t) && Suffixed(t))).Concat(tags.Where(t => Spsy(t) && Suffixed(t)).Select(Bare)).Distinct().ToList();
            else continue;
            if (want.SequenceEqual(tags)) continue;
            s.collisionTags = want; if (isCopy(s.transform)) cs++; else ws++;
        }
        foreach (var r in avatar.GetComponentsInChildren<VRCContactReceiver>(true))
        {
            if (isCopy(r.transform) || !InPlug(r.transform) || !r.allowSelf || r.allowOthers) continue;
            var tags = r.collisionTags ?? new List<string>();
            var want = tags.Select(t => Spsy(t) && !Suffixed(t) ? t + Sfx : t).Distinct().ToList();
            if (want.SequenceEqual(tags)) continue;
            r.collisionTags = want; wr++;
        }
        return $"hip tags: wearer plug senders {ws}, wearer plug Self receivers {wr}, copy senders {cs}";
    }

    // VRCFury has already given the whole avatar one write-defaults setting, and these layers come after it: they take the
    // same one. Left off on an avatar built with them on, Portal On's pose stayed after Portal Off. Additive layers and direct
    // blend trees are always on, so they don't count; an avatar that is mixed anyway gets off, as before.
    internal static bool WriteDefaults(AnimatorController fx)
    {
        bool Direct(Motion m) => m is BlendTree t && (t.blendType == BlendTreeType.Direct || t.children.Any(c => Direct(c.motion)));
        return !fx.layers.Where(l => l.stateMachine && l.blendingMode != AnimatorLayerBlendingMode.Additive)
            .Select(l => PortalBuildClips.AllStates(l.stateMachine).ToList()).Where(states => !states.Any(st => Direct(st.motion)))
            .Any(states => states.Any(st => !st.writeDefaultValues));
    }

    static void AddGate(AnimatorController fx, string param, string name, List<(string path, Type type, string prop, float v)> on, List<(string path, Type type, string prop, float v)> off)
    {
        if (!fx.parameters.Any(p => p.name == param)) fx.AddParameter(param, AnimatorControllerParameterType.Float);
        AnimationClip Clip(string suffix, List<(string path, Type type, string prop, float v)> curves)
        {
            var c = new AnimationClip { name = $"PortalSps {name} {suffix}" };
            foreach (var (path, type, prop, v) in curves) AnimationUtility.SetEditorCurve(c, EditorCurveBinding.FloatCurve(path, type, prop), AnimationCurve.Constant(0, 1f / 60f, v));
            return PortalBuildClips.Reuse(c, $"{PortalBuildClips.Folder}/{Safe(c.name)}.anim");
        }
        var sm = new AnimatorStateMachine { name = "PortalSps " + name, hideFlags = HideFlags.HideInHierarchy };
        AssetDatabase.AddObjectToAsset(sm, fx);
        bool wd = WriteDefaults(fx);
        var sOff = sm.AddState("Off"); sOff.motion = Clip("off", off); sOff.writeDefaultValues = wd;
        var sOn = sm.AddState("On"); sOn.motion = Clip("on", on); sOn.writeDefaultValues = wd;
        sm.defaultState = sOff;
        var t1 = sOff.AddTransition(sOn); t1.hasExitTime = false; t1.duration = 0; t1.AddCondition(AnimatorConditionMode.Greater, 0.5f, param);
        var t2 = sOn.AddTransition(sOff); t2.hasExitTime = false; t2.duration = 0; t2.AddCondition(AnimatorConditionMode.Less, 0.5f, param);
        fx.AddLayer(new AnimatorControllerLayer { name = "PortalSps " + name, stateMachine = sm, defaultWeight = 1 });
    }

    static string Safe(string s) => string.Concat(s.Select(ch => System.IO.Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
}

public sealed class PortalSpsBuild : IVRCSDKPreprocessAvatarCallback
{
    public int callbackOrder => 99790;   // after VRCFury's SPS bake; before the mirror (99800)
    public bool OnPreprocessAvatar(GameObject avatar)
    {
        if (!avatar.transform.Find(PortalBuilder.RigName)) return true;
        if (PortalRigid.Get(avatar)?.spaces != null) return true;
        try { var r = PortalSps.Apply(avatar); if (r != null) Debug.Log(r); return true; }
        catch (Exception e) { PortalLog.Failed("SPS", e); return false; }
    }
}
