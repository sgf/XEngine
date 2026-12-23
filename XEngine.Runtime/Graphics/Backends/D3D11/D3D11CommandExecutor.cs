// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using XEngine.Runtime.Rendering;
using XEngine.Runtime.RHI.Shaders;
using XEngine.Runtime.Resources;
using XEngine.Vector;

using Vortice.Win32;
using Vortice.Win32.Graphics;
using static Vortice.Win32.Apis;
using static Vortice.Win32.Graphics.D3D;
using static Vortice.Win32.Graphics.D3D11;
using static Vortice.Win32.Graphics.DXGICommon;

namespace XEngine.Runtime.Backends.D3D11;

/// <summary>
/// Walks the <see cref="CommandBuffer"/> byte stream and issues Direct3D 11 calls via
/// Vortice.Win32 (LibraryImport + unsafe COM vtables, no C shim). All 72 opcodes consume
/// their exact payload so the stream never desyncs; resource creation, state application,
/// reflection-driven uniform/texture binding and indexed/array draws execute on the
/// immediate context.
/// </summary>
internal sealed unsafe partial class D3D11CommandExecutor : IDisposable
{
    private readonly ComPtr<ID3D11Device> _device;
    private readonly ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<ID3D11RenderTargetView> _backBufferRtv;
    private readonly D3D11ResourceTable _resources = new();
    private readonly D3D11StateCache _state;

    private D3D11_VIEWPORT _lastViewport = new(1f, 1f);
    private bool _scissorEnabled;

    // Fixed-function pipeline state cache (recreated only when the engine state changes).
    private ComPtr<ID3D11RasterizerState> _rasterizerState;
    private ComPtr<ID3D11BlendState> _blendState;
    private ComPtr<ID3D11DepthStencilState> _depthStencilState;
    private RasterizerState _raster;
    private bool _rasterInitialized;
    private bool _rasterScissorEnabled;

    // Active render target views (raw pointers into owned ComPtrs / backbuffer).
    private readonly ID3D11RenderTargetView*[] _activeRtvs = new ID3D11RenderTargetView*[8];
    private int _activeRtvCount;
    private ID3D11DepthStencilView* _activeDsv;

    // Sticky pipeline bindings.
    private D3D11ShaderResource? _boundShader;
    private int _boundShaderId;
    private D3D11ShaderResource? _boundComputeShader;
    private int _boundComputeShaderId;
    private PropertyState? _boundProperties;
    private PropertyState? _boundInstanceProperties;
    private Shader? _boundShaderDefaults;
    private readonly List<(string Name, GraphicsTexture? Tex, byte Decode)> _pendingDirectTextures = new(8);
    private readonly Dictionary<string, object?> _directUniforms = new(StringComparer.Ordinal);

    // Occlusion queries (D3D11_QUERY_OCCLUSION): active pair → pending retirement → completed verdict.
    private readonly Dictionary<ulong, ComPtr<ID3D11Query>> _activeOcclusionQueries = [];
    private readonly List<(ulong Id, ComPtr<ID3D11Query> Query)> _pendingOcclusionQueries = [];
    private readonly Dictionary<ulong, bool> _completedOcclusionQueries = [];
    private readonly Queue<ulong> _completedOcclusionOrder = new();
    private const int MaxCompletedOcclusionQueries = 512;

    // Fallback 1x1 white texture for unbound sampler slots.
    private ComPtr<ID3D11Texture2D> _whiteTexture;
    private ComPtr<ID3D11ShaderResourceView> _whiteSrv;
    private ComPtr<ID3D11SamplerState> _whiteSampler;

    public D3D11CommandExecutor(ComPtr<ID3D11Device> device, ComPtr<ID3D11DeviceContext> context,
        ComPtr<ID3D11RenderTargetView> backBufferRtv)
    {
        _device = device;
        _context = context;
        _state = new D3D11StateCache(_context.Get());
        _backBufferRtv = backBufferRtv;
        CreateWhiteFallback();
        BindBackBuffer();
    }

    private void CreateWhiteFallback()
    {
        ID3D11Device* device = _device.Get();
        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = 1,
            Height = 1,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
        };
        uint white = 0xFFFFFFFF;
        var initial = new D3D11_SUBRESOURCE_DATA { pSysMem = &white, SysMemPitch = 4 };
        device->CreateTexture2D(&desc, &initial, _whiteTexture.GetAddressOf()).ThrowIfFailed();
        device->CreateShaderResourceView((ID3D11Resource*)_whiteTexture.Get(), null, _whiteSrv.GetAddressOf()).ThrowIfFailed();

        var samplerDesc = new D3D11_SAMPLER_DESC
        {
            Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT,
            AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
            MaxAnisotropy = 1,
            MinLOD = 0f,
            MaxLOD = float.MaxValue,
        };
        device->CreateSamplerState(&samplerDesc, _whiteSampler.GetAddressOf()).ThrowIfFailed();
    }

    public void RefreshBackBuffer(ComPtr<ID3D11RenderTargetView> backBufferRtv)
    {
        _backBufferRtv.Dispose();
        _backBufferRtv = backBufferRtv;
        _state.Invalidate();
        BindBackBuffer();
    }

    private void BindBackBuffer()
    {
        _activeRtvs[0] = _backBufferRtv.Get();
        _activeRtvCount = 1;
        _activeDsv = null;
        fixed (ID3D11RenderTargetView** rtvs = _activeRtvs)
            _state.SetRenderTargets(1, rtvs, null);
    }

    private void ApplyRenderTarget(GraphicsFrameBuffer? draw, GraphicsFrameBuffer? read)
    {
        if (draw == null || !_resources.Framebuffers.TryGetValue(draw.Handle, out D3D11FramebufferResource? res))
        {
            BindBackBuffer();
            return;
        }

        _activeRtvCount = Math.Min(res.ColorCount, _activeRtvs.Length);
        for (int i = 0; i < _activeRtvCount; i++)
            _activeRtvs[i] = res.ColorRtvs[i].Get();
        _activeDsv = res.Dsv.Get();

        fixed (ID3D11RenderTargetView** rtvs = _activeRtvs)
            _state.SetRenderTargets((uint)_activeRtvCount, rtvs, _activeDsv);

        // Setting a new render target implicitly resizes the viewport to the target's full
        // size (matches the OpenGL executor); cmd.SetViewport still overrides afterwards.
        var vp = new D3D11_VIEWPORT { TopLeftX = 0f, TopLeftY = 0f, Width = res.Width, Height = res.Height, MinDepth = 0f, MaxDepth = 1f };
        _lastViewport = vp;
        _state.SetViewport(in vp);
    }

    public void Execute(CommandBuffer cmd)
    {
        var stream = cmd._stream.AsSpan(0, cmd._streamPos);
        var objects = cmd._objects;
        var store = cmd._store;
        int pos = 0;

        while (pos < stream.Length)
        {
            CommandOpcode op = ReadOpcode(stream, ref pos);
            switch (op)
            {
                case CommandOpcode.SetRenderTarget:
                {
                    var fb = (GraphicsFrameBuffer?)objects[ReadU16(stream, ref pos)];
                    ApplyRenderTarget(fb, fb);
                    break;
                }
                case CommandOpcode.SetRenderTargets:
                {
                    var draw = (GraphicsFrameBuffer?)objects[ReadU16(stream, ref pos)];
                    _ = objects[ReadU16(stream, ref pos)];
                    ApplyRenderTarget(draw, draw);
                    break;
                }
                case CommandOpcode.SetViewport:
                {
                    int vx = ReadI32(stream, ref pos);
                    int vy = ReadI32(stream, ref pos);
                    uint vw = ReadU32(stream, ref pos);
                    uint vh = ReadU32(stream, ref pos);
                    var vp = new D3D11_VIEWPORT { TopLeftX = vx, TopLeftY = vy, Width = vw, Height = vh, MinDepth = 0f, MaxDepth = 1f };
                    _lastViewport = vp;
                    _state.SetViewport(in vp);
                    break;
                }
                case CommandOpcode.SetScissor:
                {
                    int sx = ReadI32(stream, ref pos);
                    int sy = ReadI32(stream, ref pos);
                    uint sw = ReadU32(stream, ref pos);
                    uint sh = ReadU32(stream, ref pos);
                    _scissorEnabled = true;
                    var rect = new Vortice.Win32.Numerics.Rect { Left = sx, Top = sy, Right = sx + (int)sw, Bottom = sy + (int)sh };
                    _state.SetScissorRect(in rect);
                    if (_rasterInitialized) ApplyRasterState(in _raster);
                    break;
                }
                case CommandOpcode.DisableScissor:
                {
                    _scissorEnabled = false;
                    var full = new Vortice.Win32.Numerics.Rect
                    {
                        Left = (int)_lastViewport.TopLeftX,
                        Top = (int)_lastViewport.TopLeftY,
                        Right = (int)(_lastViewport.TopLeftX + _lastViewport.Width),
                        Bottom = (int)(_lastViewport.TopLeftY + _lastViewport.Height),
                    };
                    _state.SetScissorRect(in full);
                    if (_rasterInitialized) ApplyRasterState(in _raster);
                    break;
                }
                case CommandOpcode.ClearRenderTarget:
                {
                    ClearFlags flags = (ClearFlags)ReadU8(stream, ref pos);
                    float cr = ReadF32(stream, ref pos);
                    float cg = ReadF32(stream, ref pos);
                    float cb = ReadF32(stream, ref pos);
                    float ca = ReadF32(stream, ref pos);
                    float depth = ReadF32(stream, ref pos);
                    int stencil = ReadI32(stream, ref pos);
                    float* rgba = stackalloc float[4] { cr, cg, cb, ca };
                    ID3D11DeviceContext* ctx = _context.Get();
                    if (flags.HasFlag(ClearFlags.Color))
                    {
                        for (int i = 0; i < _activeRtvCount; i++)
                            if (_activeRtvs[i] != null)
                                ctx->ClearRenderTargetView(_activeRtvs[i], rgba);
                    }
                    if (_activeDsv != null && (flags.HasFlag(ClearFlags.Depth) || flags.HasFlag(ClearFlags.Stencil)))
                    {
                        D3D11_CLEAR_FLAG cf = 0;
                        if (flags.HasFlag(ClearFlags.Depth)) cf |= D3D11_CLEAR_FLAG.D3D11_CLEAR_DEPTH;
                        if (flags.HasFlag(ClearFlags.Stencil)) cf |= D3D11_CLEAR_FLAG.D3D11_CLEAR_STENCIL;
                        ctx->ClearDepthStencilView(_activeDsv, cf, depth, (byte)stencil);
                    }
                    break;
                }
                case CommandOpcode.BlitFramebuffer:
                {
                    // Blits in this engine are encoded as fullscreen quad draws; no opcode payload
                    // reaches the backend. Consume the payload, keep the stream aligned.
                    for (int i = 0; i < 8; i++) _ = ReadI32(stream, ref pos);
                    _ = ReadU8(stream, ref pos);
                    _ = ReadU8(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetRasterState:
                {
                    RasterizerState next = ReadStruct<RasterizerState>(stream, ref pos);
                    ApplyRasterState(in next);
                    _raster = next;
                    _rasterInitialized = true;
                    break;
                }
                case CommandOpcode.SetShader:
                {
                    object? shader = objects[ReadU16(stream, ref pos)];
                    _boundShader = shader switch
                    {
                        null => null,
                        ShaderVariant variant => variant.Bytecode != null ? GetOrCreateShader(variant.Bytecode) : null,
                        CompiledShaderBytecode bytecode => GetOrCreateShader(bytecode),
                        _ => null,
                    };
                    _boundShaderId = shader?.GetHashCode() ?? 0;
                    _pendingDirectTextures.Clear();
                    _directUniforms.Clear();
                    break;
                }
                case CommandOpcode.SetProperties:
                {
                    _boundProperties = (PropertyState?)objects[ReadU16(stream, ref pos)];
                    _boundShaderDefaults = null;
                    break;
                }
                case CommandOpcode.SetMaterialProperties:
                {
                    _boundProperties = (PropertyState?)objects[ReadU16(stream, ref pos)];
                    _boundShaderDefaults = (Shader?)objects[ReadU16(stream, ref pos)];
                    break;
                }
                case CommandOpcode.ClearProperties:
                {
                    _boundProperties = null;
                    _boundShaderDefaults = null;
                    break;
                }
                case CommandOpcode.SetInstanceProperties:
                {
                    _boundInstanceProperties = (PropertyState?)objects[ReadU16(stream, ref pos)];
                    break;
                }
                case CommandOpcode.ClearInstanceProperties:
                {
                    _boundInstanceProperties = null;
                    break;
                }
                case CommandOpcode.SetGlobalTexture:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var tex = (Texture2D?)objects[ReadU16(stream, ref pos)];
                    if (tex != null) PropertyState.s_globalTextures[name] = tex;
                    else PropertyState.s_globalTextures.TryRemove(name, out _);
                    break;
                }
                case CommandOpcode.ClearGlobalTexture:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.s_globalTextures.TryRemove(name, out _);
                    PropertyState.s_globalTextures3D.TryRemove(name, out _);
                    PropertyState.s_globalTextures2DArray.TryRemove(name, out _);
                    PropertyState.s_globalTexturesCube.TryRemove(name, out _);
                    break;
                }
                case CommandOpcode.SetGlobalInt:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.s_globalInts[name] = ReadI32(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetGlobalFloat:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.s_globalFloats[name] = ReadF32(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetGlobalVec2:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.s_globalVectors2[name] = ReadStruct<Float2>(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetGlobalVec3:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.s_globalVectors3[name] = ReadStruct<Float3>(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetGlobalVec4:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.SetGlobalVector4Internal(name, ReadStruct<Float4>(stream, ref pos));
                    break;
                }
                case CommandOpcode.SetGlobalColor:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.SetGlobalColorInternal(name, ReadStruct<Color>(stream, ref pos));
                    break;
                }
                case CommandOpcode.SetGlobalMatrix:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    PropertyState.s_globalMatrices[name] = ReadStruct<Float4x4>(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetGlobalMatrices:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var values = (Float4x4[])objects[ReadU16(stream, ref pos)]!;
                    PropertyState.SetGlobalMatricesInternal(name, values);
                    break;
                }
                case CommandOpcode.SetGlobalBuffer:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var buf = (GraphicsBuffer)objects[ReadU16(stream, ref pos)]!;
                    uint binding = ReadU32(stream, ref pos);
                    PropertyState.s_globalBuffers[name] = buf;
                    PropertyState.s_globalBufferBindings[name] = binding;
                    break;
                }
                case CommandOpcode.SetGlobalTexture3D:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var tex = (Texture3D?)objects[ReadU16(stream, ref pos)];
                    if (tex != null) PropertyState.s_globalTextures3D[name] = tex;
                    else PropertyState.s_globalTextures3D.TryRemove(name, out _);
                    break;
                }
                case CommandOpcode.SetGlobalTextureCube:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var tex = (Cubemap?)objects[ReadU16(stream, ref pos)];
                    if (tex != null) PropertyState.s_globalTexturesCube[name] = tex;
                    else PropertyState.s_globalTexturesCube.TryRemove(name, out _);
                    break;
                }
                case CommandOpcode.SetGlobalTexture2DArray:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var tex = (Texture2DArray?)objects[ReadU16(stream, ref pos)];
                    if (tex != null) PropertyState.s_globalTextures2DArray[name] = tex;
                    else PropertyState.s_globalTextures2DArray.TryRemove(name, out _);
                    break;
                }
                case CommandOpcode.SetGlobalFloatArray:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var values = (float[]?)objects[ReadU16(stream, ref pos)];
                    PropertyState.SetGlobalFloatArrayInternal(name, values);
                    break;
                }
                case CommandOpcode.SetGlobalVectorArray:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var values = (Float4[]?)objects[ReadU16(stream, ref pos)];
                    PropertyState.SetGlobalVectorArrayInternal(name, values);
                    break;
                }
                case CommandOpcode.ClearAllGlobals:
                {
                    PropertyState.ClearGlobalsInternal();
                    break;
                }
                case CommandOpcode.SetUniformFloat:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    _directUniforms[name] = ReadF32(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetUniformInt:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    _directUniforms[name] = ReadI32(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetUniformVec2:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    _directUniforms[name] = new Float2(ReadF32(stream, ref pos), ReadF32(stream, ref pos));
                    break;
                }
                case CommandOpcode.SetUniformVec3:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    _directUniforms[name] = new Float3(ReadF32(stream, ref pos), ReadF32(stream, ref pos), ReadF32(stream, ref pos));
                    break;
                }
                case CommandOpcode.SetUniformVec4:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    _directUniforms[name] = new Float4(
                        ReadF32(stream, ref pos), ReadF32(stream, ref pos),
                        ReadF32(stream, ref pos), ReadF32(stream, ref pos));
                    break;
                }
                case CommandOpcode.SetUniformMatrix:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    _directUniforms[name] = ReadStruct<Float4x4>(stream, ref pos);
                    break;
                }
                case CommandOpcode.SetUniformMatrixArray:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    uint count = ReadU32(stream, ref pos);
                    var blob = ReadBlob<Float4x4>(stream, ref pos, store);
                    _directUniforms[name] = blob.Slice(0, (int)count).ToArray();
                    break;
                }
                case CommandOpcode.SetUniformTexture:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var tex = (GraphicsTexture?)objects[ReadU16(stream, ref pos)];
                    byte decode = ReadU8(stream, ref pos);
                    int index = 0;
                    for (; index < _pendingDirectTextures.Count; index++)
                        if (_pendingDirectTextures[index].Name == name) break;
                    if (index < _pendingDirectTextures.Count)
                        _pendingDirectTextures[index] = (name, tex, decode);
                    else
                        _pendingDirectTextures.Add((name, tex, decode));
                    break;
                }
                case CommandOpcode.SetUniformBuffer:
                {
                    string name = (string)objects[ReadU16(stream, ref pos)]!;
                    var buf = (GraphicsBuffer?)objects[ReadU16(stream, ref pos)];
                    uint binding = ReadU32(stream, ref pos);
                    if (buf != null && _resources.Buffers.TryGetValue(buf.Handle, out D3D11BufferResource? res))
                    {
                        ID3D11Buffer* cb = res.Buffer.Get();
                        _state.SetVsConstantBuffer(binding, cb);
                        _state.SetPsConstantBuffer(binding, cb);
                        _state.SetCsConstantBuffer(binding, cb);
                    }
                    break;
                }
                case CommandOpcode.UpdateBuffer:
                {
                    var buf = (GraphicsBuffer?)objects[ReadU16(stream, ref pos)];
                    uint dstOffset = ReadU32(stream, ref pos);
                    var blob = ReadBlob<byte>(stream, ref pos, store);
                    if (buf != null) UpdateBufferResource(buf, dstOffset, blob);
                    break;
                }
                case CommandOpcode.UpdateTexture:
                {
                    var tex = (GraphicsTexture?)objects[ReadU16(stream, ref pos)];
                    int x = ReadI32(stream, ref pos);
                    int y = ReadI32(stream, ref pos);
                    uint w = ReadU32(stream, ref pos);
                    uint h = ReadU32(stream, ref pos);
                    int mip = ReadI32(stream, ref pos);
                    var blob = ReadBlob<byte>(stream, ref pos, store);
                    if (tex != null) UpdateTextureResource(tex, mip, x, y, w, h, blob);
                    break;
                }
                case CommandOpcode.GenerateMipmap:
                {
                    var tex = (GraphicsTexture?)objects[ReadU16(stream, ref pos)];
                    if (tex != null) GenerateMipmapResource(tex);
                    break;
                }
                case CommandOpcode.DrawIndexed:
                {
                    var vao = (GraphicsVertexArray?)objects[ReadU16(stream, ref pos)];
                    Topology topo = (Topology)ReadU8(stream, ref pos);
                    uint indexCount = ReadU32(stream, ref pos);
                    uint startIndex = ReadU32(stream, ref pos);
                    int baseVertex = ReadI32(stream, ref pos);
                    bool i32 = ReadU8(stream, ref pos) != 0;
                    DoDrawIndexed(vao, topo, indexCount, 1, startIndex, baseVertex, i32, 0);
                    break;
                }
                case CommandOpcode.DrawIndexedInstanced:
                {
                    var vao = (GraphicsVertexArray?)objects[ReadU16(stream, ref pos)];
                    Topology topo = (Topology)ReadU8(stream, ref pos);
                    uint indexCount = ReadU32(stream, ref pos);
                    uint instanceCount = ReadU32(stream, ref pos);
                    uint startIndex = ReadU32(stream, ref pos);
                    int baseVertex = ReadI32(stream, ref pos);
                    bool i32 = ReadU8(stream, ref pos) != 0;
                    uint firstInstance = ReadU32(stream, ref pos);
                    DoDrawIndexed(vao, topo, indexCount, instanceCount, startIndex, baseVertex, i32, firstInstance);
                    break;
                }
                case CommandOpcode.DrawArrays:
                {
                    var vao = (GraphicsVertexArray?)objects[ReadU16(stream, ref pos)];
                    Topology topo = (Topology)ReadU8(stream, ref pos);
                    int first = ReadI32(stream, ref pos);
                    uint count = ReadU32(stream, ref pos);
                    DoDrawArrays(vao, topo, first, count);
                    break;
                }
                case CommandOpcode.CreateBuffer:
                {
                    var buf = (GraphicsBuffer)objects[ReadU16(stream, ref pos)]!;
                    bool dynamic = ReadU8(stream, ref pos) != 0;
                    var data = ReadBlob<byte>(stream, ref pos, store);
                    CreateBufferResource(buf, dynamic, data);
                    break;
                }
                case CommandOpcode.DisposeBuffer:
                {
                    var buf = (GraphicsBuffer)objects[ReadU16(stream, ref pos)]!;
                    DisposeBufferResource(buf);
                    break;
                }
                case CommandOpcode.CreateTexture:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    CreateTextureResource(tex);
                    break;
                }
                case CommandOpcode.DisposeTexture:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    DisposeTextureResource(tex);
                    break;
                }
                case CommandOpcode.AllocateTexture2D:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    int mip = ReadI32(stream, ref pos);
                    uint w = ReadU32(stream, ref pos);
                    uint h = ReadU32(stream, ref pos);
                    int border = ReadI32(stream, ref pos);
                    var data = ReadBlob<byte>(stream, ref pos, store);
                    AllocateTexture2DResource(tex, mip, w, h, border, data);
                    break;
                }
                case CommandOpcode.AllocateTextureCubeFace:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    int face = ReadI32(stream, ref pos);
                    int mip = ReadI32(stream, ref pos);
                    uint size = ReadU32(stream, ref pos);
                    var data = ReadBlob<byte>(stream, ref pos, store);
                    AllocateTextureCubeFaceResource(tex, face, mip, size, data);
                    break;
                }
                case CommandOpcode.AllocateTexture3D:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    int mip = ReadI32(stream, ref pos);
                    uint w = ReadU32(stream, ref pos);
                    uint h = ReadU32(stream, ref pos);
                    uint d = ReadU32(stream, ref pos);
                    var data = ReadBlob<byte>(stream, ref pos, store);
                    AllocateTexture3DResource(tex, mip, w, h, d, data);
                    break;
                }
                case CommandOpcode.UpdateTexture3D:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    int mip = ReadI32(stream, ref pos);
                    int x = ReadI32(stream, ref pos);
                    int y = ReadI32(stream, ref pos);
                    int z = ReadI32(stream, ref pos);
                    uint w = ReadU32(stream, ref pos);
                    uint h = ReadU32(stream, ref pos);
                    uint d = ReadU32(stream, ref pos);
                    var data = ReadBlob<byte>(stream, ref pos, store);
                    UpdateTexture3DResource(tex, mip, x, y, z, w, h, d, data);
                    break;
                }
                case CommandOpcode.SetTextureWrap:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    byte axis = ReadU8(stream, ref pos);
                    var mode = (TextureWrap)ReadU8(stream, ref pos);
                    SetTextureWrapResource(tex, axis, mode);
                    break;
                }
                case CommandOpcode.SetTextureSamplerParametersOp:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    float mipBias = ReadF32(stream, ref pos);
                    int anisoLevel = ReadI32(stream, ref pos);
                    SetTextureSamplerParametersResource(tex, mipBias, anisoLevel);
                    break;
                }
                case CommandOpcode.SetTextureFiltersOp:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    var min = (TextureMin)ReadU8(stream, ref pos);
                    var mag = (TextureMag)ReadU8(stream, ref pos);
                    SetTextureFiltersResource(tex, min, mag);
                    break;
                }
                case CommandOpcode.SetTextureCompareMode:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    bool enabled = ReadU8(stream, ref pos) != 0;
                    SetTextureCompareModeResource(tex, enabled);
                    break;
                }
                case CommandOpcode.GetTextureData:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    int mip = ReadI32(stream, ref pos);
                    var destination = (byte[])objects[ReadU16(stream, ref pos)]!;
                    unsafe
                    {
                        fixed (byte* pDst = destination)
                            ReadTextureData(tex, mip, pDst, destination.Length);
                    }
                    break;
                }
                case CommandOpcode.GetTextureCubeFaceData:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    int face = ReadI32(stream, ref pos);
                    int mip = ReadI32(stream, ref pos);
                    var destination = (byte[])objects[ReadU16(stream, ref pos)]!;
                    unsafe
                    {
                        fixed (byte* pDst = destination)
                            ReadTextureCubeFaceData(tex, face, mip, pDst, destination.Length);
                    }
                    break;
                }
                case CommandOpcode.GetTextureDataPtr:
                {
                    var tex = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    int mip = ReadI32(stream, ref pos);
                    long raw = ReadI64(stream, ref pos);
                    unsafe
                    {
                        // Caller guarantees a buffer large enough for the full mip.
                        ReadTextureData(tex, mip, (void*)(nint)raw, int.MaxValue);
                    }
                    break;
                }
                case CommandOpcode.CreateVertexArrayOp:
                {
                    var vao = (GraphicsVertexArray)objects[ReadU16(stream, ref pos)]!;
                    CreateVertexArrayResource(vao);
                    break;
                }
                case CommandOpcode.DisposeVertexArray:
                {
                    var vao = (GraphicsVertexArray)objects[ReadU16(stream, ref pos)]!;
                    DisposeVertexArrayResource(vao);
                    break;
                }
                case CommandOpcode.CreateFramebufferOp:
                {
                    var fb = (GraphicsFrameBuffer)objects[ReadU16(stream, ref pos)]!;
                    CreateFramebufferResource(fb);
                    break;
                }
                case CommandOpcode.DisposeFramebuffer:
                {
                    var fb = (GraphicsFrameBuffer)objects[ReadU16(stream, ref pos)]!;
                    DisposeFramebufferResource(fb);
                    break;
                }
                case CommandOpcode.CompileShader:
                {
                    // Modern backends compile HLSL via ShaderVariant/CompiledShaderBytecode;
                    // GraphicsProgram carries GLSL and is unused on D3D11.
                    _ = objects[ReadU16(stream, ref pos)];
                    break;
                }
                case CommandOpcode.DisposeShader:
                {
                    var program = (GraphicsProgram)objects[ReadU16(stream, ref pos)]!;
                    if (_resources.Shaders.Remove(program.ID, out D3D11ShaderResource? shader))
                    {
                        shader.Dispose();
                        _state.Invalidate();
                    }
                    break;
                }
                case CommandOpcode.BeginSample:
                {
                    _ = objects[ReadU16(stream, ref pos)];
                    break;
                }
                case CommandOpcode.EndSample:
                {
                    // no-op
                    break;
                }
                case CommandOpcode.ResolveTexture:
                {
                    var src = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    var dst = (GraphicsTexture)objects[ReadU16(stream, ref pos)]!;
                    ResolveTextureResource(src, dst);
                    break;
                }
                case CommandOpcode.SetComputeShader:
                {
                    var variant = (ShaderVariant?)objects[ReadU16(stream, ref pos)];
                    _boundComputeShader = variant?.Bytecode != null ? GetOrCreateShader(variant.Bytecode) : null;
                    _boundComputeShaderId = variant?.Bytecode?.GetHashCode() ?? 0;
                    _directUniforms.Clear();
                    _pendingDirectTextures.Clear();
                    break;
                }
                case CommandOpcode.DispatchCompute:
                {
                    uint gx = ReadU32(stream, ref pos);
                    uint gy = ReadU32(stream, ref pos);
                    uint gz = ReadU32(stream, ref pos);
                    DoDispatchCompute(gx, gy, gz);
                    break;
                }
                case CommandOpcode.DispatchIndirect:
                {
                    var args = (GraphicsBuffer?)objects[ReadU16(stream, ref pos)];
                    uint offset = ReadU32(stream, ref pos);
                    DoDispatchIndirect(args, offset);
                    break;
                }
                case CommandOpcode.DrawIndexedIndirect:
                {
                    var vao = (GraphicsVertexArray?)objects[ReadU16(stream, ref pos)];
                    var topo = (Topology)ReadU8(stream, ref pos);
                    var args = (GraphicsBuffer?)objects[ReadU16(stream, ref pos)];
                    uint offset = ReadU32(stream, ref pos);
                    bool i32 = ReadU8(stream, ref pos) != 0;
                    DoDrawIndexedIndirect(vao, topo, args, offset, i32);
                    break;
                }
                case CommandOpcode.ResourceBarrier:
                {
                    // D3D11 immediate context has no explicit barriers; consume the payload.
                    _ = ReadU8(stream, ref pos);
                    _ = objects[ReadU16(stream, ref pos)];
                    break;
                }
                case CommandOpcode.BeginOcclusionQuery:
                {
                    ulong queryId = unchecked((ulong)ReadI64(stream, ref pos));
                    BeginOcclusionQuery(queryId);
                    break;
                }
                case CommandOpcode.EndOcclusionQuery:
                {
                    ulong queryId = unchecked((ulong)ReadI64(stream, ref pos));
                    EndOcclusionQuery(queryId);
                    break;
                }
                default:
                    throw new NotSupportedException($"Unknown D3D11 command opcode: {op}");
            }
        }
    }

    // ─────────────────────── Pipeline state ───────────────────────

    private static bool RasterStatesEqual(in RasterizerState a, in RasterizerState b)
    {
        return a.DepthTest == b.DepthTest && a.DepthWrite == b.DepthWrite && a.Depth == b.Depth
            && a.DoBlend == b.DoBlend && a.BlendSrc == b.BlendSrc && a.BlendDst == b.BlendDst
            && a.Blend == b.Blend && a.BlendSrcAlpha == b.BlendSrcAlpha && a.BlendDstAlpha == b.BlendDstAlpha
            && a.BlendAlpha == b.BlendAlpha && a.CullFace == b.CullFace && a.Winding == b.Winding
            && a.FillMode == b.FillMode && a.ColorMask == b.ColorMask
            && a.StencilEnabled == b.StencilEnabled && a.StencilFunc == b.StencilFunc
            && a.StencilRef == b.StencilRef && a.StencilReadMask == b.StencilReadMask
            && a.StencilWriteMask == b.StencilWriteMask
            && a.StencilPassOp == b.StencilPassOp && a.StencilFailOp == b.StencilFailOp
            && a.StencilZFailOp == b.StencilZFailOp;
    }

    private void ApplyRasterState(in RasterizerState state)
    {
        if (_rasterInitialized && _rasterScissorEnabled == _scissorEnabled && RasterStatesEqual(in _raster, in state))
            return;
        _rasterScissorEnabled = _scissorEnabled;

        ID3D11Device* device = _device.Get();
        ID3D11DeviceContext* ctx = _context.Get();

        var rasterDesc = new D3D11_RASTERIZER_DESC
        {
            FillMode = state.FillMode == RasterizerState.FillModeKind.Wireframe
                ? D3D11_FILL_MODE.D3D11_FILL_WIREFRAME
                : D3D11_FILL_MODE.D3D11_FILL_SOLID,
            CullMode = D3D11Formats.ToCullMode(state.CullFace),
            // D3D11 viewport flips Y relative to OpenGL window coordinates, so an engine
            // CW front face in NDC appears CCW in D3D11 screen space.
            FrontCounterClockwise = state.Winding == RasterizerState.WindingOrder.CW,
            DepthBias = 0,
            DepthBiasClamp = 0f,
            SlopeScaledDepthBias = 0f,
            DepthClipEnable = true,
            ScissorEnable = _scissorEnabled,
            MultisampleEnable = true,
            AntialiasedLineEnable = false,
        };

        ComPtr<ID3D11RasterizerState> newRaster = default;
        device->CreateRasterizerState(&rasterDesc, newRaster.GetAddressOf()).ThrowIfFailed();
        _rasterizerState.Dispose();
        _rasterizerState = newRaster.Move();
        _state.SetRasterizerState(_rasterizerState.Get());

        var blendDesc = new D3D11_BLEND_DESC { AlphaToCoverageEnable = false, IndependentBlendEnable = false };
        D3D11_RENDER_TARGET_BLEND_DESC rtBlend = new()
        {
            BlendEnable = state.DoBlend,
            SrcBlend = D3D11Formats.ToBlend(state.BlendSrc),
            DestBlend = D3D11Formats.ToBlend(state.BlendDst),
            BlendOp = D3D11Formats.ToBlendOp(state.Blend),
            SrcBlendAlpha = D3D11Formats.ToBlend(state.BlendSrcAlpha),
            DestBlendAlpha = D3D11Formats.ToBlend(state.BlendDstAlpha),
            BlendOpAlpha = D3D11Formats.ToBlendOp(state.BlendAlpha),
            RenderTargetWriteMask = D3D11Formats.ToColorWriteMask(state.ColorMask),
        };
        for (int i = 0; i < 8; i++)
            blendDesc.RenderTarget[i] = rtBlend;

        ComPtr<ID3D11BlendState> newBlend = default;
        device->CreateBlendState(&blendDesc, newBlend.GetAddressOf()).ThrowIfFailed();
        _blendState.Dispose();
        _blendState = newBlend.Move();
        _state.SetBlendState(_blendState.Get(), null, 0xFFFFFFFF);

        var stencilOp = new D3D11_DEPTH_STENCILOP_DESC
        {
            StencilFailOp = D3D11Formats.ToStencilOp(state.StencilFailOp),
            StencilDepthFailOp = D3D11Formats.ToStencilOp(state.StencilZFailOp),
            StencilPassOp = D3D11Formats.ToStencilOp(state.StencilPassOp),
            StencilFunc = D3D11Formats.ToComparison(state.StencilFunc),
        };
        var depthDesc = new D3D11_DEPTH_STENCIL_DESC
        {
            DepthEnable = state.DepthTest,
            DepthWriteMask = state.DepthWrite
                ? D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ALL
                : D3D11_DEPTH_WRITE_MASK.D3D11_DEPTH_WRITE_MASK_ZERO,
            DepthFunc = D3D11Formats.ToComparison(state.Depth),
            StencilEnable = state.StencilEnabled,
            StencilReadMask = (byte)state.StencilReadMask,
            StencilWriteMask = (byte)state.StencilWriteMask,
            FrontFace = stencilOp,
            BackFace = stencilOp,
        };

        ComPtr<ID3D11DepthStencilState> newDepth = default;
        device->CreateDepthStencilState(&depthDesc, newDepth.GetAddressOf()).ThrowIfFailed();
        _depthStencilState.Dispose();
        _depthStencilState = newDepth.Move();
        _state.SetDepthStencilState(_depthStencilState.Get(), (uint)Math.Max(0, state.StencilRef));
    }

    // ─────────────────────── Draw path ───────────────────────

    private bool PrepareGraphicsInput(GraphicsVertexArray? vao, Topology topo, bool i32)
    {
        D3D11ShaderResource? shader = _boundShader;
        if (vao == null || shader == null || shader.VertexShader.Get() == null)
            return false;

        D3D_PRIMITIVE_TOPOLOGY primitive = D3D11Formats.ToTopology(topo);
        if (primitive == D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_UNDEFINED)
            return false;

        PrepareDraw();

        ID3D11DeviceContext* ctx = _context.Get();
        _state.SetPrimitiveTopology(primitive);
        ComPtr<ID3D11InputLayout> layout = EnsureInputLayout(vao, shader);
        _state.SetInputLayout(layout.Get());

        uint stride = (uint)vao.Format.Size;
        uint offset = 0;
        ID3D11Buffer* vbo = GetVertexBuffer(vao.Vertices);
        _state.SetVertexBuffers(0, 1, &vbo, &stride, &offset);

        if (vao.VertexBuffers.Length > 1)
        {
            ID3D11Buffer** buffers = stackalloc ID3D11Buffer*[8];
            uint* strides = stackalloc uint[8];
            uint* offsets = stackalloc uint[8];
            int count = Math.Min(vao.VertexBuffers.Length, 8);
            for (int i = 0; i < count; i++)
            {
                buffers[i] = GetVertexBuffer(vao.VertexBuffers[i]);
                strides[i] = (uint)vao.Format.GetStreamStride(vao.Format.Streams[i].SourceStream);
                offsets[i] = 0;
            }
            _state.SetVertexBuffers(0, (uint)count, buffers, strides, offsets);
        }

        ID3D11Buffer* ibo = vao.Indices != null ? GetBuffer(vao.Indices) : null;
        _state.SetIndexBuffer(ibo, i32 ? DXGI_FORMAT.DXGI_FORMAT_R32_UINT : DXGI_FORMAT.DXGI_FORMAT_R16_UINT, 0);

        _state.SetVertexShader(shader.VertexShader.Get());
        _state.SetPixelShader(shader.PixelShader.Get());
        return true;
    }

    private void DoDrawIndexed(GraphicsVertexArray? vao, Topology topo, uint indexCount, uint instanceCount,
        uint startIndex, int baseVertex, bool i32, uint firstInstance)
    {
        if (indexCount == 0 || instanceCount == 0 || !PrepareGraphicsInput(vao, topo, i32))
            return;

        ID3D11DeviceContext* ctx = _context.Get();
        if (instanceCount == 1 && firstInstance == 0)
            ctx->DrawIndexed(indexCount, startIndex, baseVertex);
        else
            ctx->DrawIndexedInstanced(indexCount, instanceCount, startIndex, baseVertex, firstInstance);
    }

    private void DoDrawArrays(GraphicsVertexArray? vao, Topology topo, int first, uint count)
    {
        if (count == 0 || !PrepareGraphicsInput(vao, topo, false))
            return;

        ID3D11DeviceContext* ctx = _context.Get();
        ctx->Draw(count, (uint)Math.Max(0, first));
    }

    private void DoDrawIndexedIndirect(GraphicsVertexArray? vao, Topology topo, GraphicsBuffer? args,
        uint offset, bool i32)
    {
        ID3D11Buffer* argBuffer = GetBuffer(args);
        if (argBuffer == null || !PrepareGraphicsInput(vao, topo, i32))
            return;

        // D3D11_DRAW_INDEXED_INSTANCED_INDIRECT_ARGS = 5 x uint/int:
        // IndexCountPerInstance, InstanceCount, StartIndexLocation, BaseVertexLocation, StartInstanceLocation.
        _context.Get()->DrawIndexedInstancedIndirect(argBuffer, offset);
    }

    // ─────────────────────── Compute path ───────────────────────

    private bool PrepareCompute()
    {
        D3D11ShaderResource? shader = _boundComputeShader;
        if (shader == null || shader.ComputeShader.Get() == null)
            return false;

        CollectUniforms();
        CollectTextures();
        CollectBuffers();

        ID3D11DeviceContext* ctx = _context.Get();
        BindConstantBuffers(ctx, shader, compute: true);
        BindShaderResources(ctx, shader, compute: true);
        _state.SetComputeShader(shader.ComputeShader.Get());
        return true;
    }

    private void DoDispatchCompute(uint x, uint y, uint z)
    {
        if (x == 0 || y == 0 || z == 0 || !PrepareCompute())
            return;
        _context.Get()->Dispatch(x, y, z);
    }

    private void DoDispatchIndirect(GraphicsBuffer? args, uint offset)
    {
        ID3D11Buffer* argBuffer = GetBuffer(args);
        if (argBuffer == null || !PrepareCompute())
            return;
        _context.Get()->DispatchIndirect(argBuffer, offset);
    }

    private ID3D11Buffer* GetBuffer(GraphicsBuffer? buf)
    {
        if (buf == null || !_resources.Buffers.TryGetValue(buf.Handle, out D3D11BufferResource? res))
            return null;
        return res.Buffer.Get();
    }

    private ID3D11Buffer* GetVertexBuffer(GraphicsBuffer? buf) => GetBuffer(buf);

    // ─────────────────────── Occlusion queries ───────────────────────

    private void BeginOcclusionQuery(ulong queryId)
    {
        var desc = new D3D11_QUERY_DESC { Query = D3D11_QUERY.D3D11_QUERY_OCCLUSION, MiscFlags = 0 };
        ComPtr<ID3D11Query> query = default;
        _device.Get()->CreateQuery(&desc, query.GetAddressOf()).ThrowIfFailed();
        _context.Get()->Begin((ID3D11Asynchronous*)query.Get());

        if (_activeOcclusionQueries.TryGetValue(queryId, out ComPtr<ID3D11Query> previous))
            previous.Dispose();
        _activeOcclusionQueries[queryId] = query.Move();
    }

    private void EndOcclusionQuery(ulong queryId)
    {
        if (!_activeOcclusionQueries.Remove(queryId, out ComPtr<ID3D11Query> query))
            return;
        _context.Get()->End((ID3D11Asynchronous*)query.Get());
        _pendingOcclusionQueries.Add((queryId, query));
        PollOcclusionQueries();
    }

    /// <summary>Polls retired D3D11 occlusion queries and publishes their ANY-samples-passed verdict.</summary>
    internal bool TryGetOcclusionQueryResult(ulong queryId, out bool passed)
    {
        PollOcclusionQueries();
        return _completedOcclusionQueries.TryGetValue(queryId, out passed);
    }

    private void PollOcclusionQueries()
    {
        if (_pendingOcclusionQueries.Count == 0)
            return;

        ID3D11DeviceContext* ctx = _context.Get();
        for (int i = _pendingOcclusionQueries.Count - 1; i >= 0; i--)
        {
            (ulong id, ComPtr<ID3D11Query> query) = _pendingOcclusionQueries[i];
            ulong samples = 0;
            // D3D11_GET_DATA_FLUSH (1) flushes the immediate context so the query can retire;
            // S_FALSE means the GPU has not finished the query yet.
            HRESULT hr = ctx->GetData((ID3D11Asynchronous*)query.Get(), &samples, (uint)sizeof(ulong), 1u);
            if (hr.Failure || hr == S_FALSE)
            {
                // Ensure the immediate context's deferred command buffer is submitted so the
                // query can retire even in headless / no-Present frames.
                ctx->Flush();
                continue;
            }

            _pendingOcclusionQueries.RemoveAt(i);
            query.Dispose();
            PublishOcclusionResult(id, samples > 0);
        }
    }

    private void PublishOcclusionResult(ulong queryId, bool passed)
    {
        _completedOcclusionQueries[queryId] = passed;
        _completedOcclusionOrder.Enqueue(queryId);
        while (_completedOcclusionOrder.Count > MaxCompletedOcclusionQueries)
            _completedOcclusionQueries.Remove(_completedOcclusionOrder.Dequeue());
    }

    // ─────────────────────── Uniform / texture binding ───────────────────────

    private readonly Dictionary<string, object?> _scratchUniforms = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GraphicsTexture?> _scratchTextures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, GraphicsBuffer?> _scratchBuffers = new(StringComparer.Ordinal);

    private void PrepareDraw()
    {
        if (!_rasterInitialized)
            ApplyRasterState(in _raster);

        D3D11ShaderResource? shader = _boundShader;
        if (shader == null)
            return;

        CollectUniforms();
        CollectTextures();
        CollectBuffers();

        ID3D11DeviceContext* ctx = _context.Get();
        BindConstantBuffers(ctx, shader, compute: false);
        BindShaderResources(ctx, shader, compute: false);
    }

    private void CollectUniforms()
    {
        _scratchUniforms.Clear();

        // Per-frame globals from the engine's GlobalUniformsData snapshot (cbuffer b0 layout).
        GlobalUniformsData g = GlobalUniforms.GetDataSnapshot();
        _scratchUniforms["xengine_MatV"] = g.xengine_MatV;
        _scratchUniforms["xengine_MatIV"] = g.xengine_MatIV;
        _scratchUniforms["xengine_MatP"] = g.xengine_MatP;
        _scratchUniforms["xengine_MatVP"] = g.xengine_MatVP;
        _scratchUniforms["xengine_PrevViewProj"] = g.xengine_PrevViewProj;
        _scratchUniforms["xengine_MatIP"] = g.xengine_MatIP;
        _scratchUniforms["xengine_MatIVP"] = g.xengine_MatIVP;
        _scratchUniforms["xengine_MatVP_NonJittered"] = g.xengine_MatVP_NonJittered;
        _scratchUniforms["_WorldSpaceCameraPos"] = new Float4(g._WorldSpaceCameraPos, g._padding0);
        _scratchUniforms["_padding0"] = g._padding0;
        _scratchUniforms["_ProjectionParams"] = g._ProjectionParams;
        _scratchUniforms["_ScreenParams"] = g._ScreenParams;
        _scratchUniforms["_CameraJitter"] = g._CameraJitter;
        _scratchUniforms["_CameraPreviousJitter"] = g._CameraPreviousJitter;
        _scratchUniforms["_Time"] = g._Time;
        _scratchUniforms["_SinTime"] = g._SinTime;
        _scratchUniforms["_CosTime"] = g._CosTime;
        _scratchUniforms["xengine_DeltaTime"] = g.xengine_DeltaTime;
        _scratchUniforms["_ColorSpaceParams"] = g._ColorSpaceParams;
        _scratchUniforms["_GlobalFogColor"] = g._GlobalFogColor;
        _scratchUniforms["_GlobalFogParams"] = g._GlobalFogParams;
        _scratchUniforms["_GlobalFogStates"] = g._GlobalFogStates;

        CopyGlobals();
        CopyProperties(_boundProperties);
        CopyProperties(_boundInstanceProperties);
        foreach (var kv in _directUniforms)
            _scratchUniforms[kv.Key] = kv.Value;
    }

    private void CopyGlobals()
    {
        foreach (var kv in PropertyState.s_globalFloats) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalInts) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalVectors2) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalVectors3) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalVectors4) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalColors) _scratchUniforms[kv.Key] = new Float4(kv.Value.R, kv.Value.G, kv.Value.B, kv.Value.A);
        foreach (var kv in PropertyState.s_globalMatrices) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalFloatArr) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalVector4Arr) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in PropertyState.s_globalMatrixArr)
        {
            var values = kv.Value;
            var converted = new Float4x4[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                Matrix4x4 m = values[i];
                converted[i] = new Float4x4(
                    new Float4(m.M11, m.M21, m.M31, m.M41),
                    new Float4(m.M12, m.M22, m.M32, m.M42),
                    new Float4(m.M13, m.M23, m.M33, m.M43),
                    new Float4(m.M14, m.M24, m.M34, m.M44));
            }
            _scratchUniforms[kv.Key] = converted;
        }
    }

    private void CopyProperties(PropertyState? state)
    {
        if (state == null) return;
        foreach (var kv in state._floats) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._ints) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._vectors2) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._vectors3) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._vectors4) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._colors) _scratchUniforms[kv.Key] = new Float4(kv.Value.R, kv.Value.G, kv.Value.B, kv.Value.A);
        foreach (var kv in state._matrices) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._floatArr) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._vector4Arr) _scratchUniforms[kv.Key] = kv.Value;
        foreach (var kv in state._matrixArr) _scratchUniforms[kv.Key] = kv.Value;
    }

    private void CollectTextures()
    {
        _scratchTextures.Clear();
        foreach (var kv in PropertyState.s_globalTextures) _scratchTextures[kv.Key] = kv.Value?.Handle;
        foreach (var kv in PropertyState.s_globalTextures3D) _scratchTextures[kv.Key] = kv.Value?.Handle;
        foreach (var kv in PropertyState.s_globalTextures2DArray) _scratchTextures[kv.Key] = kv.Value?.Handle;
        foreach (var kv in PropertyState.s_globalTexturesCube) _scratchTextures[kv.Key] = kv.Value?.Handle;

        CopyTextures(_boundProperties);
        foreach (var kv in _pendingDirectTextures)
            _scratchTextures[kv.Name] = kv.Tex;
    }

    private void CopyTextures(PropertyState? state)
    {
        if (state == null) return;
        foreach (var kv in state._textures)
            _scratchTextures[kv.Key] = kv.Value.ResWeak?.Handle;
        foreach (var kv in state._textures3D)
            _scratchTextures[kv.Key] = kv.Value.ResWeak?.Handle;
        foreach (var kv in state._textures2DArray)
            _scratchTextures[kv.Key] = kv.Value.ResWeak?.Handle;
        foreach (var kv in state._texturesCube)
            _scratchTextures[kv.Key] = kv.Value.ResWeak?.Handle;
    }

    private void CollectBuffers()
    {
        _scratchBuffers.Clear();
        foreach (var kv in PropertyState.s_globalBuffers)
            _scratchBuffers[kv.Key] = kv.Value;
        CopyBuffers(_boundProperties);
        CopyBuffers(_boundInstanceProperties);
        foreach (var kv in _directUniforms)
            if (kv.Value is GraphicsBuffer buf)
                _scratchBuffers[kv.Key] = buf;
    }

    private void CopyBuffers(PropertyState? state)
    {
        if (state == null) return;
        foreach (var kv in state._buffers)
            _scratchBuffers[kv.Key] = kv.Value;
    }

    private void BindConstantBuffers(ID3D11DeviceContext* ctx, D3D11ShaderResource shader, bool compute)
    {
        if (compute)
        {
            BindStageConstantBuffers(ctx, shader.Reflection.Compute.ConstantBuffers, shader.ComputeCB, vs: false, ps: false, cs: true);
            return;
        }
        BindStageConstantBuffers(ctx, shader.Reflection.Vertex.ConstantBuffers, shader.VertexCB, vs: true, ps: false, cs: false);
        BindStageConstantBuffers(ctx, shader.Reflection.Fragment.ConstantBuffers, shader.PixelCB, vs: false, ps: true, cs: false);
    }

    private void BindStageConstantBuffers(
        ID3D11DeviceContext* ctx,
        Dictionary<int, D3D11ConstantBufferInfo> reflected,
        D3D11ConstantBufferSet set,
        bool vs,
        bool ps,
        bool cs)
    {
        foreach (var kv in reflected)
        {
            if (!set.Buffers.TryGetValue(kv.Key, out ComPtr<ID3D11Buffer> cb) ||
                !set.Staging.TryGetValue(kv.Key, out byte[]? staging))
                continue;

            Array.Clear(staging);
            for (int i = 0; i < kv.Value.Variables.Count; i++)
                WriteVariable(staging, kv.Value.Variables[i]);

            bool dirty = !set.LastUploaded.TryGetValue(kv.Key, out byte[]? last) ||
                         !last.AsSpan().SequenceEqual(staging);
            if (dirty)
            {
                fixed (byte* pData = staging)
                    ctx->UpdateSubresource((ID3D11Resource*)cb.Get(), 0, null, pData, (uint)staging.Length, 0);
                set.LastUploaded[kv.Key] = (byte[])staging.Clone();
                _state.CbufferUploads++;
            }
            else
                _state.CbufferUploadSkips++;

            ID3D11Buffer* ptr = cb.Get();
            if (vs) _state.SetVsConstantBuffer((uint)kv.Key, ptr);
            if (ps) _state.SetPsConstantBuffer((uint)kv.Key, ptr);
            if (cs) _state.SetCsConstantBuffer((uint)kv.Key, ptr);
        }
    }

    private void WriteVariable(byte[] staging, D3D11VariableDesc var)
    {
        if (!_scratchUniforms.TryGetValue(var.Name, out object? value) || value == null)
            return;
        int offset = var.Offset;
        if (offset < 0 || offset >= staging.Length)
            return;

        switch (value)
        {
            case float f when var.Class == D3D_SHADER_VARIABLE_CLASS.D3D_SVC_SCALAR:
                WriteScalar(staging, offset, f, var.ScalarType);
                break;
            case int i when var.Class == D3D_SHADER_VARIABLE_CLASS.D3D_SVC_SCALAR:
                WriteScalar(staging, offset, i, var.ScalarType);
                break;
            case float f when var.Class == D3D_SHADER_VARIABLE_CLASS.D3D_SVC_VECTOR:
            {
                int components = Math.Clamp(var.Size / 4, 1, 4);
                for (int c = 0; c < components; c++)
                    WriteScalar(staging, offset + c * 4, f, var.ScalarType);
                break;
            }
            case int i when var.Class == D3D_SHADER_VARIABLE_CLASS.D3D_SVC_VECTOR:
            {
                int components = Math.Clamp(var.Size / 4, 1, 4);
                for (int c = 0; c < components; c++)
                    WriteScalar(staging, offset + c * 4, i, var.ScalarType);
                break;
            }
            case Float2 v2:
                WriteFloat2(staging, offset, v2);
                break;
            case Float3 v3:
                WriteFloat3(staging, offset, v3);
                break;
            case Float4 v4:
                WriteFloat4(staging, offset, v4);
                break;
            case Float4x4 m:
                if (var.Size >= 64 && offset + 64 <= staging.Length)
                {
                    Float4* p = &m.c0;
                    Unsafe.CopyBlockUnaligned(ref staging[offset], ref *(byte*)p, 64);
                }
                break;
            case float[] arr when var.Class == D3D_SHADER_VARIABLE_CLASS.D3D_SVC_SCALAR:
            {
                int count = Math.Min(var.Elements > 0 ? var.Elements : arr.Length, arr.Length);
                int stride = var.Elements > 1 ? var.ElementSize : 4;
                for (int i = 0; i < count; i++)
                    WriteScalar(staging, offset + i * stride, arr[i], var.ScalarType);
                break;
            }
            case Float4[] arr:
            {
                int count = Math.Min(var.Elements > 0 ? var.Elements : arr.Length, arr.Length);
                int stride = var.Elements > 1 ? var.ElementSize : 16;
                for (int i = 0; i < count; i++)
                    WriteFloat4(staging, offset + i * stride, arr[i]);
                break;
            }
            case Float4x4[] arr:
            {
                int count = Math.Min(var.Elements > 0 ? var.Elements : arr.Length, arr.Length);
                int stride = var.Elements > 1 ? var.ElementSize : 64;
                for (int i = 0; i < count; i++)
                {
                    fixed (Float4* p = &arr[i].c0)
                        Unsafe.CopyBlockUnaligned(ref staging[offset + i * stride], ref *(byte*)p, 64);
                }
                break;
            }
        }
    }

    private static void WriteScalar(byte[] dst, int offset, float value, D3D_SHADER_VARIABLE_TYPE type)
    {
        if (offset + 4 > dst.Length) return;
        if (type == D3D_SHADER_VARIABLE_TYPE.D3D_SVT_INT || type == D3D_SHADER_VARIABLE_TYPE.D3D_SVT_UINT)
            Unsafe.WriteUnaligned(ref dst[offset], (int)value);
        else
            Unsafe.WriteUnaligned(ref dst[offset], value);
    }

    private static void WriteScalar(byte[] dst, int offset, int value, D3D_SHADER_VARIABLE_TYPE type)
    {
        if (offset + 4 > dst.Length) return;
        if (type == D3D_SHADER_VARIABLE_TYPE.D3D_SVT_FLOAT)
            Unsafe.WriteUnaligned(ref dst[offset], (float)value);
        else
            Unsafe.WriteUnaligned(ref dst[offset], value);
    }

    private static void WriteFloat2(byte[] dst, int offset, Float2 v)
    {
        if (offset + 8 > dst.Length) return;
        Unsafe.WriteUnaligned(ref dst[offset], v.X);
        Unsafe.WriteUnaligned(ref dst[offset + 4], v.Y);
    }

    private static void WriteFloat3(byte[] dst, int offset, Float3 v)
    {
        if (offset + 12 > dst.Length) return;
        Unsafe.WriteUnaligned(ref dst[offset], v.X);
        Unsafe.WriteUnaligned(ref dst[offset + 4], v.Y);
        Unsafe.WriteUnaligned(ref dst[offset + 8], v.Z);
    }

    private static void WriteFloat4(byte[] dst, int offset, Float4 v)
    {
        if (offset + 16 > dst.Length) return;
        Unsafe.WriteUnaligned(ref dst[offset], v.X);
        Unsafe.WriteUnaligned(ref dst[offset + 4], v.Y);
        Unsafe.WriteUnaligned(ref dst[offset + 8], v.Z);
        Unsafe.WriteUnaligned(ref dst[offset + 12], v.W);
    }

    private void BindShaderResources(ID3D11DeviceContext* ctx, D3D11ShaderResource shader, bool compute)
    {
        // SRVs (textures and structured/raw buffers) keyed by register(tN).
        foreach (var kv in shader.Reflection.Textures)
        {
            ID3D11ShaderResourceView* srv = null;
            if (_scratchBuffers.TryGetValue(kv.Value, out GraphicsBuffer? buf) &&
                buf != null && _resources.Buffers.TryGetValue(buf.Handle, out D3D11BufferResource? bufRes) &&
                bufRes.Srv.Get() != null)
            {
                srv = bufRes.Srv.Get();
            }
            else if (_scratchTextures.TryGetValue(kv.Value, out GraphicsTexture? tex) &&
                     tex != null && _resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res) &&
                     res.Srv.Get() != null)
            {
                srv = res.Srv.Get();
            }

            if (compute)
                _state.SetCsShaderResource((uint)kv.Key, srv);
            else
            {
                _state.SetPsShaderResource((uint)kv.Key, srv);
                _state.SetVsShaderResource((uint)kv.Key, srv);
            }
        }

        // Samplers keyed by register(sN). The engine names samplers "<texture>Sampler";
        // SM5.0 aliases the out-of-range SM6 samplers onto a shared register, so resolve
        // the sampler state from the texture associated with the sampler's name.
        foreach (var kv in shader.Reflection.Samplers)
        {
            ID3D11SamplerState* sampler = _whiteSampler.Get();
            string samplerName = kv.Value;
            string textureName = samplerName.EndsWith("Sampler", StringComparison.Ordinal)
                ? samplerName.Substring(0, samplerName.Length - "Sampler".Length)
                : samplerName;

            if (_scratchTextures.TryGetValue(textureName, out GraphicsTexture? tex) &&
                tex != null && _resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res) &&
                EnsureSampler(res).Get() != null)
            {
                sampler = res.Sampler.Get();
            }
            else if (_scratchTextures.TryGetValue(samplerName, out GraphicsTexture? direct) &&
                     direct != null && _resources.Textures.TryGetValue(direct.Handle, out D3D11TextureResource? directRes) &&
                     EnsureSampler(directRes).Get() != null)
            {
                sampler = directRes.Sampler.Get();
            }

            if (compute)
                _state.SetCsSampler((uint)kv.Key, sampler);
            else
            {
                _state.SetPsSampler((uint)kv.Key, sampler);
                _state.SetVsSampler((uint)kv.Key, sampler);
            }
        }

        if (compute)
        {
            // UAVs keyed by register(uN), resolved by name from PropertyState buffers.
            foreach (var kv in shader.Reflection.UnorderedAccessViews)
            {
                ID3D11UnorderedAccessView* uav = null;
                if (_scratchBuffers.TryGetValue(kv.Value, out GraphicsBuffer? buf) &&
                    buf != null && _resources.Buffers.TryGetValue(buf.Handle, out D3D11BufferResource? res) &&
                    res.Uav.Get() != null)
                {
                    uav = res.Uav.Get();
                }
                else if (_scratchTextures.TryGetValue(kv.Value, out GraphicsTexture? tex) &&
                         tex != null && _resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? texRes) &&
                         texRes.Uav.Get() != null)
                {
                    uav = texRes.Uav.Get();
                }
                _state.SetCsUnorderedAccessView((uint)kv.Key, uav);
            }
        }
    }

    internal string FormatStats() => _state.FormatStats();

    // ─────────────────────── Stream readers ───────────────────────

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static CommandOpcode ReadOpcode(ReadOnlySpan<byte> s, ref int pos)
    {
        var v = MemoryMarshal.Read<CommandOpcode>(s.Slice(pos));
        pos += sizeof(ushort);
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ReadU8(ReadOnlySpan<byte> s, ref int pos) { byte v = s[pos]; pos += 1; return v; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ushort ReadU16(ReadOnlySpan<byte> s, ref int pos) { var v = MemoryMarshal.Read<ushort>(s.Slice(pos)); pos += sizeof(ushort); return v; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ReadI32(ReadOnlySpan<byte> s, ref int pos) { var v = MemoryMarshal.Read<int>(s.Slice(pos)); pos += sizeof(int); return v; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadU32(ReadOnlySpan<byte> s, ref int pos) { var v = MemoryMarshal.Read<uint>(s.Slice(pos)); pos += sizeof(uint); return v; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float ReadF32(ReadOnlySpan<byte> s, ref int pos) { var v = MemoryMarshal.Read<float>(s.Slice(pos)); pos += sizeof(float); return v; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long ReadI64(ReadOnlySpan<byte> s, ref int pos) { var v = MemoryMarshal.Read<long>(s.Slice(pos)); pos += sizeof(long); return v; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T ReadStruct<T>(ReadOnlySpan<byte> s, ref int pos) where T : unmanaged
    {
        var v = MemoryMarshal.Read<T>(s.Slice(pos));
        pos += Unsafe.SizeOf<T>();
        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<T> ReadBlob<T>(ReadOnlySpan<byte> s, ref int pos, TransientStore store) where T : unmanaged
    {
        var r = ReadStruct<TransientStore.Ref>(s, ref pos);
        return store.Read<T>(r);
    }

    public void Dispose()
    {
        _rasterizerState.Dispose();
        _blendState.Dispose();
        _depthStencilState.Dispose();
        _whiteSrv.Dispose();
        _whiteSampler.Dispose();
        _whiteTexture.Dispose();
        foreach (var kv in _activeOcclusionQueries)
            kv.Value.Dispose();
        _activeOcclusionQueries.Clear();
        foreach (var entry in _pendingOcclusionQueries)
            entry.Query.Dispose();
        _pendingOcclusionQueries.Clear();
        _completedOcclusionQueries.Clear();
        _completedOcclusionOrder.Clear();
        _backBufferRtv.Dispose();
        _resources.Dispose();
    }
}
