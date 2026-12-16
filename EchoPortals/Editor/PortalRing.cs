using UnityEditor;
using UnityEngine;

// Hollow ring for the portal edge (a solid disk hides whatever goes through). Torus in the portal's XY plane.
public static class PortalRing
{
    const string AssetPath = PortalPaths.Shared + "/PortalRing.asset";

    public static Mesh Mesh(float radius = 0.3f, float tube = 0.012f, int seg = 64, int side = 8)
    {
        var existing = AssetDatabase.LoadAssetAtPath<Mesh>(AssetPath);
        if (existing) return existing;
        var v = new Vector3[(seg + 1) * (side + 1)]; var n = new Vector3[v.Length]; var tri = new int[seg * side * 6];
        for (int i = 0, k = 0; i <= seg; i++)
        {
            float a = i * Mathf.PI * 2 / seg; var c = new Vector3(Mathf.Cos(a), Mathf.Sin(a), 0);
            for (int j = 0; j <= side; j++, k++)
            {
                float b = j * Mathf.PI * 2 / side; var dir = c * Mathf.Cos(b) + Vector3.forward * Mathf.Sin(b);
                v[k] = c * radius + dir * tube; n[k] = dir;
            }
        }
        for (int i = 0, t = 0; i < seg; i++)
            for (int j = 0; j < side; j++)
            {
                int a0 = i * (side + 1) + j, a1 = a0 + side + 1;
                tri[t++] = a0; tri[t++] = a1; tri[t++] = a0 + 1; tri[t++] = a0 + 1; tri[t++] = a1; tri[t++] = a1 + 1;
            }
        var m = new Mesh { name = "PortalRing", vertices = v, normals = n, triangles = tri };
        m.RecalculateBounds();
        PortalPaths.Ensure(PortalPaths.Shared);
        AssetDatabase.CreateAsset(m, AssetPath);
        return m;
    }

    // swap an existing rig's disk for the ring
    public static int Apply(GameObject root)
    {
        int done = 0;
        foreach (var name in new[] { "PortalA", "PortalB" })
        {
            var ring = root.transform.Find($"{PortalBuilder.RigName}/{name}/Ring");
            if (!ring) continue;
            ring.GetComponent<MeshFilter>().sharedMesh = Mesh();
            ring.localRotation = Quaternion.identity; ring.localScale = Vector3.one;
            EditorUtility.SetDirty(ring.gameObject); done++;
        }
        return done;
    }
}
