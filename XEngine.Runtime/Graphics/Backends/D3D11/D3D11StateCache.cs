// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Text;

using Vortice.Win32.Graphics;
using static Vortice.Win32.Graphics.D3D;
using static Vortice.Win32.Graphics.D3D11;
using static Vortice.Win32.Graphics.DXGICommon;

namespace XEngine.Runtime.Backends.D3D11;

/// <summary>
/// Shadows the D3D11 immediate-context binding state so redundant set calls are skipped.
/// Every pipeline binding in <see cref="D3D11CommandExecutor"/> routes through here;
/// <see cref="Invalidate"/> is called whenever a COM object may be released or the
/// backbuffer view changes, so cached raw pointers can never alias a recycled object.
/// </summary>
internal sealed unsafe class D3D11StateCache
{
    private const int MaxSlots = 16;

    private readonly ID3D11DeviceContext* _ctx;

    // IA stage
    private D3D_PRIMITIVE_TOPOLOGY _topology = D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_UNDEFINED;
    private ID3D11InputLayout* _inputLayout;
    private readonly ID3D11Buffer*[] _vbs = new ID3D11Buffer*[8];
    private readonly uint[] _vbStrides = new uint[8];
    private readonly uint[] _vbOffsets = new uint[8];
    private uint _vbCount;
    private ID3D11Buffer* _ib;
    private DXGI_FORMAT _ibFormat;
    private uint _ibOffset;

    // Shader stages
    private ID3D11VertexShader* _vs;
    private ID3D11PixelShader* _ps;
    private ID3D11ComputeShader* _cs;

    private readonly ID3D11Buffer*[] _vsCb = new ID3D11Buffer*[MaxSlots];
    private readonly ID3D11Buffer*[] _psCb = new ID3D11Buffer*[MaxSlots];
    private readonly ID3D11Buffer*[] _csCb = new ID3D11Buffer*[MaxSlots];
    private readonly ID3D11ShaderResourceView*[] _vsSrv = new ID3D11ShaderResourceView*[MaxSlots];
    private readonly ID3D11ShaderResourceView*[] _psSrv = new ID3D11ShaderResourceView*[MaxSlots];
    private readonly ID3D11ShaderResourceView*[] _csSrv = new ID3D11ShaderResourceView*[MaxSlots];
    private readonly ID3D11SamplerState*[] _vsSampler = new ID3D11SamplerState*[MaxSlots];
    private readonly ID3D11SamplerState*[] _psSampler = new ID3D11SamplerState*[MaxSlots];
    private readonly ID3D11SamplerState*[] _csSampler = new ID3D11SamplerState*[MaxSlots];
    private readonly ID3D11UnorderedAccessView*[] _csUav = new ID3D11UnorderedAccessView*[MaxSlots];

    // RS stage
    private ID3D11RasterizerState* _rasterizer;
    private D3D11_VIEWPORT _viewport;
    private bool _viewportSet;
    private Vortice.Win32.Numerics.Rect _scissor;
    private bool _scissorSet;

    // OM stage
    private readonly ID3D11RenderTargetView*[] _rtvs = new ID3D11RenderTargetView*[8];
    private uint _rtvCount;
    private ID3D11DepthStencilView* _dsv;
    private ID3D11BlendState* _blend;
    private readonly float[] _blendFactor = [0f, 0f, 0f, 0f];
    private bool _blendFactorSet;
    private uint _sampleMask = 0xFFFFFFFF;
    private ID3D11DepthStencilState* _depthStencil;
    private uint _stencilRef;

    public long ApiCalls;
    public long SkippedCalls;
    public long CbufferUploads;
    public long CbufferUploadSkips;
    public long Invalidations;

    public D3D11StateCache(ID3D11DeviceContext* context) => _ctx = context;

    /// <summary>Drops all shadowed bindings after a COM object release or view replacement.</summary>
    public void Invalidate()
    {
        Invalidations++;
        _topology = D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_UNDEFINED;
        _inputLayout = null;
        Array.Clear(_vbs);
        Array.Clear(_vbStrides);
        Array.Clear(_vbOffsets);
        _vbCount = 0;
        _ib = null;
        _ibFormat = 0;
        _ibOffset = 0;
        _vs = null;
        _ps = null;
        _cs = null;
        Array.Clear(_vsCb);
        Array.Clear(_psCb);
        Array.Clear(_csCb);
        Array.Clear(_vsSrv);
        Array.Clear(_psSrv);
        Array.Clear(_csSrv);
        Array.Clear(_vsSampler);
        Array.Clear(_psSampler);
        Array.Clear(_csSampler);
        Array.Clear(_csUav);
        _rasterizer = null;
        _viewportSet = false;
        _scissorSet = false;
        Array.Clear(_rtvs);
        _rtvCount = 0;
        _dsv = null;
        _blend = null;
        _blendFactorSet = false;
        _sampleMask = 0xFFFFFFFF;
        _depthStencil = null;
        _stencilRef = 0;
    }

    public string FormatStats()
    {
        long total = ApiCalls + SkippedCalls;
        double skipPct = total == 0 ? 0 : 100.0 * SkippedCalls / total;
        return $"bindCalls={ApiCalls} skipped={SkippedCalls} ({skipPct:F1}%) " +
               $"cbufferUploads={CbufferUploads} cbufferSkips={CbufferUploadSkips} invalidations={Invalidations}";
    }

    // ─────────────────────────── IA ───────────────────────────

    public void SetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY topology)
    {
        if (_topology == topology) { SkippedCalls++; return; }
        _topology = topology;
        _ctx->IASetPrimitiveTopology(topology);
        ApiCalls++;
    }

    public void SetInputLayout(ID3D11InputLayout* layout)
    {
        if (_inputLayout == layout) { SkippedCalls++; return; }
        _inputLayout = layout;
        _ctx->IASetInputLayout(layout);
        ApiCalls++;
    }

    public void SetVertexBuffers(uint startSlot, uint count, ID3D11Buffer** buffers, uint* strides, uint* offsets)
    {
        if (startSlot == 0 && count == _vbCount)
        {
            bool same = true;
            for (uint i = 0; i < count; i++)
                if (_vbs[i] != buffers[i] || _vbStrides[i] != strides[i] || _vbOffsets[i] != offsets[i])
                { same = false; break; }
            if (same) { SkippedCalls++; return; }
        }
        for (uint i = 0; i < count && startSlot + i < (uint)_vbs.Length; i++)
        {
            _vbs[startSlot + i] = buffers[i];
            _vbStrides[startSlot + i] = strides[i];
            _vbOffsets[startSlot + i] = offsets[i];
        }
        _vbCount = Math.Max(_vbCount, startSlot + count);
        _ctx->IASetVertexBuffers(startSlot, count, buffers, strides, offsets);
        ApiCalls++;
    }

    public void SetIndexBuffer(ID3D11Buffer* buffer, DXGI_FORMAT format, uint offset)
    {
        if (_ib == buffer && _ibFormat == format && _ibOffset == offset) { SkippedCalls++; return; }
        _ib = buffer;
        _ibFormat = format;
        _ibOffset = offset;
        _ctx->IASetIndexBuffer(buffer, format, offset);
        ApiCalls++;
    }

    // ─────────────────────────── Shaders ───────────────────────────

    public void SetVertexShader(ID3D11VertexShader* shader)
    {
        if (_vs == shader) { SkippedCalls++; return; }
        _vs = shader;
        _ctx->VSSetShader(shader, null, 0);
        ApiCalls++;
    }

    public void SetPixelShader(ID3D11PixelShader* shader)
    {
        if (_ps == shader) { SkippedCalls++; return; }
        _ps = shader;
        _ctx->PSSetShader(shader, null, 0);
        ApiCalls++;
    }

    public void SetComputeShader(ID3D11ComputeShader* shader)
    {
        if (_cs == shader) { SkippedCalls++; return; }
        _cs = shader;
        _ctx->CSSetShader(shader, null, 0);
        ApiCalls++;
    }

    // ─────────────────────────── Constant buffers ───────────────────────────

    public void SetVsConstantBuffer(uint slot, ID3D11Buffer* buffer)
    {
        if (slot >= MaxSlots || _vsCb[slot] == buffer) { SkippedCalls++; return; }
        _vsCb[slot] = buffer;
        _ctx->VSSetConstantBuffers(slot, 1, &buffer);
        ApiCalls++;
    }

    public void SetPsConstantBuffer(uint slot, ID3D11Buffer* buffer)
    {
        if (slot >= MaxSlots || _psCb[slot] == buffer) { SkippedCalls++; return; }
        _psCb[slot] = buffer;
        _ctx->PSSetConstantBuffers(slot, 1, &buffer);
        ApiCalls++;
    }

    public void SetCsConstantBuffer(uint slot, ID3D11Buffer* buffer)
    {
        if (slot >= MaxSlots || _csCb[slot] == buffer) { SkippedCalls++; return; }
        _csCb[slot] = buffer;
        _ctx->CSSetConstantBuffers(slot, 1, &buffer);
        ApiCalls++;
    }

    // ─────────────────────────── SRV / Sampler / UAV ───────────────────────────

    public void SetVsShaderResource(uint slot, ID3D11ShaderResourceView* srv)
    {
        if (slot >= MaxSlots || _vsSrv[slot] == srv) { SkippedCalls++; return; }
        _vsSrv[slot] = srv;
        _ctx->VSSetShaderResources(slot, 1, &srv);
        ApiCalls++;
    }

    public void SetPsShaderResource(uint slot, ID3D11ShaderResourceView* srv)
    {
        if (slot >= MaxSlots || _psSrv[slot] == srv) { SkippedCalls++; return; }
        _psSrv[slot] = srv;
        _ctx->PSSetShaderResources(slot, 1, &srv);
        ApiCalls++;
    }

    public void SetCsShaderResource(uint slot, ID3D11ShaderResourceView* srv)
    {
        if (slot >= MaxSlots || _csSrv[slot] == srv) { SkippedCalls++; return; }
        _csSrv[slot] = srv;
        _ctx->CSSetShaderResources(slot, 1, &srv);
        ApiCalls++;
    }

    public void SetVsSampler(uint slot, ID3D11SamplerState* sampler)
    {
        if (slot >= MaxSlots || _vsSampler[slot] == sampler) { SkippedCalls++; return; }
        _vsSampler[slot] = sampler;
        _ctx->VSSetSamplers(slot, 1, &sampler);
        ApiCalls++;
    }

    public void SetPsSampler(uint slot, ID3D11SamplerState* sampler)
    {
        if (slot >= MaxSlots || _psSampler[slot] == sampler) { SkippedCalls++; return; }
        _psSampler[slot] = sampler;
        _ctx->PSSetSamplers(slot, 1, &sampler);
        ApiCalls++;
    }

    public void SetCsSampler(uint slot, ID3D11SamplerState* sampler)
    {
        if (slot >= MaxSlots || _csSampler[slot] == sampler) { SkippedCalls++; return; }
        _csSampler[slot] = sampler;
        _ctx->CSSetSamplers(slot, 1, &sampler);
        ApiCalls++;
    }

    public void SetCsUnorderedAccessView(uint slot, ID3D11UnorderedAccessView* uav)
    {
        if (slot >= MaxSlots || _csUav[slot] == uav) { SkippedCalls++; return; }
        _csUav[slot] = uav;
        _ctx->CSSetUnorderedAccessViews(slot, 1, &uav, null);
        ApiCalls++;
    }

    // ─────────────────────────── RS / OM ───────────────────────────

    public void SetRasterizerState(ID3D11RasterizerState* state)
    {
        if (_rasterizer == state) { SkippedCalls++; return; }
        _rasterizer = state;
        _ctx->RSSetState(state);
        ApiCalls++;
    }

    public void SetViewport(in D3D11_VIEWPORT vp)
    {
        if (_viewportSet && SameViewport(in _viewport, in vp)) { SkippedCalls++; return; }
        _viewport = vp;
        _viewportSet = true;
        fixed (D3D11_VIEWPORT* p = &_viewport)
            _ctx->RSSetViewports(1, p);
        ApiCalls++;
    }

    public void SetScissorRect(in Vortice.Win32.Numerics.Rect rect)
    {
        if (_scissorSet && _scissor.Left == rect.Left && _scissor.Top == rect.Top &&
            _scissor.Right == rect.Right && _scissor.Bottom == rect.Bottom)
        { SkippedCalls++; return; }
        _scissor = rect;
        _scissorSet = true;
        Vortice.Win32.Numerics.Rect copy = rect;
        _ctx->RSSetScissorRects(1, &copy);
        ApiCalls++;
    }

    public void SetRenderTargets(uint count, ID3D11RenderTargetView** rtvs, ID3D11DepthStencilView* dsv)
    {
        if (count == _rtvCount && _dsv == dsv)
        {
            bool same = true;
            for (uint i = 0; i < count; i++)
                if (_rtvs[i] != rtvs[i]) { same = false; break; }
            if (same) { SkippedCalls++; return; }
        }
        for (uint i = 0; i < count && i < (uint)_rtvs.Length; i++)
            _rtvs[i] = rtvs[i];
        _rtvCount = count;
        _dsv = dsv;
        _ctx->OMSetRenderTargets(count, rtvs, dsv);
        ApiCalls++;
    }

    public void SetBlendState(ID3D11BlendState* state, float* factor, uint sampleMask)
    {
        bool factorSame = !_blendFactorSet;
        if (factor != null)
        {
            factorSame = _blendFactorSet &&
                         _blendFactor[0] == factor[0] && _blendFactor[1] == factor[1] &&
                         _blendFactor[2] == factor[2] && _blendFactor[3] == factor[3];
        }
        if (_blend == state && factorSame && _sampleMask == sampleMask) { SkippedCalls++; return; }
        _blend = state;
        _blendFactorSet = factor != null;
        if (factor != null)
            for (int i = 0; i < 4; i++) _blendFactor[i] = factor[i];
        _sampleMask = sampleMask;
        _ctx->OMSetBlendState(state, factor, sampleMask);
        ApiCalls++;
    }

    public void SetDepthStencilState(ID3D11DepthStencilState* state, uint stencilRef)
    {
        if (_depthStencil == state && _stencilRef == stencilRef) { SkippedCalls++; return; }
        _depthStencil = state;
        _stencilRef = stencilRef;
        _ctx->OMSetDepthStencilState(state, stencilRef);
        ApiCalls++;
    }

    private static bool SameViewport(in D3D11_VIEWPORT a, in D3D11_VIEWPORT b) =>
        a.TopLeftX == b.TopLeftX && a.TopLeftY == b.TopLeftY &&
        a.Width == b.Width && a.Height == b.Height &&
        a.MinDepth == b.MinDepth && a.MaxDepth == b.MaxDepth;
}
