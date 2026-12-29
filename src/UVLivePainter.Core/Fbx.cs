using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace UVLivePainter.Core;

/// <summary>
/// FBX import (binary versions 7100-7700 and ASCII), adapted from
/// AITool 3DModeling's importer. Differences for painting:
/// - UVs and normals are kept per polygon corner (UV seams survive),
/// - node world transforms are baked into the vertices,
/// - meshes without a UV layer are reported as warnings.
/// Coordinates are kept in FBX space (Y-up assumed; Z-up files are
/// rotated to Y-up). UnitScaleFactor converts to meters.
/// </summary>
public static class Fbx
{
    internal sealed class Node
    {
        public string Name { get; }
        public List<object> Props { get; } = new();
        public List<Node> Children { get; } = new();
        public Node(string name) => Name = name;
        public Node? Find(string name) => Children.FirstOrDefault(c => c.Name == name);
        public IEnumerable<Node> FindAll(string name) =>
            Children.Where(c => c.Name == name);
    }

    public static PaintModel Load(byte[] data, string name = "Model")
    {
        // Magic: "Kaydara FBX Binary  " (20 chars) + 0x00 0x1A 0x00 + version.
        var isBinary = data.Length >= 27 &&
            Encoding.ASCII.GetString(data, 0, 20) == "Kaydara FBX Binary  " &&
            data[20] == 0 && data[21] == 0x1A;
        var roots = isBinary
            ? ParseBinary(data)
            : ParseAscii(Encoding.UTF8.GetString(data));
        return FromTree(roots, name);
    }

    public static PaintModel LoadFile(string path) =>
        Load(File.ReadAllBytes(path), Path.GetFileNameWithoutExtension(path));

    // ---------- scene extraction ----------

    private static PaintModel FromTree(List<Node> roots, string name)
    {
        var model = new PaintModel { Name = name };
        var unitScale = 0.01; // FBX default: centimeters
        var upAxis = 1;       // 1 = Y-up (FBX default)
        var globalProps = roots.FirstOrDefault(n => n.Name == "GlobalSettings")
            ?.Find("Properties70");
        if (globalProps != null)
        {
            foreach (var p in globalProps.FindAll("P"))
            {
                switch (PropString(p, 0))
                {
                    case "UnitScaleFactor" when p.Props.Count > 4:
                        unitScale = ToDouble(p.Props[4]) / 100.0;
                        break;
                    case "UpAxis" when p.Props.Count > 4:
                        upAxis = (int)ToDouble(p.Props[4]);
                        break;
                }
            }
        }

        var objects = roots.FirstOrDefault(n => n.Name == "Objects");
        if (objects == null)
        {
            model.Warnings.Add("FBXにObjectsがありません。");
            return model;
        }

        var geometries = new Dictionary<long, Node>();
        var models = new Dictionary<long, Node>();
        foreach (var child in objects.Children)
        {
            if (child.Props.Count == 0) continue;
            var id = ToLong(child.Props[0]);
            switch (child.Name)
            {
                case "Geometry": geometries[id] = child; break;
                case "Model": models[id] = child; break;
            }
        }

        var geometryOfModel = new Dictionary<long, long>();
        var parentOfModel = new Dictionary<long, long>();
        var connections = roots.FirstOrDefault(n => n.Name == "Connections");
        if (connections != null)
        {
            foreach (var c in connections.FindAll("C"))
            {
                if (c.Props.Count < 3) continue;
                var childId = ToLong(c.Props[1]);
                var parentId = ToLong(c.Props[2]);
                if (geometries.ContainsKey(childId) && models.ContainsKey(parentId))
                    geometryOfModel[parentId] = childId;
                else if (models.ContainsKey(childId) && models.ContainsKey(parentId))
                    parentOfModel[childId] = parentId;
            }
        }

        var usedGeometries = new HashSet<long>();
        foreach (var (modelId, modelNode) in models)
        {
            if (!geometryOfModel.TryGetValue(modelId, out var geometryId)) continue;
            usedGeometries.Add(geometryId);
            var world = ModelWorldMatrix(modelId, models, parentOfModel);
            var mesh = ExtractMesh(geometries[geometryId], world, unitScale, upAxis);
            mesh.Name = ObjectName(modelNode, "Mesh");
            AddMesh(model, mesh);
        }
        // Geometries with no Model (some exporters) are still paintable.
        foreach (var (geometryId, geometry) in geometries)
        {
            if (usedGeometries.Contains(geometryId)) continue;
            var mesh = ExtractMesh(geometry, Matrix4x4.Identity, unitScale, upAxis);
            mesh.Name = ObjectName(geometry, "Mesh");
            if (mesh.TriangleCount > 0) AddMesh(model, mesh);
        }

        if (model.Meshes.Count == 0)
            model.Warnings.Add("メッシュが見つかりませんでした。");
        return model;
    }

    private static void AddMesh(PaintModel model, PaintMesh mesh)
    {
        if (mesh.TriangleCount == 0) return;
        if (!mesh.HasUv)
            model.Warnings.Add($"メッシュ「{mesh.Name}」にUVがありません（ペイント不可）。");
        model.Meshes.Add(mesh);
    }

    private static PaintMesh ExtractMesh(Node geometry, Matrix4x4 world,
        double unitScale, int upAxis)
    {
        var vertexData = ToDoubleArray(geometry.Find("Vertices"));
        var controlPoints = new List<Vector3>();
        for (var i = 0; i + 2 < vertexData.Length; i += 3)
        {
            var point = Vector3.Transform(new Vector3(
                (float)vertexData[i], (float)vertexData[i + 1],
                (float)vertexData[i + 2]), world) * (float)unitScale;
            if (upAxis == 2) point = new Vector3(point.X, point.Z, -point.Y);
            controlPoints.Add(point);
        }

        // Polygon corners in order; negative index ends a polygon (~i).
        var polygons = new List<int[]>();
        var cornerOrder = new List<int>(); // control point per polygon-vertex
        var current = new List<int>();
        foreach (var raw in ToIntArray(geometry.Find("PolygonVertexIndex")))
        {
            var index = raw < 0 ? ~raw : raw;
            current.Add(index);
            cornerOrder.Add(index);
            if (raw < 0)
            {
                if (current.Count >= 3) polygons.Add(current.ToArray());
                current.Clear();
            }
        }

        var uvs = ExtractLayerVectors2(geometry, "LayerElementUV", "UV", "UVIndex",
            cornerOrder, controlPoints.Count);
        var normals = ExtractLayerVectors3(geometry, "LayerElementNormal", "Normals",
            "NormalsIndex", cornerOrder, controlPoints.Count);
        if (normals != null)
        {
            // Rotate normals by the world matrix (uniform scale assumed).
            var normalMatrix = Matrix4x4.Transpose(InvertOrIdentity(world));
            for (var i = 0; i < normals.Length; i++)
            {
                var n = Vector3.TransformNormal(normals[i], normalMatrix);
                if (upAxis == 2) n = new Vector3(n.X, n.Z, -n.Y);
                normals[i] = n.LengthSquared() > 0.000001f
                    ? Vector3.Normalize(n) : Vector3.UnitY;
            }
        }

        var positions = new List<Vector3>();
        var outNormals = new List<Vector3>();
        var outUvs = new List<Vector2>();
        var cornerBase = 0;
        foreach (var polygon in polygons)
        {
            // Fan triangulation, keeping per-corner attributes.
            for (var i = 1; i + 1 < polygon.Length; i++)
            {
                foreach (var corner in new[] { 0, i, i + 1 })
                {
                    var controlPoint = polygon[corner];
                    positions.Add(controlPoint >= 0 && controlPoint < controlPoints.Count
                        ? controlPoints[controlPoint] : Vector3.Zero);
                    outUvs.Add(uvs != null && cornerBase + corner < uvs.Length
                        ? uvs[cornerBase + corner] : Vector2.Zero);
                    outNormals.Add(normals != null && cornerBase + corner < normals.Length
                        ? normals[cornerBase + corner] : Vector3.Zero);
                }
            }
            cornerBase += polygon.Length;
        }
        if (normals == null) ComputeSmoothNormals(positions, outNormals);

        return new PaintMesh
        {
            Positions = positions.ToArray(),
            Normals = outNormals.ToArray(),
            Uvs = outUvs.ToArray(),
            HasUv = uvs != null,
            ControlPointCount = controlPoints.Count,
        };
    }

    private static void ComputeSmoothNormals(List<Vector3> positions,
        List<Vector3> normals)
    {
        // Average face normals per coincident position.
        var sums = new Dictionary<Vector3, Vector3>();
        for (var t = 0; t + 2 < positions.Count; t += 3)
        {
            var face = Vector3.Cross(positions[t + 1] - positions[t],
                positions[t + 2] - positions[t]);
            for (var i = 0; i < 3; i++)
                sums[positions[t + i]] = sums.GetValueOrDefault(positions[t + i]) + face;
        }
        for (var i = 0; i < positions.Count; i++)
        {
            var sum = sums.GetValueOrDefault(positions[i]);
            normals[i] = sum.LengthSquared() > 0.000001f
                ? Vector3.Normalize(sum) : Vector3.UnitY;
        }
    }

    /// <summary>Reads a LayerElement* into one value per polygon-vertex,
    /// honoring MappingInformationType / ReferenceInformationType.</summary>
    private static Vector2[]? ExtractLayerVectors2(Node geometry, string layerName,
        string dataName, string indexName, List<int> cornerOrder, int controlPointCount)
    {
        var layer = geometry.Find(layerName);
        if (layer == null) return null;
        var data = ToDoubleArray(layer.Find(dataName));
        if (data.Length < 2) return null;
        Vector2 At(int n) => n * 2 + 1 < data.Length && n >= 0
            ? new Vector2((float)data[n * 2], (float)data[n * 2 + 1])
            : Vector2.Zero;
        return MapLayer(layer, indexName, cornerOrder, controlPointCount, At);
    }

    private static Vector3[]? ExtractLayerVectors3(Node geometry, string layerName,
        string dataName, string indexName, List<int> cornerOrder, int controlPointCount)
    {
        var layer = geometry.Find(layerName);
        if (layer == null) return null;
        var data = ToDoubleArray(layer.Find(dataName));
        if (data.Length < 3) return null;
        Vector3 At(int n) => n * 3 + 2 < data.Length && n >= 0
            ? new Vector3((float)data[n * 3], (float)data[n * 3 + 1], (float)data[n * 3 + 2])
            : Vector3.Zero;
        return MapLayer(layer, indexName, cornerOrder, controlPointCount, At);
    }

    private static T[] MapLayer<T>(Node layer, string indexName,
        List<int> cornerOrder, int controlPointCount, Func<int, T> at)
    {
        var mapping = PropString(layer.Find("MappingInformationType"), 0);
        var reference = PropString(layer.Find("ReferenceInformationType"), 0);
        var index = ToIntArray(layer.Find(indexName));
        var result = new T[cornerOrder.Count];
        for (var i = 0; i < cornerOrder.Count; i++)
        {
            var source = mapping == "ByControlPoint" ? cornerOrder[i] : i;
            var n = reference == "IndexToDirect" && source < index.Length
                ? index[source] : source;
            result[i] = at(n);
        }
        _ = controlPointCount;
        return result;
    }

    // ---------- transforms ----------

    private static (Vector3 Position, Vector3 Rotation, Vector3 Scale)
        ModelTransform(Node model)
    {
        var position = Vector3.Zero;
        var rotation = Vector3.Zero;
        var scale = Vector3.One;
        var props = model.Find("Properties70");
        if (props != null)
        {
            foreach (var p in props.FindAll("P"))
            {
                if (p.Props.Count < 7) continue;
                var value = new Vector3(
                    (float)ToDouble(p.Props[4]),
                    (float)ToDouble(p.Props[5]),
                    (float)ToDouble(p.Props[6]));
                switch (PropString(p, 0))
                {
                    case "Lcl Translation": position = value; break;
                    case "Lcl Rotation": rotation = value; break;
                    case "Lcl Scaling": scale = value; break;
                }
            }
        }
        return (position, rotation, scale);
    }

    /// <summary>FBX-space world matrix (row-vector convention).
    /// Rotation order XYZ as in FBX's default; pre/post-rotation and
    /// pivot offsets are not applied (note in README).</summary>
    private static Matrix4x4 ModelWorldMatrix(long modelId,
        Dictionary<long, Node> models, Dictionary<long, long> parentOfModel)
    {
        var chain = new List<Node>();
        var current = modelId;
        var guard = 0;
        while (models.TryGetValue(current, out var node) && guard++ < 64)
        {
            chain.Add(node);
            if (!parentOfModel.TryGetValue(current, out var parent)) break;
            current = parent;
        }
        var matrix = Matrix4x4.Identity;
        foreach (var node in chain) // child first, then ancestors
        {
            var (position, rotation, scale) = ModelTransform(node);
            var rad = rotation * (MathF.PI / 180f);
            var local = Matrix4x4.CreateScale(scale)
                * Matrix4x4.CreateRotationX(rad.X)
                * Matrix4x4.CreateRotationY(rad.Y)
                * Matrix4x4.CreateRotationZ(rad.Z)
                * Matrix4x4.CreateTranslation(position);
            matrix *= local;
        }
        return matrix;
    }

    private static Matrix4x4 InvertOrIdentity(Matrix4x4 m) =>
        Matrix4x4.Invert(m, out var inverted) ? inverted : Matrix4x4.Identity;

    // ---------- property helpers ----------

    private static string ObjectName(Node node, string fallback)
    {
        if (node.Props.Count < 2 || node.Props[1] is not string raw) return fallback;
        var name = raw;
        var separator = name.IndexOf("::", StringComparison.Ordinal);
        if (separator >= 0) name = name[(separator + 2)..];
        var nullIndex = name.IndexOf('\0');
        if (nullIndex >= 0) name = name[..nullIndex];
        return string.IsNullOrWhiteSpace(name) ? fallback : name;
    }

    private static string PropString(Node? node, int index) =>
        node != null && index < node.Props.Count && node.Props[index] is string s ? s : "";

    private static long ToLong(object value) => value switch
    {
        long l => l,
        int i => i,
        double d => (long)d,
        _ => 0,
    };

    private static double ToDouble(object value) => value switch
    {
        double d => d,
        float f => f,
        long l => l,
        int i => i,
        _ => 0,
    };

    private static double[] ToDoubleArray(Node? node)
    {
        if (node == null || node.Props.Count == 0) return Array.Empty<double>();
        return node.Props[0] switch
        {
            double[] d => d,
            float[] f => f.Select(v => (double)v).ToArray(),
            int[] i => i.Select(v => (double)v).ToArray(),
            long[] l => l.Select(v => (double)v).ToArray(),
            _ => Array.Empty<double>(),
        };
    }

    private static int[] ToIntArray(Node? node)
    {
        if (node == null || node.Props.Count == 0) return Array.Empty<int>();
        return node.Props[0] switch
        {
            int[] i => i,
            long[] l => l.Select(v => (int)v).ToArray(),
            double[] d => d.Select(v => (int)v).ToArray(),
            _ => Array.Empty<int>(),
        };
    }

    // ---------- binary parser ----------

    private static List<Node> ParseBinary(byte[] data)
    {
        if (data.Length < 27) throw new InvalidDataException("FBXファイルが短すぎます。");
        var version = BitConverter.ToUInt32(data, 23);
        var wide = version >= 7500;
        var offset = 27;
        var roots = new List<Node>();
        while (offset < data.Length)
        {
            var node = ReadBinaryNode(data, ref offset, wide);
            if (node == null) break; // null record: end of top level
            roots.Add(node);
        }
        return roots;
    }

    private static Node? ReadBinaryNode(byte[] data, ref int offset, bool wide)
    {
        var headerSize = wide ? 25 : 13;
        if (offset + headerSize > data.Length) return null;
        long endOffset, propertyCount, propertyLength;
        if (wide)
        {
            endOffset = (long)BitConverter.ToUInt64(data, offset);
            propertyCount = (long)BitConverter.ToUInt64(data, offset + 8);
            propertyLength = (long)BitConverter.ToUInt64(data, offset + 16);
            offset += 24;
        }
        else
        {
            endOffset = BitConverter.ToUInt32(data, offset);
            propertyCount = BitConverter.ToUInt32(data, offset + 4);
            propertyLength = BitConverter.ToUInt32(data, offset + 8);
            offset += 12;
        }
        var nameLength = data[offset++];
        if (endOffset == 0) return null; // null record
        var name = Encoding.UTF8.GetString(data, offset, nameLength);
        offset += nameLength;
        var node = new Node(name);
        var propsEnd = offset + propertyLength;
        for (var i = 0; i < propertyCount; i++)
            node.Props.Add(ReadBinaryProperty(data, ref offset));
        offset = (int)propsEnd;

        while (offset < endOffset)
        {
            var child = ReadBinaryNode(data, ref offset, wide);
            if (child == null) break;
            node.Children.Add(child);
        }
        offset = (int)endOffset;
        return node;
    }

    private static object ReadBinaryProperty(byte[] data, ref int offset)
    {
        var type = (char)data[offset++];
        switch (type)
        {
            case 'Y':
                var shortValue = BitConverter.ToInt16(data, offset);
                offset += 2;
                return (int)shortValue;
            case 'C':
                return data[offset++] != 0;
            case 'I':
                var intValue = BitConverter.ToInt32(data, offset);
                offset += 4;
                return intValue;
            case 'F':
                var floatValue = BitConverter.ToSingle(data, offset);
                offset += 4;
                return floatValue;
            case 'D':
                var doubleValue = BitConverter.ToDouble(data, offset);
                offset += 8;
                return doubleValue;
            case 'L':
                var longValue = BitConverter.ToInt64(data, offset);
                offset += 8;
                return longValue;
            case 'S':
            case 'R':
            {
                var length = BitConverter.ToUInt32(data, offset);
                offset += 4;
                var bytes = data.AsSpan(offset, (int)length).ToArray();
                offset += (int)length;
                return type == 'S' ? Encoding.UTF8.GetString(bytes) : bytes;
            }
            case 'f':
            case 'd':
            case 'l':
            case 'i':
            case 'b':
            {
                var count = BitConverter.ToUInt32(data, offset);
                var encoding = BitConverter.ToUInt32(data, offset + 4);
                var byteLength = BitConverter.ToUInt32(data, offset + 8);
                offset += 12;
                var raw = data.AsSpan(offset, (int)byteLength).ToArray();
                offset += (int)byteLength;
                if (encoding == 1) raw = Inflate(raw);
                return type switch
                {
                    'f' => ReadArray(raw, count, 4, (b, o) => BitConverter.ToSingle(b, o)),
                    'd' => ReadArray(raw, count, 8, (b, o) => BitConverter.ToDouble(b, o)),
                    'l' => ReadArray(raw, count, 8, (b, o) => BitConverter.ToInt64(b, o)),
                    'i' => ReadArray(raw, count, 4, (b, o) => BitConverter.ToInt32(b, o)),
                    _ => ReadArray(raw, count, 1, (b, o) => b[o] != 0 ? 1 : 0),
                };
            }
            default:
                throw new InvalidDataException($"未知のFBXプロパティ型です: {type}");
        }
    }

    private static T[] ReadArray<T>(byte[] raw, uint count, int elementSize,
        Func<byte[], int, T> read)
    {
        var result = new T[count];
        for (var i = 0; i < count; i++)
            result[i] = read(raw, i * elementSize);
        return result;
    }

    private static byte[] Inflate(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var zlib = new ZLibStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        zlib.CopyTo(output);
        return output.ToArray();
    }

    // ---------- ASCII parser ----------

    private readonly record struct Token(string Text, int Line, bool IsString);

    private static List<Node> ParseAscii(string text)
    {
        var tokens = Tokenize(text);
        var position = 0;
        var roots = new List<Node>();
        while (position < tokens.Count)
        {
            var node = ParseAsciiNode(tokens, ref position);
            if (node != null) roots.Add(node);
        }
        return roots;
    }

    private static Node? ParseAsciiNode(List<Token> tokens, ref int position)
    {
        if (position >= tokens.Count) return null;
        if (tokens[position].Text == "}")
        {
            position++;
            return null;
        }
        var nameToken = tokens[position++];
        var node = new Node(nameToken.Text);
        if (position < tokens.Count && tokens[position].Text == ":") position++;

        if (node.Name == "a")
        {
            // Array values may span lines until the closing brace.
            var values = new List<object>();
            while (position < tokens.Count && tokens[position].Text != "}")
            {
                var token = tokens[position++];
                if (token.Text != ",") values.Add(ParseScalar(token));
            }
            node.Props.Add(ToTypedArray(values));
            return node;
        }

        // Properties live on the same line as the node name.
        var skipNext = false; // the count after '*' in array nodes
        while (position < tokens.Count)
        {
            var token = tokens[position];
            if (token.Text == "{")
            {
                position++;
                while (position < tokens.Count && tokens[position].Text != "}")
                {
                    var child = ParseAsciiNode(tokens, ref position);
                    if (child == null) break;
                    if (child.Name == "a" && child.Props.Count > 0)
                        node.Props.Add(child.Props[0]);
                    else
                        node.Children.Add(child);
                }
                if (position < tokens.Count && tokens[position].Text == "}") position++;
                break;
            }
            if (token.Line != nameToken.Line || token.Text == "}") break;
            position++;
            if (token.Text == "*") { skipNext = true; continue; }
            if (token.Text == ",") continue;
            if (skipNext) { skipNext = false; continue; }
            node.Props.Add(ParseScalar(token));
        }
        return node;
    }

    private static object ToTypedArray(List<object> values)
    {
        if (values.All(v => v is long))
        {
            if (values.All(v => (long)v is >= int.MinValue and <= int.MaxValue))
                return values.Select(v => (int)(long)v).ToArray();
            return values.Select(v => (long)v).ToArray();
        }
        return values.Select(v => v switch
        {
            double d => d,
            long l => (double)l,
            _ => 0.0,
        }).ToArray();
    }

    private static object ParseScalar(Token token)
    {
        if (token.IsString) return token.Text;
        if (long.TryParse(token.Text, NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var integer))
            return integer;
        if (double.TryParse(token.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var number))
            return number;
        return token.Text;
    }

    private static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var line = 0;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == ';')
            {
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c is '{' or '}' or ':' or ',' or '*')
            {
                tokens.Add(new Token(c.ToString(), line, false));
                i++;
                continue;
            }
            if (c == '"')
            {
                i++;
                var sb = new StringBuilder();
                while (i < text.Length && text[i] != '"')
                {
                    if (text[i] == '\\' && i + 1 < text.Length) i++;
                    sb.Append(text[i]);
                    i++;
                }
                i++; // closing quote
                tokens.Add(new Token(sb.ToString(), line, true));
                continue;
            }
            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) &&
                   text[i] is not ('{' or '}' or ':' or ',' or '*' or ';' or '"'))
                i++;
            tokens.Add(new Token(text[start..i], line, false));
        }
        return tokens;
    }
}
