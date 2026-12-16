using System;
using System.Linq;
using System.Reflection;
using UnityEngine;

// Thry's shader optimizer (ships with Poiyomi), called by reflection so the project still compiles without Poiyomi.
public static class PortalThry
{
    static Type optimizer;
    static Type Optimizer => optimizer ?? (optimizer = AppDomain.CurrentDomain.GetAssemblies()
        .Select(a => a.GetType("Thry.ThryEditor.ShaderOptimizer", false)).FirstOrDefault(t => t != null)
        ?? throw new InvalidOperationException("Poiyomi's shader optimizer (Thry) wasn't found: install Poiyomi"));

    public static bool Lock(Material m) => Call("LockMaterials", m);
    public static bool Unlock(Material m) => Call("UnlockMaterials", m);

    static bool Call(string name, Material m)
    {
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
}
