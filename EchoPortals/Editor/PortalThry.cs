using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

// Thry's shader optimizer (ships with Poiyomi), called by reflection so the project still compiles without Poiyomi.
public static class PortalThry
{
    static Type optimizer;
    static Type FindOptimizer() => optimizer ?? (optimizer = AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetType("Thry.ThryEditor.ShaderOptimizer", false)).FirstOrDefault(t => t != null));
    static Type Optimizer => FindOptimizer()
        ?? throw new InvalidOperationException("Poiyomi's shader optimizer (Thry) wasn't found: install Poiyomi");

    // Check both members before writing install records, controllers or materials.
    // Projects without Poiyomi can still use lilToon.
    internal static void ValidateIfPresent()
    {
        if (FindOptimizer() is Type type) UnlockApi(type);
    }

    static (MethodInfo suffix, HashSet<string> duplicated) UnlockApi(Type type)
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
        var suffix = type.GetMethods(flags).FirstOrDefault(m => m.Name == "GetRenamedPropertySuffix" &&
            !m.IsGenericMethod && m.ReturnType == typeof(string) && m.GetParameters().Length == 1 &&
            m.GetParameters()[0].ParameterType == typeof(Material));
        if (suffix == null)
            throw new InvalidOperationException("unsupported Thry version: expected public static string ShaderOptimizer.GetRenamedPropertySuffix(Material)");
        var field = type.GetField("IllegalPropertyRenames", flags);
        if (field?.FieldType != typeof(HashSet<string>) || !(field.GetValue(null) is HashSet<string> duplicated))
            throw new InvalidOperationException("unsupported Thry version: expected public static HashSet<string> ShaderOptimizer.IllegalPropertyRenames");
        return (suffix, duplicated);
    }

    // can Thry lock this shader? (it locks only shaders with its optimizer property: Poiyomi's Extras such as Fake Shadow,
    // StencilInvis or MasterScanner have none, so Echo can't cut them and leaves them as they are)
    public static bool CanLock(Shader s)
    {
        if (!s) return false;
        // every Thry lock button is _ShaderOptimizerEnabled; asked first because Thry keeps a "no" per shader for the session
        if (s.FindPropertyIndex("_ShaderOptimizerEnabled") >= 0) return true;
        var t = FindOptimizer();
        var check = t?.GetMethod("IsShaderUsingThryOptimizer", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Shader) }, null);
        if (check != null && check.ReturnType == typeof(bool))
        {
            try { return (bool)check.Invoke(null, new object[] { s }); }
            catch (TargetInvocationException) { }
        }
        return s.FindPropertyIndex("_ShaderOptimizerEnabled") >= 0;
    }

    public static bool Lock(Material m)
    {
        const string name = "LockMaterials";
        var method = Optimizer.GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Where(x => x.Name == name && x.GetParameters().Length > 0 && x.GetParameters()[0].ParameterType.IsAssignableFrom(typeof(Material[]))
                        && x.GetParameters().Skip(1).All(p => p.IsOptional))
            .OrderBy(x => x.GetParameters().Length).FirstOrDefault()
            ?? throw new InvalidOperationException($"Thry ShaderOptimizer.{name}(materials) not found: unsupported Poiyomi version");
        var args = method.GetParameters().Select((p, i) => i == 0 ? (object)new[] { m } : (p.HasDefaultValue ? p.DefaultValue : Type.Missing)).ToArray();
        object result;
        try { result = method.Invoke(null, args); }
        catch (TargetInvocationException e) when (e.InnerException != null) { throw e.InnerException; }
        return !(result is bool b) || b;
    }

    // Echo owns the copy only. Thry 2.68 deletes the locked shader's entire directory
    // on unlock if the copy has no AllLockedGUIDS. Never release a shared shader here.
    public static bool Unlock(Material copy)
    {
        var api = UnlockApi(Optimizer);
        var guid = copy.GetTag("OriginalShaderGUID", false, "");
        var path = string.IsNullOrEmpty(guid) ? "" : AssetDatabase.GUIDToAssetPath(guid);
        var original = string.IsNullOrEmpty(path) ? null : AssetDatabase.LoadAssetAtPath<Shader>(path);
        if (!original)
        {
            var name = copy.GetTag("OriginalShader", false, "");
            if (!string.IsNullOrEmpty(name)) original = Shader.Find(name);
        }
        if (!original || original.name.StartsWith("Hidden/Locked/", StringComparison.Ordinal)) return false;

        // Capture the values on the locked shader before switching. Thry renames
        // animated properties, except for built-ins that it duplicates instead.
        var suffix = copy.GetTag("thry_locked_rename_suffix", false, "");
        if (string.IsNullOrEmpty(suffix))
            suffix = (string)api.suffix.Invoke(null, new object[] { copy });
        suffix = "_" + suffix;
        var renamed = MaterialEditor.GetMaterialProperties(new UnityEngine.Object[] { copy })
            .Where(p => p != null && p.name.EndsWith(suffix, StringComparison.Ordinal)).ToArray();
        var queue = copy.renderQueue;
        var renderType = copy.GetTag("RenderType", false, "");
        var fallback = FallbackOverride(copy);
        var keywords = copy.GetTag("OriginalKeywords", false, string.Join(" ", copy.shaderKeywords));
        copy.shader = original;
        copy.renderQueue = queue;
        copy.SetOverrideTag("RenderType", renderType);
        if (fallback != null) copy.SetOverrideTag("VRCFallback", fallback);
        copy.shaderKeywords = keywords.Split(' ');
        copy.SetOverrideTag("AllLockedGUIDS", "");
        copy.SetOverrideTag("thry_locked_rename_suffix", "");
        if (copy.HasProperty("_ShaderOptimizerEnabled")) copy.SetFloat("_ShaderOptimizerEnabled", 0);

        foreach (var tex in copy.GetTexturePropertyNames())
        {
            var tag = "_stripped_tex_" + tex;
            var id = copy.GetTag(tag, false, "");
            if (string.IsNullOrWhiteSpace(id)) continue;
            copy.SetTexture(tex, AssetDatabase.LoadAssetAtPath<Texture>(AssetDatabase.GUIDToAssetPath(id)));
            copy.SetOverrideTag(tag, "");
        }
        foreach (var p in renamed)
        {
            var key = p.name.Substring(0, p.name.Length - suffix.Length);
            if (!copy.HasProperty(key) || copy.GetTag(key + "Animated", false, "") != "2" ||
                key.EndsWith("UV", StringComparison.Ordinal) || key.EndsWith("Pan", StringComparison.Ordinal) ||
                api.duplicated.Contains(key)) continue;
            switch (p.type)
            {
                case MaterialProperty.PropType.Color: copy.SetColor(key, p.colorValue); break;
                case MaterialProperty.PropType.Vector: copy.SetVector(key, p.vectorValue); break;
                case MaterialProperty.PropType.Float:
                case MaterialProperty.PropType.Range: copy.SetFloat(key, p.floatValue); break;
                case MaterialProperty.PropType.Int: copy.SetInteger(key, p.intValue); break;
                case MaterialProperty.PropType.Texture:
                    copy.SetTexture(key, p.textureValue);
                    var st = p.textureScaleAndOffset;
                    copy.SetTextureScale(key, new Vector2(st.x, st.y));
                    copy.SetTextureOffset(key, new Vector2(st.z, st.w));
                    break;
            }
        }
        EditorUtility.SetDirty(copy);
        return true;
    }

    // GetTag also reads shader defaults. Carry over only the material's own override.
    static string FallbackOverride(Material copy)
    {
        using var serialized = new SerializedObject(copy);
        var tags = serialized.FindProperty("stringTagMap");
        for (int i = 0; i < tags.arraySize; i++)
        {
            var entry = tags.GetArrayElementAtIndex(i);
            if (entry.FindPropertyRelative("first").stringValue == "VRCFallback")
                return entry.FindPropertyRelative("second").stringValue;
        }
        return null;
    }
}
