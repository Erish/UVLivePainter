using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using UVLivePainter.Core;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace UVLivePainter;

/// <summary>
/// Direct3D 11 renderer for the 3D viewport: textured model (the
/// painted texture is a GPU texture updated by dirty rectangle, so
/// brush strokes appear immediately), optional wireframe overlay and
/// brush cursor ring. Adapted from AITool 3DModeling's GpuRenderer.
/// </summary>
internal sealed class ViewportRenderer : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Vertex
    {
        public Vector3 Position;
        public Vector3 Normal;
        public Vector2 Uv;
        public Vector4 Color;

        public Vertex(Vector3 position, Vector3 normal, Vector2 uv, Vector4 color)
        {
            Position = position;
            Normal = normal;
            Uv = uv;
            Color = color;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Constants
    {
        public Matrix4x4 Mvp;
        public Vector4 LightDirection; // xyz toward light, w = lit flag
        public Vector4 Params;         // x = mode (0 textured, 1 solid)
    }

    private const string ShaderSource = """
        cbuffer Constants : register(b0)
        {
            float4x4 Mvp;
            float4 LightDirection;
            float4 Params;
        };
        Texture2D PaintTexture : register(t0);
        SamplerState PaintSampler : register(s0);

        struct VSInput
        {
            float3 Position : POSITION;
            float3 Normal : NORMAL;
            float2 Uv : TEXCOORD0;
            float4 Color : COLOR;
        };
        struct VSOutput
        {
            float4 Position : SV_Position;
            float3 Normal : NORMAL;
            float2 Uv : TEXCOORD0;
            float4 Color : COLOR;
        };
        VSOutput VSMain(VSInput input)
        {
            VSOutput output;
            output.Position = mul(Mvp, float4(input.Position, 1.0));
            output.Normal = input.Normal;
            output.Uv = input.Uv;
            output.Color = input.Color;
            return output;
        }
        float4 PSMain(VSOutput input, bool isFrontFace : SV_IsFrontFace)
            : SV_Target
        {
            float3 color;
            float alpha = 1.0;
            if (Params.x < 0.5)
            {
                float4 tex = PaintTexture.Sample(PaintSampler, input.Uv);
                // Checkerboard shows through transparent texels.
                float2 cell = floor(input.Uv * 32.0);
                float checker = fmod(cell.x + cell.y, 2.0) < 1.0 ? 0.80 : 0.50;
                color = lerp(float3(checker, checker, checker), tex.rgb, tex.a);
                if (LightDirection.w > 0.5)
                {
                    float3 normal = normalize(input.Normal) *
                        (isFrontFace ? 1.0 : -1.0);
                    float diffuse = max(dot(normal,
                        normalize(LightDirection.xyz)), 0.0);
                    color *= 0.45 + 0.55 * diffuse;
                }
            }
            else
            {
                color = input.Color.rgb;
                alpha = input.Color.a;
            }
            return float4(color, alpha);
        }
        """;

    private ID3D11Device _device = null!;
    private ID3D11DeviceContext _context = null!;
    private ID3D11VertexShader _vertexShader = null!;
    private ID3D11PixelShader _pixelShader = null!;
    private ID3D11InputLayout _inputLayout = null!;
    private ID3D11Buffer _constantBuffer = null!;
    private ID3D11RasterizerState _rasterizer = null!;
    private ID3D11DepthStencilState _depthDefault = null!;
    private ID3D11DepthStencilState _depthLessEqualNoWrite = null!;
    private ID3D11DepthStencilState _depthDisabled = null!;
    private ID3D11BlendState _blendAlpha = null!;
    private ID3D11BlendState _blendOpaque = null!;
    private ID3D11SamplerState _sampler = null!;
    private bool _initialized;

    private ID3D11Buffer? _meshBuffer;
    private int _meshVertexCount;
    private ID3D11Buffer? _wireBuffer;
    private int _wireVertexCount;
    private ID3D11Buffer? _ringBuffer;
    private int _ringCapacity;

    private ID3D11Texture2D? _paintTexture;
    private ID3D11ShaderResourceView? _paintTextureView;
    private int _textureWidth;
    private int _textureHeight;

    public bool IsAvailable => _initialized;
    public string? InitializationError { get; private set; }
    public string AdapterName { get; private set; } = "(未初期化)";
    public bool IsSoftwareRenderer { get; private set; }
    public string DeviceInfo => !_initialized
        ? $"描画初期化失敗: {InitializationError}"
        : IsSoftwareRenderer
            ? $"ソフトウェア描画 (WARP): {AdapterName}"
            : $"GPU: {AdapterName}";

    public bool Initialize()
    {
        if (_initialized) return true;
        try
        {
            var featureLevels = new[]
            {
                FeatureLevel.Level_11_1, FeatureLevel.Level_11_0,
                FeatureLevel.Level_10_1, FeatureLevel.Level_10_0,
            };
            // Pick the hardware adapter with the most dedicated VRAM so
            // a dual-GPU machine does not silently render on the iGPU.
            IDXGIAdapter1? bestAdapter = null;
            try
            {
                var bestMemory = -1L;
                using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
                for (uint i = 0;
                     factory.EnumAdapters1(i, out var adapter).Success; i++)
                {
                    var description = adapter.Description1;
                    var software = description.Flags.HasFlag(AdapterFlags.Software);
                    var memory = unchecked((long)(ulong)description.DedicatedVideoMemory);
                    if (!software && memory > bestMemory)
                    {
                        bestAdapter?.Dispose();
                        bestAdapter = adapter;
                        bestMemory = memory;
                        AdapterName = description.Description;
                    }
                    else adapter.Dispose();
                }
            }
            catch
            {
                bestAdapter?.Dispose();
                bestAdapter = null;
            }

            SharpGen.Runtime.Result result;
            try
            {
                result = bestAdapter != null
                    ? D3D11.D3D11CreateDevice(bestAdapter, DriverType.Unknown,
                        DeviceCreationFlags.BgraSupport, featureLevels,
                        out _device, out _context)
                    : D3D11.D3D11CreateDevice(null, DriverType.Hardware,
                        DeviceCreationFlags.BgraSupport, featureLevels,
                        out _device, out _context);
            }
            catch
            {
                result = D3D11.D3D11CreateDevice(null, DriverType.Hardware,
                    DeviceCreationFlags.BgraSupport, featureLevels,
                    out _device, out _context);
            }
            finally
            {
                bestAdapter?.Dispose();
            }
            if (result.Failure)
            {
                result = D3D11.D3D11CreateDevice(null, DriverType.Warp,
                    DeviceCreationFlags.BgraSupport, featureLevels,
                    out _device, out _context);
                result.CheckError();
                IsSoftwareRenderer = true;
            }
            try
            {
                using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
                using var adapter = dxgiDevice.GetAdapter();
                var description = adapter.Description;
                AdapterName = description.Description;
                if (description.VendorId == 0x1414) IsSoftwareRenderer = true;
            }
            catch { }

            var vsByteCode = Compiler.Compile(
                ShaderSource, "VSMain", "ViewportShader.hlsl", "vs_5_0").ToArray();
            var psByteCode = Compiler.Compile(
                ShaderSource, "PSMain", "ViewportShader.hlsl", "ps_5_0").ToArray();
            _vertexShader = _device.CreateVertexShader(vsByteCode);
            _pixelShader = _device.CreatePixelShader(psByteCode);
            _inputLayout = _device.CreateInputLayout(new[]
            {
                new InputElementDescription("POSITION", 0, Format.R32G32B32_Float, 0, 0),
                new InputElementDescription("NORMAL", 0, Format.R32G32B32_Float, 12, 0),
                new InputElementDescription("TEXCOORD", 0, Format.R32G32_Float, 24, 0),
                new InputElementDescription("COLOR", 0, Format.R32G32B32A32_Float, 32, 0),
            }, vsByteCode);

            _constantBuffer = _device.CreateBuffer(new BufferDescription(
                (uint)Marshal.SizeOf<Constants>(), BindFlags.ConstantBuffer,
                ResourceUsage.Dynamic, CpuAccessFlags.Write));
            _rasterizer = _device.CreateRasterizerState(
                new RasterizerDescription(CullMode.None, FillMode.Solid));
            _depthDefault = _device.CreateDepthStencilState(new DepthStencilDescription
            {
                DepthEnable = true,
                DepthWriteMask = DepthWriteMask.All,
                DepthFunc = ComparisonFunction.Less,
            });
            _depthLessEqualNoWrite = _device.CreateDepthStencilState(
                new DepthStencilDescription
                {
                    DepthEnable = true,
                    DepthWriteMask = DepthWriteMask.Zero,
                    DepthFunc = ComparisonFunction.LessEqual,
                });
            _depthDisabled = _device.CreateDepthStencilState(
                new DepthStencilDescription { DepthEnable = false });
            _blendOpaque = _device.CreateBlendState(BlendDescription.Opaque);
            var blend = BlendDescription.Opaque;
            blend.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = true,
                SourceBlend = Blend.SourceAlpha,
                DestinationBlend = Blend.InverseSourceAlpha,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.InverseSourceAlpha,
                BlendOperationAlpha = BlendOperation.Add,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            _blendAlpha = _device.CreateBlendState(blend);
            _sampler = _device.CreateSamplerState(new SamplerDescription(
                Filter.MinMagMipLinear,
                TextureAddressMode.Wrap, TextureAddressMode.Wrap,
                TextureAddressMode.Wrap));

            _initialized = true;
            StartupLog.Write($"D3D11 initialized: {DeviceInfo}");
            return true;
        }
        catch (Exception ex)
        {
            InitializationError = ex.Message;
            StartupLog.WriteException("D3D11 Initialize", ex);
            return false;
        }
    }

    // ---------- geometry / texture uploads ----------

    /// <summary>Rebuilds the mesh + wireframe vertex buffers.
    /// UV V is flipped here (FBX v-up -> texture v-down) once, so the
    /// shader samples the bitmap directly.</summary>
    public void SetModel(PaintModel model)
    {
        if (!_initialized) return;
        var vertices = new List<Vertex>();
        var wire = new List<Vertex>();
        var wireColor = new Vector4(0.1f, 0.1f, 0.1f, 0.55f);
        foreach (var mesh in model.Meshes)
        {
            for (var i = 0; i < mesh.Positions.Length; i++)
            {
                var uv = mesh.Uvs[i];
                vertices.Add(new Vertex(mesh.Positions[i], mesh.Normals[i],
                    new Vector2(uv.X, 1f - uv.Y), Vector4.One));
            }
            // Wireframe edges, deduplicated by position pair.
            var edges = new HashSet<(Vector3, Vector3)>();
            for (var t = 0; t < mesh.TriangleCount; t++)
            for (var e = 0; e < 3; e++)
            {
                var a = mesh.Positions[t * 3 + e];
                var b = mesh.Positions[t * 3 + (e + 1) % 3];
                var key = a.GetHashCode() <= b.GetHashCode() ? (a, b) : (b, a);
                if (!edges.Add(key)) continue;
                wire.Add(new Vertex(a, Vector3.UnitY, Vector2.Zero, wireColor));
                wire.Add(new Vertex(b, Vector3.UnitY, Vector2.Zero, wireColor));
                if (wire.Count > 2_000_000) break;
            }
        }
        _meshBuffer?.Dispose();
        _meshBuffer = CreateVertexBuffer(vertices);
        _meshVertexCount = vertices.Count;
        _wireBuffer?.Dispose();
        _wireBuffer = CreateVertexBuffer(wire);
        _wireVertexCount = wire.Count;
    }

    private ID3D11Buffer? CreateVertexBuffer(List<Vertex> vertices)
    {
        if (vertices.Count == 0) return null;
        var buffer = _device.CreateBuffer(new BufferDescription(
            (uint)(vertices.Count * Marshal.SizeOf<Vertex>()),
            BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        var mapped = _context.Map(buffer, MapMode.WriteDiscard);
        try
        {
            System.Runtime.InteropServices.CollectionsMarshal
                .AsSpan(vertices).CopyTo(mapped.AsSpan<Vertex>(vertices.Count));
        }
        finally { _context.Unmap(buffer, 0); }
        return buffer;
    }

    /// <summary>Uploads the texture's dirty rectangle (or the whole
    /// texture when the size changed) to the GPU.</summary>
    public void UploadTexture(TextureBitmap bitmap)
    {
        if (!_initialized) return;
        if (_paintTexture == null || _textureWidth != bitmap.Width ||
            _textureHeight != bitmap.Height)
        {
            _paintTextureView?.Dispose();
            _paintTexture?.Dispose();
            _paintTexture = _device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)bitmap.Width,
                Height = (uint)bitmap.Height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.B8G8R8A8_UNorm,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.ShaderResource,
            });
            _paintTextureView = _device.CreateShaderResourceView(_paintTexture);
            _textureWidth = bitmap.Width;
            _textureHeight = bitmap.Height;
            bitmap.MarkAllDirty();
        }
        var dirty = bitmap.DirtyRect.Clamp(bitmap.Width, bitmap.Height);
        if (dirty.IsEmpty) return;
        // Pack the dirty rows and update only that box.
        var packed = new byte[dirty.Width * dirty.Height * 4];
        for (var y = 0; y < dirty.Height; y++)
            Array.Copy(bitmap.Pixels,
                ((dirty.Y + y) * bitmap.Width + dirty.X) * 4,
                packed, y * dirty.Width * 4, dirty.Width * 4);
        _context.UpdateSubresource(packed, _paintTexture!, 0,
            (uint)(dirty.Width * 4), 0,
            new Box(dirty.X, dirty.Y, 0, dirty.Right, dirty.Bottom, 1));
        bitmap.ClearDirty();
    }

    // ---------- surface ----------

    internal sealed class Surface : IDisposable
    {
        private readonly ViewportRenderer _renderer;
        private readonly SwapChainPanel _panel;
        private IDXGISwapChain1? _swapChain;
        private ID3D11RenderTargetView? _renderTargetView;
        private ID3D11Texture2D? _depthTexture;
        private ID3D11DepthStencilView? _depthStencilView;
        private int _width;
        private int _height;

        internal Surface(ViewportRenderer renderer, SwapChainPanel panel)
        {
            _renderer = renderer;
            _panel = panel;
        }

        internal bool EnsureSize(int width, int height)
        {
            width = Math.Max(1, width);
            height = Math.Max(1, height);
            if (_swapChain != null && width == _width && height == _height)
                return true;
            try
            {
                ReleaseViews();
                if (_swapChain == null) CreateSwapChain(width, height);
                else _swapChain.ResizeBuffers(0, (uint)width, (uint)height,
                    Format.Unknown, SwapChainFlags.None).CheckError();
                _width = width;
                _height = height;
                CreateViews(width, height);
                return true;
            }
            catch (Exception ex)
            {
                _renderer.InitializationError = ex.Message;
                StartupLog.WriteException("SwapChain EnsureSize", ex);
                return false;
            }
        }

        private void CreateSwapChain(int width, int height)
        {
            var device = _renderer._device;
            using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();
            using var factory = adapter.GetParent<IDXGIFactory2>();
            var description = new SwapChainDescription1
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Ignore,
                Flags = SwapChainFlags.None,
            };
            _swapChain = factory.CreateSwapChainForComposition(device, description);
            var nativePanel = WinRT.CastExtensions.As<ISwapChainPanelNative>(_panel);
            var hr = nativePanel.SetSwapChain(_swapChain.NativePointer);
            if (hr != 0)
                throw new InvalidOperationException(
                    $"ISwapChainPanelNative.SetSwapChain failed: 0x{hr:X8}");
        }

        private void CreateViews(int width, int height)
        {
            var device = _renderer._device;
            using var backBuffer = _swapChain!.GetBuffer<ID3D11Texture2D>(0);
            _renderTargetView = device.CreateRenderTargetView(backBuffer);
            _depthTexture = device.CreateTexture2D(new Texture2DDescription
            {
                Width = (uint)width,
                Height = (uint)height,
                MipLevels = 1,
                ArraySize = 1,
                Format = Format.D24_UNorm_S8_UInt,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                BindFlags = BindFlags.DepthStencil,
            });
            _depthStencilView = device.CreateDepthStencilView(_depthTexture);
        }

        private void ReleaseViews()
        {
            _renderTargetView?.Dispose();
            _renderTargetView = null;
            _depthStencilView?.Dispose();
            _depthStencilView = null;
            _depthTexture?.Dispose();
            _depthTexture = null;
            if (_renderer._initialized)
            {
                _renderer._context.OMSetRenderTargets(
                    Array.Empty<ID3D11RenderTargetView>(), null);
                _renderer._context.Flush();
            }
        }

        internal void Draw(Matrix4x4 mvp, Vector3 lightDirection, bool lit,
            bool wireframe, Vector4 clearColor,
            IReadOnlyList<Vertex>? ringVertices)
        {
            var r = _renderer;
            if (_swapChain == null || _renderTargetView == null ||
                _depthStencilView == null || !r._initialized)
                return;
            var context = r._context;
            context.OMSetRenderTargets(_renderTargetView, _depthStencilView);
            context.RSSetViewport(0, 0, _width, _height);
            context.ClearRenderTargetView(_renderTargetView,
                new Color4(clearColor.X, clearColor.Y, clearColor.Z, clearColor.W));
            context.ClearDepthStencilView(_depthStencilView,
                DepthStencilClearFlags.Depth, 1.0f, 0);
            context.RSSetState(r._rasterizer);
            context.IASetInputLayout(r._inputLayout);
            context.VSSetShader(r._vertexShader);
            context.PSSetShader(r._pixelShader);
            context.VSSetConstantBuffer(0, r._constantBuffer);
            context.PSSetConstantBuffer(0, r._constantBuffer);
            if (r._paintTextureView != null)
            {
                context.PSSetShaderResource(0, r._paintTextureView);
                context.PSSetSampler(0, r._sampler);
            }
            var stride = (uint)Marshal.SizeOf<Vertex>();

            // Textured model.
            if (r._meshBuffer != null && r._meshVertexCount > 0)
            {
                r.UpdateConstants(mvp, lightDirection, lit, mode: 0);
                context.OMSetDepthStencilState(r._depthDefault);
                context.OMSetBlendState(r._blendOpaque);
                context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
                context.IASetVertexBuffer(0, r._meshBuffer, stride);
                context.Draw((uint)r._meshVertexCount, 0);
            }
            // Wireframe overlay.
            if (wireframe && r._wireBuffer != null && r._wireVertexCount > 0)
            {
                r.UpdateConstants(mvp, lightDirection, false, mode: 1);
                context.OMSetDepthStencilState(r._depthLessEqualNoWrite);
                context.OMSetBlendState(r._blendAlpha);
                context.IASetPrimitiveTopology(PrimitiveTopology.LineList);
                context.IASetVertexBuffer(0, r._wireBuffer, stride);
                context.Draw((uint)r._wireVertexCount, 0);
            }
            // Brush cursor ring (always visible).
            if (ringVertices is { Count: > 1 })
            {
                r.UploadRing(ringVertices);
                if (r._ringBuffer != null)
                {
                    r.UpdateConstants(mvp, lightDirection, false, mode: 1);
                    context.OMSetDepthStencilState(r._depthDisabled);
                    context.OMSetBlendState(r._blendAlpha);
                    context.IASetPrimitiveTopology(PrimitiveTopology.LineList);
                    context.IASetVertexBuffer(0, r._ringBuffer, stride);
                    context.Draw((uint)ringVertices.Count, 0);
                }
            }
            _swapChain.Present(0, PresentFlags.None);
        }

        public void Dispose()
        {
            ReleaseViews();
            _swapChain?.Dispose();
            _swapChain = null;
        }
    }

    private void UploadRing(IReadOnlyList<Vertex> vertices)
    {
        if (_ringBuffer == null || _ringCapacity < vertices.Count)
        {
            _ringBuffer?.Dispose();
            _ringCapacity = Math.Max(256, vertices.Count * 2);
            _ringBuffer = _device.CreateBuffer(new BufferDescription(
                (uint)(_ringCapacity * Marshal.SizeOf<Vertex>()),
                BindFlags.VertexBuffer, ResourceUsage.Dynamic, CpuAccessFlags.Write));
        }
        var mapped = _context.Map(_ringBuffer, MapMode.WriteDiscard);
        try
        {
            var span = mapped.AsSpan<Vertex>(vertices.Count);
            for (var i = 0; i < vertices.Count; i++) span[i] = vertices[i];
        }
        finally { _context.Unmap(_ringBuffer, 0); }
    }

    private void UpdateConstants(Matrix4x4 mvp, Vector3 lightDirection,
        bool lit, float mode)
    {
        var constants = new Constants
        {
            Mvp = mvp,
            LightDirection = new Vector4(
                lightDirection.LengthSquared() > 0
                    ? Vector3.Normalize(lightDirection) : Vector3.UnitY,
                lit ? 1f : 0f),
            Params = new Vector4(mode, 0, 0, 0),
        };
        var mapped = _context.Map(_constantBuffer, MapMode.WriteDiscard);
        try { Marshal.StructureToPtr(constants, mapped.DataPointer, false); }
        finally { _context.Unmap(_constantBuffer, 0); }
    }

    public void Dispose()
    {
        _paintTextureView?.Dispose();
        _paintTexture?.Dispose();
        _meshBuffer?.Dispose();
        _wireBuffer?.Dispose();
        _ringBuffer?.Dispose();
        _sampler?.Dispose();
        _blendAlpha?.Dispose();
        _blendOpaque?.Dispose();
        _depthDisabled?.Dispose();
        _depthLessEqualNoWrite?.Dispose();
        _depthDefault?.Dispose();
        _rasterizer?.Dispose();
        _constantBuffer?.Dispose();
        _inputLayout?.Dispose();
        _pixelShader?.Dispose();
        _vertexShader?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
    private interface ISwapChainPanelNative
    {
        [PreserveSig]
        int SetSwapChain(IntPtr swapChain);
    }
}
