using System.Numerics;

namespace UVLivePainter.Core;

/// <summary>Result of a ray pick against the model.</summary>
public readonly record struct RayHit(
    int MeshIndex, int TriangleIndex, float Distance,
    Vector3 Point, Vector3 Normal, Vector2 Uv,
    float BaryU, float BaryV);

/// <summary>
/// Ray picking against all meshes (Möller–Trumbore) with a simple BVH
/// so hover painting stays responsive on dense models. UV and normal
/// are barycentrically interpolated from the triangle corners, which
/// is what makes seam-correct painting possible.
/// </summary>
public sealed class ModelPicker
{
    private readonly PaintModel _model;
    private readonly List<(int Mesh, int Tri, Vector3 Min, Vector3 Max, Vector3 Center)> _tris = new();
    private Node? _root;

    private sealed class Node
    {
        public Vector3 Min, Max;
        public Node? Left, Right;
        public int Start, Count; // leaf range into _order
    }

    private int[] _order = Array.Empty<int>();

    public ModelPicker(PaintModel model)
    {
        _model = model;
        for (var m = 0; m < model.Meshes.Count; m++)
        {
            var mesh = model.Meshes[m];
            for (var t = 0; t < mesh.TriangleCount; t++)
            {
                var a = mesh.Positions[t * 3];
                var b = mesh.Positions[t * 3 + 1];
                var c = mesh.Positions[t * 3 + 2];
                _tris.Add((m, t,
                    Vector3.Min(a, Vector3.Min(b, c)),
                    Vector3.Max(a, Vector3.Max(b, c)),
                    (a + b + c) / 3f));
            }
        }
        _order = Enumerable.Range(0, _tris.Count).ToArray();
        if (_tris.Count > 0) _root = Build(0, _tris.Count);
    }

    private Node Build(int start, int count)
    {
        var node = new Node { Start = start, Count = count };
        var min = new Vector3(float.MaxValue);
        var max = new Vector3(float.MinValue);
        var cMin = new Vector3(float.MaxValue);
        var cMax = new Vector3(float.MinValue);
        for (var i = start; i < start + count; i++)
        {
            var tri = _tris[_order[i]];
            min = Vector3.Min(min, tri.Min);
            max = Vector3.Max(max, tri.Max);
            cMin = Vector3.Min(cMin, tri.Center);
            cMax = Vector3.Max(cMax, tri.Center);
        }
        node.Min = min;
        node.Max = max;
        if (count <= 8) return node;
        var extent = cMax - cMin;
        var axis = extent.X >= extent.Y && extent.X >= extent.Z ? 0
            : extent.Y >= extent.Z ? 1 : 2;
        var mid = count / 2;
        Array.Sort(_order, start, count, Comparer<int>.Create((x, y) =>
            Component(_tris[x].Center, axis).CompareTo(Component(_tris[y].Center, axis))));
        node.Left = Build(start, mid);
        node.Right = Build(start + mid, count - mid);
        node.Count = 0;
        return node;
    }

    private static float Component(Vector3 v, int axis) =>
        axis == 0 ? v.X : axis == 1 ? v.Y : v.Z;

    public RayHit? Pick(Vector3 origin, Vector3 direction)
    {
        if (_root == null) return null;
        RayHit? best = null;
        var bestDistance = float.MaxValue;
        var stack = new Stack<Node>();
        stack.Push(_root);
        while (stack.Count > 0)
        {
            var node = stack.Pop();
            if (!RayBox(origin, direction, node.Min, node.Max, bestDistance))
                continue;
            if (node.Left != null)
            {
                stack.Push(node.Left);
                stack.Push(node.Right!);
                continue;
            }
            for (var i = node.Start; i < node.Start + node.Count; i++)
            {
                var (meshIndex, tri, _, _, _) = _tris[_order[i]];
                var mesh = _model.Meshes[meshIndex];
                if (Intersect(origin, direction,
                        mesh.Positions[tri * 3], mesh.Positions[tri * 3 + 1],
                        mesh.Positions[tri * 3 + 2],
                        out var distance, out var bu, out var bv) &&
                    distance < bestDistance)
                {
                    bestDistance = distance;
                    var bw = 1f - bu - bv;
                    var uv = mesh.Uvs[tri * 3] * bw +
                             mesh.Uvs[tri * 3 + 1] * bu +
                             mesh.Uvs[tri * 3 + 2] * bv;
                    var normal = mesh.Normals[tri * 3] * bw +
                                 mesh.Normals[tri * 3 + 1] * bu +
                                 mesh.Normals[tri * 3 + 2] * bv;
                    if (normal.LengthSquared() < 0.000001f)
                        normal = Vector3.Cross(
                            mesh.Positions[tri * 3 + 1] - mesh.Positions[tri * 3],
                            mesh.Positions[tri * 3 + 2] - mesh.Positions[tri * 3]);
                    best = new RayHit(meshIndex, tri, distance,
                        origin + direction * distance,
                        Vector3.Normalize(normal), uv, bu, bv);
                }
            }
        }
        return best;
    }

    private static bool RayBox(Vector3 origin, Vector3 direction,
        Vector3 min, Vector3 max, float maxDistance)
    {
        var tMin = 0f;
        var tMax = maxDistance;
        for (var axis = 0; axis < 3; axis++)
        {
            var o = Component(origin, axis);
            var d = Component(direction, axis);
            var lo = Component(min, axis);
            var hi = Component(max, axis);
            if (MathF.Abs(d) < 0.0000001f)
            {
                if (o < lo || o > hi) return false;
                continue;
            }
            var t1 = (lo - o) / d;
            var t2 = (hi - o) / d;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = Math.Max(tMin, t1);
            tMax = Math.Min(tMax, t2);
            if (tMin > tMax) return false;
        }
        return true;
    }

    /// <summary>Möller–Trumbore, double-sided (painting works from
    /// either side of a surface). bu/bv are the weights of corners B/C.</summary>
    public static bool Intersect(Vector3 origin, Vector3 direction,
        Vector3 a, Vector3 b, Vector3 c,
        out float distance, out float bu, out float bv)
    {
        distance = 0;
        bu = 0;
        bv = 0;
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(direction, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 0.0000001f) return false;
        var invDet = 1f / det;
        var t = origin - a;
        bu = Vector3.Dot(t, p) * invDet;
        if (bu < -0.0001f || bu > 1.0001f) return false;
        var q = Vector3.Cross(t, e1);
        bv = Vector3.Dot(direction, q) * invDet;
        if (bv < -0.0001f || bu + bv > 1.0001f) return false;
        distance = Vector3.Dot(e2, q) * invDet;
        return distance > 0.0001f;
    }

    /// <summary>World-space radius that a brush of the given pixel size
    /// covers at the hit triangle (from its UV density), for drawing
    /// the brush cursor ring on the model.</summary>
    public float BrushWorldRadius(RayHit hit, float brushSizePx, int textureSize)
    {
        var mesh = _model.Meshes[hit.MeshIndex];
        var t = hit.TriangleIndex * 3;
        var worldArea = Vector3.Cross(
            mesh.Positions[t + 1] - mesh.Positions[t],
            mesh.Positions[t + 2] - mesh.Positions[t]).Length() * 0.5f;
        var uvA = mesh.Uvs[t];
        var uvB = mesh.Uvs[t + 1];
        var uvC = mesh.Uvs[t + 2];
        var uvArea = MathF.Abs((uvB.X - uvA.X) * (uvC.Y - uvA.Y) -
                               (uvC.X - uvA.X) * (uvB.Y - uvA.Y)) * 0.5f;
        if (uvArea < 0.0000001f || textureSize <= 0)
            return _model.Radius * 0.05f;
        var worldPerTexel = MathF.Sqrt(worldArea / uvArea) / textureSize;
        return Math.Max(0.0001f, brushSizePx * 0.5f * worldPerTexel);
    }
}

/// <summary>UV island extraction: triangles connected through shared
/// UV edges (quantized endpoints) form one island, for the fill tool.</summary>
public static class UvIslands
{
    public static List<(Vector2 A, Vector2 B, Vector2 C)> IslandOf(
        PaintModel model, int meshIndex, int triangleIndex)
    {
        var mesh = model.Meshes[meshIndex];
        var edgeToTriangles = new Dictionary<((long, long), (long, long)), List<int>>();
        (long, long) Key(Vector2 uv) => (
            (long)Math.Round(uv.X * 100000), (long)Math.Round(uv.Y * 100000));
        for (var t = 0; t < mesh.TriangleCount; t++)
        {
            for (var e = 0; e < 3; e++)
            {
                var k1 = Key(mesh.Uvs[t * 3 + e]);
                var k2 = Key(mesh.Uvs[t * 3 + (e + 1) % 3]);
                var edge = k1.CompareTo(k2) <= 0 ? (k1, k2) : (k2, k1);
                if (!edgeToTriangles.TryGetValue(edge, out var list))
                    edgeToTriangles[edge] = list = new List<int>();
                list.Add(t);
            }
        }
        var visited = new HashSet<int> { triangleIndex };
        var queue = new Queue<int>();
        queue.Enqueue(triangleIndex);
        while (queue.Count > 0)
        {
            var t = queue.Dequeue();
            for (var e = 0; e < 3; e++)
            {
                var k1 = Key(mesh.Uvs[t * 3 + e]);
                var k2 = Key(mesh.Uvs[t * 3 + (e + 1) % 3]);
                var edge = k1.CompareTo(k2) <= 0 ? (k1, k2) : (k2, k1);
                if (!edgeToTriangles.TryGetValue(edge, out var neighbors)) continue;
                foreach (var neighbor in neighbors)
                    if (visited.Add(neighbor)) queue.Enqueue(neighbor);
            }
        }
        return visited.Select(t => (
            mesh.Uvs[t * 3], mesh.Uvs[t * 3 + 1], mesh.Uvs[t * 3 + 2])).ToList();
    }

    /// <summary>All UV triangles of the model (wireframe overlay).</summary>
    public static IEnumerable<(Vector2 A, Vector2 B, Vector2 C)> AllTriangles(PaintModel model)
    {
        foreach (var mesh in model.Meshes)
        {
            if (!mesh.HasUv) continue;
            for (var t = 0; t < mesh.TriangleCount; t++)
                yield return (mesh.Uvs[t * 3], mesh.Uvs[t * 3 + 1], mesh.Uvs[t * 3 + 2]);
        }
    }
}

/// <summary>
/// Orbit camera (yaw/pitch/distance around a target), left-handed
/// view/projection for Direct3D, row-vector convention. The same math
/// produces screen rays for picking, so render and pick always agree.
/// </summary>
public sealed class OrbitCamera
{
    public double YawDeg { get; set; } = 35;
    public double PitchDeg { get; set; } = 22;
    public double Distance { get; set; } = 3;
    public Vector3 Target { get; set; } = Vector3.Zero;
    public float FovYDeg { get; set; } = 45;

    public Vector3 Eye
    {
        get
        {
            var yaw = YawDeg * Math.PI / 180.0;
            var pitch = Math.Clamp(PitchDeg, -89, 89) * Math.PI / 180.0;
            var offset = new Vector3(
                (float)(Math.Sin(yaw) * Math.Cos(pitch)),
                (float)Math.Sin(pitch),
                (float)(Math.Cos(yaw) * Math.Cos(pitch))) * (float)Distance;
            return Target + offset;
        }
    }

    public Vector3 Forward => Vector3.Normalize(Target - Eye);

    public Vector3 Right
    {
        get
        {
            var yaw = YawDeg * Math.PI / 180.0;
            return new Vector3((float)Math.Cos(yaw), 0, (float)-Math.Sin(yaw));
        }
    }

    public Vector3 Up => Vector3.Cross(Right, Forward);

    public void Frame(PaintModel model)
    {
        Target = model.Center;
        var halfFov = FovYDeg * 0.5 * Math.PI / 180.0;
        Distance = Math.Max(0.01, model.Radius / Math.Tan(halfFov) * 1.15);
    }

    public void Orbit(double dxPixels, double dyPixels)
    {
        YawDeg -= dxPixels * 0.4;
        PitchDeg = Math.Clamp(PitchDeg + dyPixels * 0.4, -89, 89);
    }

    public void Pan(double dxPixels, double dyPixels, double viewportHeight)
    {
        var worldPerPixel = 2.0 * Distance *
            Math.Tan(FovYDeg * 0.5 * Math.PI / 180.0) / Math.Max(1, viewportHeight);
        Target -= Right * (float)(dxPixels * worldPerPixel);
        Target += Up * (float)(dyPixels * worldPerPixel);
    }

    public void Zoom(double wheelDelta)
    {
        Distance = Math.Clamp(Distance * Math.Pow(0.999, wheelDelta), 0.01, 10000);
    }

    public Matrix4x4 ViewProjection(double width, double height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        var aspect = (float)(width / height);
        var eye = Eye;
        var right = Right;
        var up = Up;
        var forward = Forward;
        var view = new Matrix4x4(
            right.X, up.X, forward.X, 0,
            right.Y, up.Y, forward.Y, 0,
            right.Z, up.Z, forward.Z, 0,
            -Vector3.Dot(eye, right), -Vector3.Dot(eye, up),
            -Vector3.Dot(eye, forward), 1);
        var near = Math.Max(0.001f, (float)Distance * 0.01f);
        var far = (float)Distance * 100f + 100f;
        var yScale = 1f / MathF.Tan(FovYDeg * MathF.PI / 360f);
        var xScale = yScale / aspect;
        var projection = new Matrix4x4(
            xScale, 0, 0, 0,
            0, yScale, 0, 0,
            0, 0, far / (far - near), 1,
            0, 0, -near * far / (far - near), 0);
        return view * projection;
    }

    /// <summary>Ray through a viewport pixel (origin at the eye).</summary>
    public (Vector3 Origin, Vector3 Direction) ScreenRay(
        double x, double y, double width, double height)
    {
        var focal = height * 0.5 / Math.Tan(FovYDeg * 0.5 * Math.PI / 180.0);
        var viewX = (x - width / 2) / focal;
        var viewY = -(y - height / 2) / focal;
        var direction = Vector3.Normalize(
            Right * (float)viewX + Up * (float)viewY + Forward);
        return (Eye, direction);
    }
}
