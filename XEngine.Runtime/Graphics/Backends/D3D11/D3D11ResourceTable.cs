// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;

using XEngine.Runtime.RHI.Shaders;

using Vortice.Win32;
using Vortice.Win32.Graphics;
using static Vortice.Win32.Graphics.D3D11;

namespace XEngine.Runtime.Backends.D3D11;

/// <summary>A D3D11 buffer plus the CPU-side description needed for updates and binds.</summary>
internal sealed class D3D11BufferResource : IDisposable
{
    public ComPtr<ID3D11Buffer> Buffer;
    public ComPtr<ID3D11ShaderResourceView> Srv;
    public ComPtr<ID3D11UnorderedAccessView> Uav;
    public uint SizeInBytes;
    public D3D11_USAGE Usage;
    public D3D11_BIND_FLAG BindFlags;

    public void Dispose()
    {
        Uav.Dispose();
        Srv.Dispose();
        Buffer.Dispose();
    }
}

/// <summary>
/// A D3D11 texture and all views/sampler derived from it. The engine's resource wrappers
/// carry a single <c>uint Handle</c>; the executor assigns a backend-local id on creation
/// and keeps the COM objects here.
/// </summary>
internal sealed class D3D11TextureResource : IDisposable
{
    public ComPtr<ID3D11Texture2D> Texture2D;
    public ComPtr<ID3D11Texture3D> Texture3D;
    public ComPtr<ID3D11ShaderResourceView> Srv;
    public ComPtr<ID3D11RenderTargetView> Rtv;
    public ComPtr<ID3D11DepthStencilView> Dsv;
    public ComPtr<ID3D11UnorderedAccessView> Uav;
    public ComPtr<ID3D11SamplerState> Sampler;

    public TextureType Type;
    public TextureImageFormat ImageFormat;
    public uint Width;
    public uint Height;
    public uint Depth = 1;
    public uint MipLevels = 1;
    public uint ArraySize = 1;
    public uint SampleCount = 1;
    public bool IsDepth;
    public bool MipmapsGenerated;
    public bool CanGenerateMips;

    // Sampler desc state (updated by SetTextureWrap / SetTextureFiltersOp / etc.).
    public D3D11_FILTER Filter = D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    public D3D11_TEXTURE_ADDRESS_MODE AddressU = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
    public D3D11_TEXTURE_ADDRESS_MODE AddressV = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
    public D3D11_TEXTURE_ADDRESS_MODE AddressW = D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP;
    public bool Comparison;
    public float MipLodBias;
    public int MaxAnisotropy = 1;

    public void InvalidateSampler() => Sampler.Dispose();

    public void Dispose()
    {
        Sampler.Dispose();
        Uav.Dispose();
        Dsv.Dispose();
        Rtv.Dispose();
        Srv.Dispose();
        Texture3D.Dispose();
        Texture2D.Dispose();
    }
}

/// <summary>Per-stage constant buffer objects, CPU staging bytes and last-uploaded bytes.</summary>
internal sealed class D3D11ConstantBufferSet : IDisposable
{
    public readonly Dictionary<int, ComPtr<ID3D11Buffer>> Buffers = [];
    public readonly Dictionary<int, byte[]> Staging = [];
    public readonly Dictionary<int, byte[]> LastUploaded = [];

    public void Dispose()
    {
        foreach (var kv in Buffers)
            kv.Value.Dispose();
        Buffers.Clear();
        Staging.Clear();
        LastUploaded.Clear();
    }
}

/// <summary>Compiled VS/PS/CS pair with its reflection and per-stage constant buffers.</summary>
internal sealed class D3D11ShaderResource : IDisposable
{
    public ComPtr<ID3D11VertexShader> VertexShader;
    public ComPtr<ID3D11PixelShader> PixelShader;
    public ComPtr<ID3D11ComputeShader> ComputeShader;
    public byte[] VertexBytecode = [];
    public byte[] FragmentBytecode = [];
    public byte[] ComputeBytecode = [];
    public D3D11ShaderReflectionInfo Reflection = new();

    // D3D11 binds constant buffers per shader stage; VS and PS may declare different
    // cbuffers at the same b-slot, so each stage owns its own buffer and staging bytes.
    public readonly D3D11ConstantBufferSet VertexCB = new();
    public readonly D3D11ConstantBufferSet PixelCB = new();
    public readonly D3D11ConstantBufferSet ComputeCB = new();

    /// <summary>Filter state used when sampling each reflected texture slot.</summary>
    public readonly Dictionary<int, D3D11TextureResource?> DefaultSamplers = [];

    public void Dispose()
    {
        VertexCB.Dispose();
        PixelCB.Dispose();
        ComputeCB.Dispose();
        ComputeShader.Dispose();
        PixelShader.Dispose();
        VertexShader.Dispose();
    }
}

/// <summary>Vertex array bindings and cached input layouts keyed by vertex shader id.</summary>
internal sealed class D3D11VertexArrayResource : IDisposable
{
    public readonly Dictionary<int, ComPtr<ID3D11InputLayout>> InputLayouts = [];

    public void Dispose()
    {
        foreach (var kv in InputLayouts)
            kv.Value.Dispose();
        InputLayouts.Clear();
    }
}

/// <summary>Render target views and optional depth-stencil view for a GraphicsFrameBuffer.</summary>
internal sealed class D3D11FramebufferResource : IDisposable
{
    public readonly ComPtr<ID3D11RenderTargetView>[] ColorRtvs = new ComPtr<ID3D11RenderTargetView>[8];
    public ComPtr<ID3D11DepthStencilView> Dsv;
    public uint Width;
    public uint Height;
    public int ColorCount;

    public void Dispose()
    {
        for (int i = 0; i < ColorRtvs.Length; i++)
            ColorRtvs[i].Dispose();
        Dsv.Dispose();
    }
}

/// <summary>
/// Owns the mapping from engine <c>uint Handle</c> values to D3D11 COM resources.
/// Every handle is non-zero; disposal removes the entry and calls Dispose on the COM wrappers.
/// </summary>
internal sealed class D3D11ResourceTable : IDisposable
{
    private uint _nextHandle = 1;

    public readonly Dictionary<uint, D3D11BufferResource> Buffers = [];
    public readonly Dictionary<uint, D3D11TextureResource> Textures = [];
    public readonly Dictionary<uint, D3D11VertexArrayResource> VertexArrays = [];
    public readonly Dictionary<uint, D3D11FramebufferResource> Framebuffers = [];
    public readonly Dictionary<int, D3D11ShaderResource> Shaders = [];
    public readonly Dictionary<CompiledShaderBytecodeHandle, D3D11ShaderResource> BytecodeShaders = [];

    public uint AllocateHandle()
    {
        uint h = _nextHandle++;
        if (h == 0) h = _nextHandle++;
        return h;
    }

    public void Dispose()
    {
        foreach (var r in Buffers.Values) r.Dispose();
        foreach (var r in Textures.Values) r.Dispose();
        foreach (var r in VertexArrays.Values) r.Dispose();
        foreach (var r in Framebuffers.Values) r.Dispose();
        foreach (var r in Shaders.Values) r.Dispose();
        foreach (var r in BytecodeShaders.Values) r.Dispose();
        Buffers.Clear();
        Textures.Clear();
        VertexArrays.Clear();
        Framebuffers.Clear();
        Shaders.Clear();
        BytecodeShaders.Clear();
    }
}

/// <summary>Reference-identity key for a compiled shader bytecode object.</summary>
internal readonly struct CompiledShaderBytecodeHandle : IEquatable<CompiledShaderBytecodeHandle>
{
    private readonly object _target;
    public CompiledShaderBytecodeHandle(object target) => _target = target;
    public bool Equals(CompiledShaderBytecodeHandle other) => ReferenceEquals(_target, other._target);
    public override bool Equals(object? obj) => obj is CompiledShaderBytecodeHandle other && Equals(other);
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(_target);
}
