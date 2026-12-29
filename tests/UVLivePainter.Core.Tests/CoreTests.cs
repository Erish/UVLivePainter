using System.IO.Compression;
using System.Numerics;
using System.Text;
using UVLivePainter.Core;
using Xunit;

namespace UVLivePainter.Core.Tests;

public class TextureBitmapTests
{
    [Fact]
    public void UvToPixel_FlipsV()
    {
        var bitmap = new TextureBitmap(100, 100, Rgba.White);
        // FBX UV (0,0) = bottom-left of image = last pixel row.
        Assert.Equal(new Vector2(-0.5f, 99.5f), bitmap.UvToPixel(new Vector2(0, 0)));
        Assert.Equal(new Vector2(99.5f, -0.5f), bitmap.UvToPixel(new Vector2(1, 1)));
        // Center of the top-left texel is uv (0.005, 0.995).
        var uv = bitmap.PixelToUv(0, 0);
        Assert.Equal(0.005f, uv.X, 3);
        Assert.Equal(0.995f, uv.Y, 3);
    }

    [Fact]
    public void StampUv_TopOfModelPaintsTopRows()
    {
        var bitmap = new TextureBitmap(64, 64, Rgba.White);
        var brush = new BrushSettings(new Rgba(255, 0, 0, 255), 8, 1f, 1f, false);
        bitmap.StampUv(null, new Vector2(0.5f, 0.95f), brush); // near v=1 (top)
        Assert.Equal(255, bitmap.GetPixel(32, 3).R);
        Assert.Equal(0, bitmap.GetPixel(32, 3).G);
        Assert.Equal(255, bitmap.GetPixel(32, 60).G); // bottom untouched
    }

    [Fact]
    public void Stamp_SoftEdgeFallsOff()
    {
        var bitmap = new TextureBitmap(64, 64, Rgba.White);
        var brush = new BrushSettings(new Rgba(0, 0, 0, 255), 20, 1f, 0f, false);
        bitmap.Stamp(32, 32, brush);
        Assert.True(bitmap.GetPixel(32, 32).R < 40);   // center dark
        Assert.True(bitmap.GetPixel(40, 32).R > 150);  // near rim light
        Assert.Equal(255, bitmap.GetPixel(50, 32).R);   // outside untouched
    }

    [Fact]
    public void Stroke_OpacityDoesNotBuildUpWithinStroke()
    {
        var bitmap = new TextureBitmap(64, 64, Rgba.White);
        var brush = new BrushSettings(new Rgba(0, 0, 0, 255), 16, 0.5f, 1f, false);
        bitmap.BeginStroke();
        for (var i = 0; i < 10; i++) bitmap.Stamp(32, 32, brush);
        bitmap.EndStroke();
        // 50% black over white stays ~50% gray, not near black.
        Assert.InRange(bitmap.GetPixel(32, 32).R, 110, 145);
        // A second stroke does build up.
        bitmap.BeginStroke();
        bitmap.Stamp(32, 32, brush);
        bitmap.EndStroke();
        Assert.InRange(bitmap.GetPixel(32, 32).R, 45, 80);
    }

    [Fact]
    public void Erase_ReducesAlpha()
    {
        var bitmap = new TextureBitmap(32, 32, new Rgba(255, 0, 0, 255));
        var brush = new BrushSettings(Rgba.Black, 16, 1f, 1f, Erase: true);
        bitmap.Stamp(16, 16, brush);
        Assert.Equal(0, bitmap.GetPixel(16, 16).A);
        Assert.Equal(255, bitmap.GetPixel(0, 0).A);
    }

    [Fact]
    public void StampSegment_NoGapsOnFastDrag()
    {
        var bitmap = new TextureBitmap(256, 64, Rgba.White);
        var brush = new BrushSettings(new Rgba(0, 0, 0, 255), 10, 1f, 1f, false);
        bitmap.StampSegment(new Vector2(10, 32), new Vector2(240, 32), brush);
        for (var x = 15; x < 235; x += 5)
            Assert.True(bitmap.GetPixel(x, 32).R < 60, $"gap at x={x}");
    }

    [Fact]
    public void StampUv_SeamJumpDoesNotSmear()
    {
        var bitmap = new TextureBitmap(128, 128, Rgba.White);
        var brush = new BrushSettings(new Rgba(0, 0, 0, 255), 6, 1f, 1f, false);
        bitmap.StampUv(new Vector2(0.05f, 0.5f), new Vector2(0.95f, 0.5f), brush);
        Assert.Equal(255, bitmap.GetPixel(64, 64).R); // middle untouched
        Assert.True(bitmap.GetPixel(121, 64).R < 60); // endpoint painted
    }

    [Fact]
    public void FillUvTriangles_FillsIslandOnly()
    {
        var bitmap = new TextureBitmap(64, 64, Rgba.White);
        var triangles = new List<(Vector2, Vector2, Vector2)>
        {
            (new Vector2(0, 0), new Vector2(0.5f, 0), new Vector2(0.5f, 0.5f)),
            (new Vector2(0, 0), new Vector2(0.5f, 0.5f), new Vector2(0, 0.5f)),
        };
        bitmap.FillUvTriangles(triangles, new Rgba(0, 0, 255, 255), 1f);
        // Island is the bottom-left quadrant in UV = bottom-left pixels.
        Assert.Equal(255, bitmap.GetPixel(8, 56).B);
        Assert.Equal(0, bitmap.GetPixel(8, 56).R);
        Assert.Equal(255, bitmap.GetPixel(56, 8).R); // opposite corner white
    }

    [Fact]
    public void DirtyRect_TracksStamps()
    {
        var bitmap = new TextureBitmap(128, 128, Rgba.White);
        bitmap.ClearDirty();
        Assert.False(bitmap.IsDirty);
        bitmap.Stamp(20, 20, new BrushSettings(Rgba.Black, 10, 1f, 1f, false));
        Assert.True(bitmap.IsDirty);
        Assert.True(bitmap.DirtyRect.X <= 20 && bitmap.DirtyRect.Right >= 20);
        Assert.True(bitmap.DirtyRect.Width < 40);
    }
}

public class HistoryTests
{
    [Fact]
    public void UndoRedo_RoundTrip()
    {
        var bitmap = new TextureBitmap(256, 256, Rgba.White);
        var history = new TextureHistory();
        var brush = new BrushSettings(new Rgba(255, 0, 0, 255), 40, 1f, 1f, false);

        history.BeginStroke(bitmap);
        history.Capture(new RectInt(80, 80, 100, 100));
        bitmap.BeginStroke();
        bitmap.Stamp(128, 128, brush);
        bitmap.EndStroke();
        history.EndStroke();
        Assert.Equal(0, bitmap.GetPixel(128, 128).G);

        Assert.True(history.Undo(bitmap));
        Assert.Equal(255, bitmap.GetPixel(128, 128).G);
        Assert.True(history.CanRedo);

        Assert.True(history.Redo(bitmap));
        Assert.Equal(0, bitmap.GetPixel(128, 128).G);
    }

    [Fact]
    public void Undo_EmptyHistoryReturnsFalse()
    {
        var bitmap = new TextureBitmap(16, 16, Rgba.White);
        Assert.False(new TextureHistory().Undo(bitmap));
    }
}

public class PickingTests
{
    [Fact]
    public void Pick_CubeFrontFaceUv()
    {
        var model = SampleMesh.Cube();
        var picker = new ModelPicker(model);
        // Ray from +Z toward the front face center.
        var hit = picker.Pick(new Vector3(0, 0, 5), -Vector3.UnitZ);
        Assert.NotNull(hit);
        Assert.Equal(0.5f, hit!.Value.Point.Z, 3);
        // Front face atlas cell is column 1, row 1 of a 3x3 grid.
        Assert.InRange(hit.Value.Uv.X, 1f / 3, 2f / 3);
        Assert.InRange(hit.Value.Uv.Y, 1f / 3, 2f / 3);
        Assert.Equal(0.5f, hit.Value.Uv.X, 2);
        Assert.Equal(0.5f, hit.Value.Uv.Y, 2);
    }

    [Fact]
    public void Pick_MissReturnsNull()
    {
        var picker = new ModelPicker(SampleMesh.Cube());
        Assert.Null(picker.Pick(new Vector3(5, 5, 5), Vector3.UnitY));
    }

    [Fact]
    public void Pick_BvhMatchesBruteForceOnSphere()
    {
        var model = SampleMesh.Sphere(32, 24);
        var picker = new ModelPicker(model);
        var random = new Random(42);
        for (var i = 0; i < 200; i++)
        {
            var origin = new Vector3(
                (float)(random.NextDouble() * 4 - 2),
                (float)(random.NextDouble() * 4 - 2), 5);
            var direction = Vector3.Normalize(-origin + new Vector3(
                (float)(random.NextDouble() - 0.5),
                (float)(random.NextDouble() - 0.5), 0));
            var hit = picker.Pick(origin, direction);
            // Brute force nearest.
            float? best = null;
            var mesh = model.Meshes[0];
            for (var t = 0; t < mesh.TriangleCount; t++)
            {
                if (ModelPicker.Intersect(origin, direction,
                        mesh.Positions[t * 3], mesh.Positions[t * 3 + 1],
                        mesh.Positions[t * 3 + 2], out var d, out _, out _))
                    best = best == null ? d : Math.Min(best.Value, d);
            }
            if (best == null) Assert.Null(hit);
            else
            {
                Assert.NotNull(hit);
                Assert.Equal(best.Value, hit!.Value.Distance, 3);
            }
        }
    }

    [Fact]
    public void Island_CubeFaceIsSeparate()
    {
        var model = SampleMesh.Cube();
        var island = UvIslands.IslandOf(model, 0, 0); // front face tri
        Assert.Equal(2, island.Count); // one quad = 2 triangles
    }

    [Fact]
    public void Camera_CenterRayHitsTarget()
    {
        var camera = new OrbitCamera { Target = new Vector3(1, 2, 3), Distance = 4 };
        var (origin, direction) = camera.ScreenRay(400, 300, 800, 600);
        var toTarget = Vector3.Normalize(camera.Target - origin);
        Assert.True(Vector3.Dot(direction, toTarget) > 0.9999f);
        // View-projection maps the target to NDC center.
        var clip = Vector4.Transform(
            new Vector4(camera.Target, 1), camera.ViewProjection(800, 600));
        Assert.Equal(0f, clip.X / clip.W, 3);
        Assert.Equal(0f, clip.Y / clip.W, 3);
        Assert.InRange(clip.Z / clip.W, 0f, 1f);
    }
}

public class PngTests
{
    [Fact]
    public void RoundTrip_PreservesPixelsAndAlpha()
    {
        var bitmap = new TextureBitmap(37, 23, Rgba.Transparent);
        var random = new Random(7);
        for (var i = 0; i < bitmap.Pixels.Length; i++)
            bitmap.Pixels[i] = (byte)random.Next(256);
        var decoded = PngCodec.Decode(PngCodec.Encode(bitmap));
        Assert.Equal(bitmap.Width, decoded.Width);
        Assert.Equal(bitmap.Height, decoded.Height);
        Assert.Equal(bitmap.Pixels, decoded.Pixels);
    }

    [Fact]
    public void Decode_RgbAndFilters()
    {
        // Hand-build a 2x2 RGB PNG using the Sub filter on row 0 and
        // Up on row 1, then check the decoder undoes both.
        var raw = new byte[]
        {
            1, 255, 0, 0, 1, 255, 0,       // row0 Sub: red, then delta to green
            2, 0, 0, 255, 0, 0, 0,         // row1 Up: delta from row0
        };
        var png = BuildPng(2, 2, colorType: 2, raw);
        var bitmap = PngCodec.Decode(png);
        Assert.Equal(new Rgba(255, 0, 0, 255), bitmap.GetPixel(0, 0));
        Assert.Equal(new Rgba(0, 255, 0, 255), bitmap.GetPixel(1, 0));
        Assert.Equal(new Rgba(255, 0, 255, 255), bitmap.GetPixel(0, 1));
        Assert.Equal(new Rgba(0, 255, 0, 255), bitmap.GetPixel(1, 1));
    }

    private static byte[] BuildPng(int width, int height, byte colorType, byte[] raw)
    {
        using var output = new MemoryStream();
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var ihdr = new byte[13];
        ihdr[3] = (byte)width;
        ihdr[7] = (byte)height;
        ihdr[8] = 8;
        ihdr[9] = colorType;
        WriteChunk(output, "IHDR", ihdr);
        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, true))
            zlib.Write(raw);
        WriteChunk(output, "IDAT", compressed.ToArray());
        WriteChunk(output, "IEND", Array.Empty<byte>());
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, string type, byte[] data)
    {
        // CRC is not verified by the decoder; write zeros.
        output.Write(new[] { (byte)(data.Length >> 24), (byte)(data.Length >> 16),
            (byte)(data.Length >> 8), (byte)data.Length });
        output.Write(Encoding.ASCII.GetBytes(type));
        output.Write(data);
        output.Write(new byte[4]);
    }
}

public class FbxTests
{
    private const string AsciiQuad = """
        ; FBX 7.4.0 project file
        FBXHeaderExtension:  {
            FBXHeaderVersion: 1003
            FBXVersion: 7400
        }
        GlobalSettings:  {
            Version: 1000
            Properties70:  {
                P: "UpAxis", "int", "Integer", "",1
                P: "UnitScaleFactor", "double", "Number", "",1
            }
        }
        Objects:  {
            Geometry: 100, "Geometry::Quad", "Mesh" {
                Vertices: *12 {
                    a: -50,-50,0,50,-50,0,50,50,0,-50,50,0
                }
                PolygonVertexIndex: *4 {
                    a: 0,1,2,-4
                }
                LayerElementNormal: 0 {
                    Version: 101
                    Name: ""
                    MappingInformationType: "ByPolygonVertex"
                    ReferenceInformationType: "Direct"
                    Normals: *12 {
                        a: 0,0,1,0,0,1,0,0,1,0,0,1
                    }
                }
                LayerElementUV: 0 {
                    Version: 101
                    Name: "UVMap"
                    MappingInformationType: "ByPolygonVertex"
                    ReferenceInformationType: "IndexToDirect"
                    UV: *8 {
                        a: 0,0,1,0,1,1,0,1
                    }
                    UVIndex: *4 {
                        a: 0,1,2,3
                    }
                }
            }
            Model: 200, "Model::Quad", "Mesh" {
                Version: 232
                Properties70:  {
                    P: "Lcl Translation", "Lcl Translation", "", "A",10,20,0
                }
            }
        }
        Connections:  {
            C: "OO",100,200
            C: "OO",200,0
        }
        """;

    [Fact]
    public void Ascii_QuadWithUvAndTransform()
    {
        var model = Fbx.Load(Encoding.UTF8.GetBytes(AsciiQuad), "quad");
        Assert.Single(model.Meshes);
        var mesh = model.Meshes[0];
        Assert.True(mesh.HasUv);
        Assert.Equal(2, mesh.TriangleCount);
        Assert.Equal(4, mesh.ControlPointCount);
        // Centimeters -> meters, translation (10,20)cm applied:
        // corner 0 = (-50,-50)+ (10,20) = (-40,-30)cm = (-0.4,-0.3)m.
        Assert.Equal(-0.4f, mesh.Positions[0].X, 3);
        Assert.Equal(-0.3f, mesh.Positions[0].Y, 3);
        // Per-corner UVs: first triangle is (0,0),(1,0),(1,1).
        Assert.Equal(new Vector2(0, 0), mesh.Uvs[0]);
        Assert.Equal(new Vector2(1, 0), mesh.Uvs[1]);
        Assert.Equal(new Vector2(1, 1), mesh.Uvs[2]);
        Assert.Equal(Vector3.UnitZ, mesh.Normals[0]);
        Assert.Empty(model.Warnings);
    }

    [Fact]
    public void Ascii_MissingUvWarns()
    {
        var noUv = AsciiQuad.Replace("LayerElementUV", "LayerElementColor");
        var model = Fbx.Load(Encoding.UTF8.GetBytes(noUv), "quad");
        Assert.Single(model.Meshes);
        Assert.False(model.Meshes[0].HasUv);
        Assert.Contains(model.Warnings, w => w.Contains("UV"));
    }

    [Fact]
    public void Binary_RoundTripWithCompressedArrays()
    {
        var data = FbxFixtureWriter.WriteBinaryQuad(compress: true);
        var model = Fbx.Load(data, "binquad");
        Assert.Single(model.Meshes);
        var mesh = model.Meshes[0];
        Assert.True(mesh.HasUv);
        Assert.Equal(2, mesh.TriangleCount);
        Assert.Equal(new Vector2(1, 1), mesh.Uvs[2]);
        Assert.Equal(-0.5f, mesh.Positions[0].X, 3);
    }

    [Fact]
    public void Binary_UncompressedAndWideVersion()
    {
        var data = FbxFixtureWriter.WriteBinaryQuad(compress: false, version: 7700);
        var model = Fbx.Load(data, "binquad");
        Assert.Single(model.Meshes);
        Assert.Equal(2, model.Meshes[0].TriangleCount);
    }
}

/// <summary>Minimal FBX binary writer for fixtures (one quad, UVs,
/// optional zlib-compressed arrays, 32- or 64-bit node headers).</summary>
internal static class FbxFixtureWriter
{
    private sealed class Node
    {
        public string Name = "";
        public List<object> Props = new();
        public List<Node> Children = new();
    }

    public static byte[] WriteBinaryQuad(bool compress, uint version = 7400)
    {
        var geometry = new Node
        {
            Name = "Geometry",
            Props = { 100L, "Geometry::Quad", "Mesh" },
            Children =
            {
                new Node { Name = "Vertices", Props =
                    { new double[] { -50, -50, 0, 50, -50, 0, 50, 50, 0, -50, 50, 0 } } },
                new Node { Name = "PolygonVertexIndex", Props =
                    { new[] { 0, 1, 2, -4 } } },
                new Node
                {
                    Name = "LayerElementUV",
                    Props = { 0 },
                    Children =
                    {
                        new Node { Name = "MappingInformationType", Props = { "ByPolygonVertex" } },
                        new Node { Name = "ReferenceInformationType", Props = { "IndexToDirect" } },
                        new Node { Name = "UV", Props =
                            { new double[] { 0, 0, 1, 0, 1, 1, 0, 1 } } },
                        new Node { Name = "UVIndex", Props = { new[] { 0, 1, 2, 3 } } },
                    },
                },
            },
        };
        var modelNode = new Node
        {
            Name = "Model",
            Props = { 200L, "Model::Quad", "Mesh" },
        };
        var roots = new List<Node>
        {
            new()
            {
                Name = "GlobalSettings",
                Children =
                {
                    new Node
                    {
                        Name = "Properties70",
                        Children =
                        {
                            new Node { Name = "P", Props =
                                { "UnitScaleFactor", "double", "Number", "", 1.0 } },
                            new Node { Name = "P", Props =
                                { "UpAxis", "int", "Integer", "", 1 } },
                        },
                    },
                },
            },
            new() { Name = "Objects", Children = { geometry, modelNode } },
            new()
            {
                Name = "Connections",
                Children =
                {
                    new Node { Name = "C", Props = { "OO", 100L, 200L } },
                    new Node { Name = "C", Props = { "OO", 200L, 0L } },
                },
            },
        };

        using var output = new MemoryStream();
        var header = Encoding.ASCII.GetBytes("Kaydara FBX Binary  ");
        output.Write(header);
        output.Write(new byte[] { 0x00, 0x1A, 0x00 });
        output.Write(BitConverter.GetBytes(version));
        var wide = version >= 7500;
        foreach (var root in roots) WriteNode(output, root, wide, compress);
        output.Write(new byte[wide ? 25 : 13]); // null record
        return output.ToArray();
    }

    private static void WriteNode(MemoryStream output, Node node, bool wide, bool compress)
    {
        var start = output.Position;
        output.Write(new byte[wide ? 24 : 12]); // header placeholder
        output.WriteByte((byte)node.Name.Length);
        output.Write(Encoding.ASCII.GetBytes(node.Name));
        var propsStart = output.Position;
        foreach (var prop in node.Props) WriteProperty(output, prop, compress);
        var propsLength = output.Position - propsStart;
        foreach (var child in node.Children) WriteNode(output, child, wide, compress);
        if (node.Children.Count > 0)
            output.Write(new byte[wide ? 25 : 13]); // null record
        var end = output.Position;
        output.Position = start;
        if (wide)
        {
            output.Write(BitConverter.GetBytes((ulong)end));
            output.Write(BitConverter.GetBytes((ulong)node.Props.Count));
            output.Write(BitConverter.GetBytes((ulong)propsLength));
        }
        else
        {
            output.Write(BitConverter.GetBytes((uint)end));
            output.Write(BitConverter.GetBytes((uint)node.Props.Count));
            output.Write(BitConverter.GetBytes((uint)propsLength));
        }
        output.Position = end;
    }

    private static void WriteProperty(Stream output, object prop, bool compress)
    {
        switch (prop)
        {
            case string s:
            {
                output.WriteByte((byte)'S');
                var bytes = Encoding.UTF8.GetBytes(s);
                output.Write(BitConverter.GetBytes((uint)bytes.Length));
                output.Write(bytes);
                break;
            }
            case long l:
                output.WriteByte((byte)'L');
                output.Write(BitConverter.GetBytes(l));
                break;
            case int i:
                output.WriteByte((byte)'I');
                output.Write(BitConverter.GetBytes(i));
                break;
            case double d:
                output.WriteByte((byte)'D');
                output.Write(BitConverter.GetBytes(d));
                break;
            case double[] doubles:
                WriteArray(output, 'd', doubles.Length,
                    doubles.SelectMany(BitConverter.GetBytes).ToArray(), compress);
                break;
            case int[] ints:
                WriteArray(output, 'i', ints.Length,
                    ints.SelectMany(BitConverter.GetBytes).ToArray(), compress);
                break;
            default:
                throw new NotSupportedException(prop.GetType().Name);
        }
    }

    private static void WriteArray(Stream output, char type, int count,
        byte[] raw, bool compress)
    {
        output.WriteByte((byte)type);
        output.Write(BitConverter.GetBytes((uint)count));
        if (compress)
        {
            using var compressed = new MemoryStream();
            using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, true))
                zlib.Write(raw);
            var bytes = compressed.ToArray();
            output.Write(BitConverter.GetBytes(1u));
            output.Write(BitConverter.GetBytes((uint)bytes.Length));
            output.Write(bytes);
        }
        else
        {
            output.Write(BitConverter.GetBytes(0u));
            output.Write(BitConverter.GetBytes((uint)raw.Length));
            output.Write(raw);
        }
    }
}
