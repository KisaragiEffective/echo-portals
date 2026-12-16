using UnityEditor;

// Where Echo Portals keeps the assets every install shares (ring mesh, ring and window materials, the "draw nothing" material).
public static class PortalPaths
{
    public const string Shared = "Assets/EchoPortals/Generated/_Shared";

    public static void Ensure(string folder)
    {
        if (AssetDatabase.IsValidFolder(folder)) return;
        var parent = System.IO.Path.GetDirectoryName(folder).Replace('\\', '/');
        Ensure(parent);
        AssetDatabase.CreateFolder(parent, System.IO.Path.GetFileName(folder));
    }
}
