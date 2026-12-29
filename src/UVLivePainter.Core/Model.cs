using System.Numerics;

namespace UVLivePainter.Core;

/// <summary>Straight-alpha RGBA color (channel order in memory is
/// handled by <see cref="TextureBitmap"/>, which stores BGRA).</summary>
public readonly record struct Rgba(byte R, byte G, byte B, byte A)
{
    public static Rgba White => new(255, 255, 255, 255);
    public static Rgba Black => new(0, 0, 0, 255);
    public static Rgba Transparent => new(0, 0, 0, 0);
}

/// <summary>Integer rectangle in texture pixel space (right/bottom exclusive).</summary>
public readonly record struct RectInt(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public RectInt Union(RectInt other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        var x = Math.Min(X, other.X);
        var y = Math.Min(Y, other.Y);
        return new RectInt(x, y,
            Math.Max(Right, other.Right) - x,
            Math.Max(Bottom, other.Bottom) - y);
    }

    public RectInt Clamp(int width, int height)
    {
        var x = Math.Clamp(X, 0, width);
        var y = Math.Clamp(Y, 0, height);
        var right = Math.Clamp(Right, x, width);
        var bottom = Math.Clamp(Bottom, y, height);
        return new RectInt(x, y, right - x, bottom - y);
    }
}

/// <summary>
/// One triangulated mesh with per-corner position/normal/UV.
/// Corners are expanded (3 per triangle) so UV seams survive:
/// a control point shared by two UV islands keeps both UVs.
/// UV convention: FBX style, (0,0) is the bottom-left of the image,
/// (1,1) the top-right. <see cref="TextureBitmap"/> rows are top-down,
/// so painting maps v to pixel row (1-v).
/// </summary>
public sealed class PaintMesh
{
    public string Name { get; set; } = "Mesh";
    public Vector3[] Positions { get; set; } = Array.Empty<Vector3>();
    public Vector3[] Normals { get; set; } = Array.Empty<Vector3>();
    public Vector2[] Uvs { get; set; } = Array.Empty<Vector2>();
    /// <summary>False when the source mesh had no UV layer; painting on
    /// such a mesh is skipped and the UI warns about it.</summary>
    public bool HasUv { get; set; }
    /// <summary>Original control-point count (for display).</summary>
    public int ControlPointCount { get; set; }

    public int TriangleCount => Positions.Length / 3;
}

/// <summary>A loaded model: one or more meshes sharing one texture.</summary>
public sealed class PaintModel
{
    public string Name { get; set; } = "Model";
    public List<PaintMesh> Meshes { get; } = new();
    /// <summary>Non-fatal import warnings (missing UVs etc.), shown in the UI.</summary>
    public List<string> Warnings { get; } = new();

    public int TriangleCount => Meshes.Sum(m => m.TriangleCount);
    public int ControlPointCount => Meshes.Sum(m => m.ControlPointCount);

    public (Vector3 Min, Vector3 Max) Bounds
    {
        get
        {
            var min = new Vector3(float.MaxValue);
            var max = new Vector3(float.MinValue);
            var any = false;
            foreach (var mesh in Meshes)
            foreach (var p in mesh.Positions)
            {
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
                any = true;
            }
            return any ? (min, max) : (Vector3.Zero, Vector3.One);
        }
    }

    public Vector3 Center
    {
        get { var (min, max) = Bounds; return (min + max) * 0.5f; }
    }

    public float Radius
    {
        get
        {
            var (min, max) = Bounds;
            return Math.Max(0.001f, (max - min).Length() * 0.5f);
        }
    }
}

/// <summary>Built-in sample models so painting can be tried immediately.</summary>
public static class SampleMesh
{
    /// <summary>Cube with a cross-style UV atlas (each face its own island).</summary>
    public static PaintModel Cube()
    {
        // Face definitions: normal, and the 4 corners (CCW seen from outside).
        var faces = new (Vector3 Normal, Vector3[] Corners)[]
        {
            (Vector3.UnitZ,  new[] { V(-.5f,-.5f,.5f), V(.5f,-.5f,.5f), V(.5f,.5f,.5f), V(-.5f,.5f,.5f) }),   // front
            (-Vector3.UnitZ, new[] { V(.5f,-.5f,-.5f), V(-.5f,-.5f,-.5f), V(-.5f,.5f,-.5f), V(.5f,.5f,-.5f) }), // back
            (Vector3.UnitX,  new[] { V(.5f,-.5f,.5f), V(.5f,-.5f,-.5f), V(.5f,.5f,-.5f), V(.5f,.5f,.5f) }),   // right
            (-Vector3.UnitX, new[] { V(-.5f,-.5f,-.5f), V(-.5f,-.5f,.5f), V(-.5f,.5f,.5f), V(-.5f,.5f,-.5f) }), // left
            (Vector3.UnitY,  new[] { V(-.5f,.5f,.5f), V(.5f,.5f,.5f), V(.5f,.5f,-.5f), V(-.5f,.5f,-.5f) }),   // top
            (-Vector3.UnitY, new[] { V(-.5f,-.5f,-.5f), V(.5f,-.5f,-.5f), V(.5f,-.5f,.5f), V(-.5f,-.5f,.5f) }), // bottom
        };
        // Atlas cells in a 3x2 grid (u right, v up).
        var cells = new[] { (1, 1), (1, 0), (2, 1), (0, 1), (1, 2), (0, 0) };
        // Note: v cells above use rows of 1/3; rows 0..2 of a 3-row grid,
        // columns 0..2. Front/back/right/left/top/bottom.
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        for (var f = 0; f < faces.Length; f++)
        {
            var (normal, corners) = faces[f];
            var (cx, cy) = cells[f];
            // Small inset so neighbouring islands do not touch
            // (paint bleed margin, and islands stay separate).
            const float inset = 0.01f;
            var u0 = cx / 3f + inset; var u1 = (cx + 1) / 3f - inset;
            var v0 = cy / 3f + inset; var v1 = (cy + 1) / 3f - inset;
            var faceUvs = new[]
            {
                new Vector2(u0, v0), new Vector2(u1, v0),
                new Vector2(u1, v1), new Vector2(u0, v1),
            };
            foreach (var index in new[] { 0, 1, 2, 0, 2, 3 })
            {
                positions.Add(corners[index]);
                normals.Add(normal);
                uvs.Add(faceUvs[index]);
            }
        }
        var model = new PaintModel { Name = "サンプルキューブ" };
        model.Meshes.Add(new PaintMesh
        {
            Name = "Cube",
            Positions = positions.ToArray(),
            Normals = normals.ToArray(),
            Uvs = uvs.ToArray(),
            HasUv = true,
            ControlPointCount = 8,
        });
        return model;
    }

    /// <summary>UV sphere (equirectangular UVs).</summary>
    public static PaintModel Sphere(int segments = 48, int rings = 32)
    {
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var uvs = new List<Vector2>();
        Vector3 Point(int seg, int ring)
        {
            var theta = seg / (float)segments * MathF.Tau;
            var phi = ring / (float)rings * MathF.PI;
            return new Vector3(
                MathF.Sin(phi) * MathF.Sin(theta),
                MathF.Cos(phi),
                MathF.Sin(phi) * MathF.Cos(theta)) * 0.5f;
        }
        for (var ring = 0; ring < rings; ring++)
        for (var seg = 0; seg < segments; seg++)
        {
            var quad = new[]
            {
                (seg, ring), (seg + 1, ring), (seg + 1, ring + 1),
                (seg, ring), (seg + 1, ring + 1), (seg, ring + 1),
            };
            foreach (var (s, r) in quad)
            {
                var p = Point(s, r);
                positions.Add(p);
                normals.Add(Vector3.Normalize(p));
                uvs.Add(new Vector2(s / (float)segments, 1f - r / (float)rings));
            }
        }
        var model = new PaintModel { Name = "サンプルスフィア" };
        model.Meshes.Add(new PaintMesh
        {
            Name = "Sphere",
            Positions = positions.ToArray(),
            Normals = normals.ToArray(),
            Uvs = uvs.ToArray(),
            HasUv = true,
            ControlPointCount = (segments + 1) * (rings + 1),
        });
        return model;
    }

    private static Vector3 V(float x, float y, float z) => new(x, y, z);
}
