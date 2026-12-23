// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

using XEngine.Runtime.RHI.Shaders;

using Vortice.Win32;
using Vortice.Win32.Graphics;
using static Vortice.Win32.Graphics.D3D;
using static Vortice.Win32.Graphics.D3D11;
using static Vortice.Win32.Graphics.DXGICommon;

namespace XEngine.Runtime.Backends.D3D11;

/// <summary>
/// Resource creation / update / disposal for the Direct3D 11 executor.
/// Backend handle assignment happens here; the engine's resource wrappers carry a
/// single <c>uint Handle</c> that indexes <see cref="D3D11ResourceTable"/>.
/// </summary>
internal sealed unsafe partial class D3D11CommandExecutor
{
    private static readonly Dictionary<string, byte[]> s_semanticNames = new(StringComparer.Ordinal);

    private static byte* Semantic(string name)
    {
        if (!s_semanticNames.TryGetValue(name, out byte[]? bytes))
        {
            bytes = Encoding.ASCII.GetBytes(name + "\0");
            s_semanticNames[name] = bytes;
        }
        fixed (byte* p = bytes)
            return p;
    }

    // ─────────────────────────── Buffers ───────────────────────────

    private void CreateBufferResource(GraphicsBuffer buf, bool dynamic, ReadOnlySpan<byte> data)
    {
        if (buf.Handle != 0 && _resources.Buffers.ContainsKey(buf.Handle))
            return;

        D3D11_USAGE usage = dynamic ? D3D11_USAGE.D3D11_USAGE_DYNAMIC : D3D11_USAGE.D3D11_USAGE_DEFAULT;
        D3D11_CPU_ACCESS_FLAG cpuAccess = dynamic ? D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE : 0;

        bool structured = buf.OriginalType == BufferType.StructuredBuffer;
        bool rawIndirect = buf.OriginalType == BufferType.IndirectBuffer;
        D3D11_BIND_FLAG bind = buf.OriginalType switch
        {
            BufferType.VertexBuffer => D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
            BufferType.ElementsBuffer => D3D11_BIND_FLAG.D3D11_BIND_INDEX_BUFFER,
            BufferType.UniformBuffer => D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            BufferType.StructuredBuffer => D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS,
            BufferType.IndirectBuffer => D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE | D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS,
            _ => 0,
        };

        uint byteWidth = (uint)Math.Max(data.Length, 0);
        if (byteWidth == 0) byteWidth = Math.Max(buf.SizeInBytes, 16u);
        if (bind == D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER)
            byteWidth = (byteWidth + 15u) & ~15u; // D3D11 constant buffers must be 16-byte aligned.

        var desc = new D3D11_BUFFER_DESC
        {
            ByteWidth = byteWidth,
            Usage = usage,
            BindFlags = bind,
            CPUAccessFlags = cpuAccess,
            MiscFlags = structured
                ? D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_STRUCTURED
                : rawIndirect
                    ? D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_BUFFER_ALLOW_RAW_VIEWS |
                      D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_DRAWINDIRECT_ARGS
                    : 0,
            StructureByteStride = structured ? 16u : 0u,
        };

        ComPtr<ID3D11Buffer> buffer = default;
        fixed (byte* pData = data)
        {
            D3D11_SUBRESOURCE_DATA initial = default;
            if (!data.IsEmpty)
                initial.pSysMem = pData;

            _device.Get()->CreateBuffer(&desc, data.IsEmpty ? null : &initial, buffer.GetAddressOf()).ThrowIfFailed();
        }

        var resource = new D3D11BufferResource
        {
            Buffer = buffer.Move(),
            SizeInBytes = byteWidth,
            Usage = usage,
            BindFlags = bind,
        };

        if (structured || rawIndirect)
        {
            uint elementStride = structured ? 16u : 4u;
            uint numElements = byteWidth / elementStride;

            if (rawIndirect)
            {
                var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
                {
                    Format = DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS,
                    ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_BUFFEREX,
                };
                srvDesc.Anonymous.BufferEx.FirstElement = 0;
                srvDesc.Anonymous.BufferEx.NumElements = numElements;
                srvDesc.Anonymous.BufferEx.Flags = D3D11_BUFFEREX_SRV_FLAG.D3D11_BUFFEREX_SRV_FLAG_RAW;
                _device.Get()->CreateShaderResourceView((ID3D11Resource*)resource.Buffer.Get(), &srvDesc, resource.Srv.GetAddressOf()).ThrowIfFailed();
            }
            else
            {
                var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
                {
                    Format = DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
                    ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_BUFFER,
                };
                srvDesc.Anonymous.Buffer.FirstElement = 0;
                srvDesc.Anonymous.Buffer.NumElements = numElements;
                _device.Get()->CreateShaderResourceView((ID3D11Resource*)resource.Buffer.Get(), &srvDesc, resource.Srv.GetAddressOf()).ThrowIfFailed();
            }

            var uavDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC
            {
                Format = rawIndirect ? DXGI_FORMAT.DXGI_FORMAT_R32_TYPELESS : DXGI_FORMAT.DXGI_FORMAT_UNKNOWN,
                ViewDimension = D3D11_UAV_DIMENSION.D3D11_UAV_DIMENSION_BUFFER,
            };
            uavDesc.Anonymous.Buffer.FirstElement = 0;
            uavDesc.Anonymous.Buffer.NumElements = numElements;
            uavDesc.Anonymous.Buffer.Flags = rawIndirect
                ? D3D11_BUFFER_UAV_FLAG.D3D11_BUFFER_UAV_FLAG_RAW
                : 0;
            _device.Get()->CreateUnorderedAccessView((ID3D11Resource*)resource.Buffer.Get(), &uavDesc, resource.Uav.GetAddressOf()).ThrowIfFailed();
        }

        buf.Handle = _resources.AllocateHandle();
        buf.SizeInBytes = byteWidth;
        _resources.Buffers[buf.Handle] = resource;
    }

    private void DisposeBufferResource(GraphicsBuffer buf)
    {
        if (buf.Handle == 0) return;
        if (_resources.Buffers.Remove(buf.Handle, out D3D11BufferResource? resource))
        {
            resource.Dispose();
            _state.Invalidate();
        }
        buf.Handle = 0;
    }

    private void UpdateBufferResource(GraphicsBuffer buf, uint dstOffset, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty || !_resources.Buffers.TryGetValue(buf.Handle, out D3D11BufferResource? resource))
            return;

        ID3D11DeviceContext* ctx = _context.Get();
        if (resource.Usage == D3D11_USAGE.D3D11_USAGE_DYNAMIC)
        {
            D3D11_MAPPED_SUBRESOURCE mapped;
            ctx->Map((ID3D11Resource*)resource.Buffer.Get(), 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).ThrowIfFailed();
            try
            {
                if (dstOffset + (uint)data.Length <= resource.SizeInBytes)
                    fixed (byte* pSrc = data)
                        Unsafe.CopyBlock((byte*)mapped.pData + dstOffset, pSrc, (uint)data.Length);
            }
            finally
            {
                ctx->Unmap((ID3D11Resource*)resource.Buffer.Get(), 0);
            }
            return;
        }

        uint end = dstOffset + (uint)data.Length;
        if (end > resource.SizeInBytes)
            return;

        var box = new D3D11_BOX
        {
            left = dstOffset,
            right = end,
            top = 0,
            bottom = 1,
            front = 0,
            back = 1,
        };
        fixed (byte* pSrc = data)
            ctx->UpdateSubresource((ID3D11Resource*)resource.Buffer.Get(), 0, &box, pSrc, (uint)data.Length, (uint)data.Length);
    }

    // ─────────────────────────── Textures ───────────────────────────

    private void CreateTextureResource(GraphicsTexture tex)
    {
        if (tex.Handle != 0 && _resources.Textures.ContainsKey(tex.Handle))
            return;

        tex.Handle = _resources.AllocateHandle();
        _resources.Textures[tex.Handle] = new D3D11TextureResource
        {
            Type = tex.Type,
            ImageFormat = tex.ImageFormat,
            SampleCount = tex.SampleCount < 1 ? 1u : tex.SampleCount,
            MipLevels = tex.MipLevelsHint > 0 ? tex.MipLevelsHint : 1u,
            IsDepth = D3D11Formats.IsDepth(tex.ImageFormat),
        };
    }

    private void DisposeTextureResource(GraphicsTexture tex)
    {
        if (tex.Handle == 0) return;
        if (_resources.Textures.Remove(tex.Handle, out D3D11TextureResource? resource))
        {
            resource.Dispose();
            _state.Invalidate();
        }
        tex.Handle = 0;
    }

    private static uint SubresourceIndex(uint mip, uint arraySlice, uint mipLevels) => mip + arraySlice * mipLevels;

    private void EnsureTexture2D(GraphicsTexture tex, uint width, uint height, uint arraySize, uint mipLevels, bool cube)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;
        if (res.Texture2D.Get() != null)
            return;

        if (width == 0) width = 1;
        if (height == 0) height = 1;
        if (mipLevels == 0) mipLevels = 1;

        DXGI_FORMAT format = D3D11Formats.ToDxgiFormat(res.ImageFormat);
        uint samples = res.SampleCount;
        // GENERATE_MIPS cannot be combined with UAV bind on the same Texture2D; dynamic
        // mip generation is only enabled for non-UAV textures with explicit mip levels.
        bool generateMips = mipLevels > 1 && !res.IsDepth && samples == 1 && !cube;
        // D3D11 Typed UAVs reject sRGB formats (e.g. R8G8B8A8_UNORM_SRGB); skip UAV for those.
        bool canUav = !generateMips && res.ImageFormat != TextureImageFormat.Color4bSrgb;
        D3D11_BIND_FLAG bind = res.IsDepth
            ? D3D11_BIND_FLAG.D3D11_BIND_DEPTH_STENCIL
            : samples > 1
                ? D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET
                : D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE |
                  D3D11_BIND_FLAG.D3D11_BIND_RENDER_TARGET |
                  (canUav ? D3D11_BIND_FLAG.D3D11_BIND_UNORDERED_ACCESS : 0);

        D3D11_RESOURCE_MISC_FLAG misc = cube
            ? D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_TEXTURECUBE
            : generateMips
                ? D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS
                : 0;
        res.CanGenerateMips = generateMips;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = mipLevels,
            ArraySize = arraySize,
            Format = format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = samples, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = bind,
            CPUAccessFlags = 0,
            MiscFlags = misc,
        };

        _device.Get()->CreateTexture2D(&desc, null, res.Texture2D.GetAddressOf()).ThrowIfFailed();

        res.Width = width;
        res.Height = height;
        res.ArraySize = arraySize;
        res.MipLevels = mipLevels;

        if (samples == 1 && (bind & D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE) != 0)
        {
            var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
            {
                Format = D3D11Formats.ToShaderResourceFormat(res.ImageFormat),
                ViewDimension = cube
                    ? (arraySize > 6 ? D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURECUBEARRAY : D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURECUBE)
                    : (arraySize > 1 ? D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2DARRAY : D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE2D),
            };
            if (cube)
            {
                srvDesc.Anonymous.TextureCube.MostDetailedMip = 0;
                srvDesc.Anonymous.TextureCube.MipLevels = mipLevels;
            }
            else if (arraySize > 1)
            {
                srvDesc.Anonymous.Texture2DArray.MostDetailedMip = 0;
                srvDesc.Anonymous.Texture2DArray.MipLevels = mipLevels;
                srvDesc.Anonymous.Texture2DArray.FirstArraySlice = 0;
                srvDesc.Anonymous.Texture2DArray.ArraySize = arraySize;
            }
            else
            {
                srvDesc.Anonymous.Texture2D.MostDetailedMip = 0;
                srvDesc.Anonymous.Texture2D.MipLevels = mipLevels;
            }

            _device.Get()->CreateShaderResourceView((ID3D11Resource*)res.Texture2D.Get(), &srvDesc, res.Srv.GetAddressOf()).ThrowIfFailed();
        }

        if (!res.IsDepth && samples == 1)
        {
            var rtvDesc = new D3D11_RENDER_TARGET_VIEW_DESC
            {
                Format = format,
                ViewDimension = arraySize > 1 || cube
                    ? D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2DARRAY
                    : D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D,
            };
            if (arraySize > 1 || cube)
            {
                rtvDesc.Anonymous.Texture2DArray.MipSlice = 0;
                rtvDesc.Anonymous.Texture2DArray.FirstArraySlice = 0;
                rtvDesc.Anonymous.Texture2DArray.ArraySize = arraySize;
            }
            else
                rtvDesc.Anonymous.Texture2D.MipSlice = 0;

            _device.Get()->CreateRenderTargetView((ID3D11Resource*)res.Texture2D.Get(), &rtvDesc, res.Rtv.GetAddressOf()).ThrowIfFailed();

            var uavDesc = new D3D11_UNORDERED_ACCESS_VIEW_DESC
            {
                Format = format,
                ViewDimension = arraySize > 1 || cube
                    ? D3D11_UAV_DIMENSION.D3D11_UAV_DIMENSION_TEXTURE2DARRAY
                    : D3D11_UAV_DIMENSION.D3D11_UAV_DIMENSION_TEXTURE2D,
            };
            if (arraySize > 1 || cube)
            {
                uavDesc.Anonymous.Texture2DArray.MipSlice = 0;
                uavDesc.Anonymous.Texture2DArray.FirstArraySlice = 0;
                uavDesc.Anonymous.Texture2DArray.ArraySize = arraySize;
            }
            else
                uavDesc.Anonymous.Texture2D.MipSlice = 0;
            if (canUav)
                _device.Get()->CreateUnorderedAccessView((ID3D11Resource*)res.Texture2D.Get(), &uavDesc, res.Uav.GetAddressOf()).ThrowIfFailed();
        }
        else if (res.IsDepth)
        {
            var dsvDesc = new D3D11_DEPTH_STENCIL_VIEW_DESC
            {
                Format = format,
                ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
                Flags = 0,
            };
            dsvDesc.Anonymous.Texture2D.MipSlice = 0;
            _device.Get()->CreateDepthStencilView((ID3D11Resource*)res.Texture2D.Get(), &dsvDesc, res.Dsv.GetAddressOf()).ThrowIfFailed();
        }
    }

    private void AllocateTexture2DResource(GraphicsTexture tex, int mip, uint width, uint height, int border, ReadOnlySpan<byte> data)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;

        bool cube = tex.Type == TextureType.TextureCubeMap;
        EnsureTexture2D(tex, width, height, 1, res.MipLevels, cube);

        if (mip == 0 && !data.IsEmpty && !res.IsDepth && res.SampleCount == 1)
        {
            int bpp = D3D11Formats.BytesPerPixel(res.ImageFormat);
            uint rowPitch = width * (uint)bpp;
            if ((uint)data.Length >= rowPitch * height)
            {
                var box = new D3D11_BOX { left = 0, right = width, top = 0, bottom = height, front = (uint)mip, back = (uint)mip + 1 };
                fixed (byte* pData = data)
                    _context.Get()->UpdateSubresource(
                        (ID3D11Resource*)res.Texture2D.Get(),
                        SubresourceIndex((uint)mip, 0, res.MipLevels),
                        &box, pData, rowPitch, 0);
            }
        }

        if (res.CanGenerateMips && res.MipLevels > 1 && !res.MipmapsGenerated && res.Srv.Get() != null)
        {
            _context.Get()->GenerateMips(res.Srv.Get());
            res.MipmapsGenerated = true;
        }
    }

    private void AllocateTextureCubeFaceResource(GraphicsTexture tex, int face, int mip, uint size, ReadOnlySpan<byte> data)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;

        EnsureTexture2D(tex, size, size, 6, res.MipLevels, cube: true);
        if (face < 0 || face > 5 || data.IsEmpty || res.IsDepth || res.SampleCount > 1)
            return;

        int bpp = D3D11Formats.BytesPerPixel(res.ImageFormat);
        uint rowPitch = size * (uint)bpp;
        if ((uint)data.Length < rowPitch * size)
            return;

        var box = new D3D11_BOX { left = 0, right = size, top = 0, bottom = size, front = (uint)mip, back = (uint)mip + 1 };
        fixed (byte* pData = data)
            _context.Get()->UpdateSubresource(
                (ID3D11Resource*)res.Texture2D.Get(),
                SubresourceIndex((uint)mip, (uint)face, res.MipLevels),
                &box, pData, rowPitch, 0);
    }

    private void AllocateTexture3DResource(GraphicsTexture tex, int mip, uint width, uint height, uint depth, ReadOnlySpan<byte> data)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;
        if (res.Texture3D.Get() != null)
            return;

        if (width == 0) width = 1;
        if (height == 0) height = 1;
        if (depth == 0) depth = 1;

        DXGI_FORMAT format = D3D11Formats.ToDxgiFormat(res.ImageFormat);
        var desc = new D3D11_TEXTURE3D_DESC
        {
            Width = width,
            Height = height,
            Depth = depth,
            MipLevels = res.MipLevels,
            Format = format,
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = D3D11_BIND_FLAG.D3D11_BIND_SHADER_RESOURCE,
            CPUAccessFlags = 0,
            MiscFlags = res.MipLevels > 1 ? D3D11_RESOURCE_MISC_FLAG.D3D11_RESOURCE_MISC_GENERATE_MIPS : 0,
        };

        _device.Get()->CreateTexture3D(&desc, null, res.Texture3D.GetAddressOf()).ThrowIfFailed();
        res.Width = width;
        res.Height = height;
        res.Depth = depth;

        var srvDesc = new D3D11_SHADER_RESOURCE_VIEW_DESC
        {
            Format = format,
            ViewDimension = D3D_SRV_DIMENSION.D3D_SRV_DIMENSION_TEXTURE3D,
        };
        srvDesc.Anonymous.Texture3D.MostDetailedMip = 0;
        srvDesc.Anonymous.Texture3D.MipLevels = res.MipLevels;
        _device.Get()->CreateShaderResourceView((ID3D11Resource*)res.Texture3D.Get(), &srvDesc, res.Srv.GetAddressOf()).ThrowIfFailed();

        if (mip == 0 && !data.IsEmpty)
            UpdateTexture3DResource(tex, mip, 0, 0, 0, width, height, depth, data);
    }

    private void UpdateTextureResource(GraphicsTexture tex, int mip, int x, int y, uint w, uint h, ReadOnlySpan<byte> data)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res) || res.Texture2D.Get() == null)
            return;
        if (data.IsEmpty || w == 0 || h == 0 || res.IsDepth || res.SampleCount > 1)
            return;

        int bpp = D3D11Formats.BytesPerPixel(res.ImageFormat);
        uint rowPitch = w * (uint)bpp;
        if ((uint)data.Length < rowPitch * h)
            return;

        var box = new D3D11_BOX
        {
            left = (uint)Math.Max(x, 0),
            right = (uint)Math.Max(x, 0) + w,
            top = (uint)Math.Max(y, 0),
            bottom = (uint)Math.Max(y, 0) + h,
            front = (uint)Math.Max(mip, 0),
            back = (uint)Math.Max(mip, 0) + 1,
        };
        fixed (byte* pData = data)
            _context.Get()->UpdateSubresource(
                (ID3D11Resource*)res.Texture2D.Get(),
                SubresourceIndex((uint)Math.Max(mip, 0), 0, res.MipLevels),
                &box, pData, rowPitch, 0);
        res.MipmapsGenerated = false;
    }

    private void UpdateTexture3DResource(GraphicsTexture tex, int mip, int x, int y, int z, uint w, uint h, uint d, ReadOnlySpan<byte> data)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res) || res.Texture3D.Get() == null)
            return;
        if (data.IsEmpty || w == 0 || h == 0 || d == 0)
            return;

        int bpp = D3D11Formats.BytesPerPixel(res.ImageFormat);
        uint rowPitch = w * (uint)bpp;
        uint slicePitch = rowPitch * h;
        if ((uint)data.Length < slicePitch * d)
            return;

        uint m = (uint)Math.Max(mip, 0);
        var box = new D3D11_BOX
        {
            left = (uint)Math.Max(x, 0),
            right = (uint)Math.Max(x, 0) + w,
            top = (uint)Math.Max(y, 0),
            bottom = (uint)Math.Max(y, 0) + h,
            front = (uint)Math.Max(z, 0),
            back = (uint)Math.Max(z, 0) + d,
        };
        fixed (byte* pData = data)
            _context.Get()->UpdateSubresource((ID3D11Resource*)res.Texture3D.Get(), m, &box, pData, rowPitch, slicePitch);
    }

    private void GenerateMipmapResource(GraphicsTexture tex)
    {
        if (_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res) && res.CanGenerateMips && res.Srv.Get() != null)
        {
            _context.Get()->GenerateMips(res.Srv.Get());
            res.MipmapsGenerated = true;
        }
    }

    /// <summary>Reads a 2D texture mip back into a caller-provided CPU buffer via a staging copy.</summary>
    private void ReadTextureData(GraphicsTexture tex, int mip, void* destination, int capacity)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res) ||
            res.Texture2D.Get() == null || destination == null || capacity <= 0)
            return;

        int bpp = D3D11Formats.BytesPerPixel(res.ImageFormat);
        Span<byte> destinationSpan = new(destination, capacity);
        uint rowBytes = Math.Max(1u, res.Width >> Math.Max(0, mip)) * (uint)bpp;
        uint rows = Math.Max(1u, res.Height >> Math.Max(0, mip));

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = Math.Max(1u, res.Width >> Math.Max(0, mip)),
            Height = rows,
            MipLevels = 1,
            ArraySize = 1,
            Format = D3D11Formats.ToDxgiFormat(res.ImageFormat),
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };

        ComPtr<ID3D11Texture2D> staging = default;
        if (_device.Get()->CreateTexture2D(&desc, null, staging.GetAddressOf()).Failure)
            return;

        try
        {
            ID3D11DeviceContext* ctx = _context.Get();
            ctx->CopyResource((ID3D11Resource*)staging.Get(), (ID3D11Resource*)res.Texture2D.Get());
            D3D11_MAPPED_SUBRESOURCE mapped;
            if (ctx->Map((ID3D11Resource*)staging.Get(), 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped).Failure)
                return;
            try
            {
                byte* src = (byte*)mapped.pData;
                int count = Math.Min(destinationSpan.Length, (int)(rowBytes * rows));
                for (uint row = 0; row < rows; row++)
                {
                    int rowStart = (int)(row * rowBytes);
                    if (rowStart >= count) break;
                    int rowLen = Math.Min((int)rowBytes, count - rowStart);
                    Unsafe.CopyBlock((byte*)destination + rowStart, src + row * mapped.RowPitch, (uint)rowLen);
                }
            }
            finally
            {
                ctx->Unmap((ID3D11Resource*)staging.Get(), 0);
            }
        }
        finally
        {
            staging.Dispose();
        }
    }

    /// <summary>Reads one cubemap face of a mip level back into a CPU buffer via staging copy.</summary>
    private void ReadTextureCubeFaceData(GraphicsTexture tex, int face, int mip, void* destination, int capacity)
    {
        if (face < 0 || face > 5 || mip < 0 || destination == null || capacity <= 0)
            return;
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res) ||
            res.Texture2D.Get() == null)
            return;

        int bpp = D3D11Formats.BytesPerPixel(res.ImageFormat);
        uint width = Math.Max(1u, res.Width >> mip);
        uint height = Math.Max(1u, res.Height >> mip);
        uint rowBytes = width * (uint)bpp;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = width,
            Height = height,
            MipLevels = 1,
            ArraySize = 1,
            Format = D3D11Formats.ToDxgiFormat(res.ImageFormat),
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
        };

        ComPtr<ID3D11Texture2D> staging = default;
        if (_device.Get()->CreateTexture2D(&desc, null, staging.GetAddressOf()).Failure)
            return;

        try
        {
            ID3D11DeviceContext* ctx = _context.Get();
            uint subresource = SubresourceIndex((uint)mip, (uint)face, res.MipLevels);
            ctx->CopySubresourceRegion(
                (ID3D11Resource*)staging.Get(), 0, 0, 0, 0,
                (ID3D11Resource*)res.Texture2D.Get(), subresource, null);

            D3D11_MAPPED_SUBRESOURCE mapped;
            if (ctx->Map((ID3D11Resource*)staging.Get(), 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped).Failure)
                return;
            try
            {
                byte* src = (byte*)mapped.pData;
                int count = Math.Min(capacity, checked((int)(rowBytes * height)));
                for (uint row = 0; row < height; row++)
                {
                    int rowStart = checked((int)(row * rowBytes));
                    if (rowStart >= count) break;
                    int rowLen = Math.Min((int)rowBytes, count - rowStart);
                    Unsafe.CopyBlock((byte*)destination + rowStart, src + row * mapped.RowPitch, (uint)rowLen);
                }
            }
            finally
            {
                ctx->Unmap((ID3D11Resource*)staging.Get(), 0);
            }
        }
        finally
        {
            staging.Dispose();
        }
    }

    private void ResolveTextureResource(GraphicsTexture source, GraphicsTexture destination)
    {
        if (!_resources.Textures.TryGetValue(source.Handle, out D3D11TextureResource? src) ||
            !_resources.Textures.TryGetValue(destination.Handle, out D3D11TextureResource? dst))
            return;
        if (src.Texture2D.Get() == null || dst.Texture2D.Get() == null)
            return;

        _context.Get()->ResolveSubresource(
            (ID3D11Resource*)dst.Texture2D.Get(), 0,
            (ID3D11Resource*)src.Texture2D.Get(), 0,
            D3D11Formats.ToDxgiFormat(src.ImageFormat));
    }

    private ComPtr<ID3D11SamplerState> EnsureSampler(D3D11TextureResource res)
    {
        if (res.Sampler.Get() != null)
            return res.Sampler;

        var desc = new D3D11_SAMPLER_DESC
        {
            Filter = res.Filter,
            AddressU = res.AddressU,
            AddressV = res.AddressV,
            AddressW = res.AddressW,
            MipLODBias = res.MipLodBias,
            MaxAnisotropy = (uint)Math.Max(1, res.MaxAnisotropy),
            ComparisonFunc = D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL,
            MinLOD = 0f,
            MaxLOD = float.MaxValue,
        };
        for (int i = 0; i < 4; i++)
            desc.BorderColor[i] = 1f;

        _device.Get()->CreateSamplerState(&desc, res.Sampler.GetAddressOf()).ThrowIfFailed();
        return res.Sampler;
    }

    private void InvalidateTextureSampler(D3D11TextureResource res)
    {
        res.Sampler.Dispose();
        _state.Invalidate();
    }

    private void SetTextureWrapResource(GraphicsTexture tex, byte axis, TextureWrap mode)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;
        D3D11_TEXTURE_ADDRESS_MODE address = D3D11Formats.ToAddressMode(mode, axis);
        if (axis == 0) res.AddressU = address;
        else if (axis == 1) res.AddressV = address;
        else res.AddressW = address;
        InvalidateTextureSampler(res);
    }

    private void SetTextureFiltersResource(GraphicsTexture tex, TextureMin min, TextureMag mag)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;
        res.Filter = D3D11Formats.ToFilter(min, mag, res.Comparison);
        InvalidateTextureSampler(res);
    }

    private void SetTextureSamplerParametersResource(GraphicsTexture tex, float mipBias, int anisoLevel)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;
        res.MipLodBias = mipBias;
        res.MaxAnisotropy = Math.Clamp(anisoLevel, 1, 16);
        if (anisoLevel > 1)
            res.Filter = D3D11_FILTER.D3D11_FILTER_ANISOTROPIC;
        InvalidateTextureSampler(res);
    }

    private void SetTextureCompareModeResource(GraphicsTexture tex, bool enabled)
    {
        if (!_resources.Textures.TryGetValue(tex.Handle, out D3D11TextureResource? res))
            return;
        res.Comparison = enabled;
        res.Filter = enabled
            ? D3D11_FILTER.D3D11_FILTER_COMPARISON_MIN_MAG_MIP_LINEAR
            : D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        InvalidateTextureSampler(res);
    }

    // ─────────────────────────── Vertex arrays ───────────────────────────

    private void CreateVertexArrayResource(GraphicsVertexArray vao)
    {
        if (vao.Handle != 0 && _resources.VertexArrays.ContainsKey(vao.Handle))
            return;
        vao.Handle = _resources.AllocateHandle();
        _resources.VertexArrays[vao.Handle] = new D3D11VertexArrayResource();
    }

    private void DisposeVertexArrayResource(GraphicsVertexArray vao)
    {
        if (vao.Handle == 0) return;
        if (_resources.VertexArrays.Remove(vao.Handle, out D3D11VertexArrayResource? res))
        {
            res.Dispose();
            _state.Invalidate();
        }
        vao.Handle = 0;
    }

    private ComPtr<ID3D11InputLayout> EnsureInputLayout(GraphicsVertexArray vao, D3D11ShaderResource shader)
    {
        if (!_resources.VertexArrays.TryGetValue(vao.Handle, out D3D11VertexArrayResource? res))
        {
            CreateVertexArrayResource(vao);
            res = _resources.VertexArrays[vao.Handle];
        }

        int shaderKey = _boundShaderId;
        if (res.InputLayouts.TryGetValue(shaderKey, out ComPtr<ID3D11InputLayout> existing))
            return existing;

        var elements = new List<D3D11_INPUT_ELEMENT_DESC>();
        VertexFormat format = vao.Format;
        for (int i = 0; i < format.Elements.Length; i++)
        {
            VertexFormat.Element e = format.Elements[i];
            D3D11Formats.GetVertexSemantic(e.Semantic, out string semanticName, out uint semanticIndex);
            elements.Add(new D3D11_INPUT_ELEMENT_DESC
            {
                SemanticName = Semantic(semanticName),
                SemanticIndex = semanticIndex,
                Format = D3D11Formats.ToVertexFormat(e.Type, e.Count, e.Normalized),
                InputSlot = (uint)format.GetBindingIndex(e.Stream),
                AlignedByteOffset = (uint)Math.Max(0, (int)e.Offset),
                InputSlotClass = e.Divisor > 0
                    ? D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_INSTANCE_DATA
                    : D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA,
                InstanceDataStepRate = e.Divisor > 0 ? 1u : 0u,
            });
        }

        if (vao.InstanceFormat is { Elements.Length: > 0 } instanceFormat)
        {
            uint slot = (uint)format.Streams.Length;
            for (int i = 0; i < instanceFormat.Elements.Length; i++)
            {
                VertexFormat.Element e = instanceFormat.Elements[i];
                D3D11Formats.GetVertexSemantic(e.Semantic, out string semanticName, out uint semanticIndex);
                elements.Add(new D3D11_INPUT_ELEMENT_DESC
                {
                    SemanticName = Semantic(semanticName),
                    SemanticIndex = semanticIndex,
                    Format = D3D11Formats.ToVertexFormat(e.Type, e.Count, e.Normalized),
                    InputSlot = slot,
                    AlignedByteOffset = (uint)Math.Max(0, (int)e.Offset),
                    InputSlotClass = e.Divisor > 0
                        ? D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_INSTANCE_DATA
                        : D3D11_INPUT_CLASSIFICATION.D3D11_INPUT_PER_VERTEX_DATA,
                    InstanceDataStepRate = e.Divisor > 0 ? 1u : 0u,
                });
            }
        }

        ComPtr<ID3D11InputLayout> layout = default;
        fixed (byte* pBytecode = shader.VertexBytecode)
        fixed (D3D11_INPUT_ELEMENT_DESC* pElements = elements.ToArray())
        {
            _device.Get()->CreateInputLayout(
                pElements, (uint)elements.Count,
                pBytecode, (nuint)shader.VertexBytecode.Length,
                layout.GetAddressOf()).ThrowIfFailed();
        }

        res.InputLayouts[shaderKey] = layout.Move();
        return res.InputLayouts[shaderKey];
    }

    // ─────────────────────────── Framebuffers ───────────────────────────

    private void CreateFramebufferResource(GraphicsFrameBuffer fb)
    {
        if (fb.Handle != 0 && _resources.Framebuffers.ContainsKey(fb.Handle))
            return;

        var res = new D3D11FramebufferResource
        {
            Width = fb.Width,
            Height = fb.Height,
        };

        ID3D11Device* device = _device.Get();
        GraphicsFrameBuffer.Attachment[] attachments = fb.Attachments;
        for (int i = 0; i < attachments.Length; i++)
        {
            GraphicsFrameBuffer.Attachment a = attachments[i];
            if (a.Texture == null || !_resources.Textures.TryGetValue(a.Texture.Handle, out D3D11TextureResource? tex))
                continue;
            if (tex.Texture2D.Get() == null)
                EnsureTexture2D(a.Texture, fb.Width, fb.Height, 1, tex.MipLevels, a.Texture.Type == TextureType.TextureCubeMap);

            DXGI_FORMAT format = D3D11Formats.ToDxgiFormat(tex.ImageFormat);
            if (a.IsDepth || tex.IsDepth)
            {
                var desc = new D3D11_DEPTH_STENCIL_VIEW_DESC
                {
                    Format = format,
                    ViewDimension = D3D11_DSV_DIMENSION.D3D11_DSV_DIMENSION_TEXTURE2D,
                    Flags = 0,
                };
                desc.Anonymous.Texture2D.MipSlice = (uint)Math.Max(0, a.MipLevel);
                device->CreateDepthStencilView((ID3D11Resource*)tex.Texture2D.Get(), &desc, res.Dsv.GetAddressOf()).ThrowIfFailed();
            }
            else if (tex.Rtv.Get() != null && !a.IsCubeFace && a.MipLevel == 0)
            {
                if (res.ColorCount < res.ColorRtvs.Length)
                    res.ColorRtvs[res.ColorCount++] = new ComPtr<ID3D11RenderTargetView>(tex.Rtv.Get());
            }
            else
            {
                var desc = new D3D11_RENDER_TARGET_VIEW_DESC
                {
                    Format = format,
                    ViewDimension = a.IsCubeFace || tex.ArraySize > 1
                        ? D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2DARRAY
                        : D3D11_RTV_DIMENSION.D3D11_RTV_DIMENSION_TEXTURE2D,
                };
                if (a.IsCubeFace || tex.ArraySize > 1)
                {
                    desc.Anonymous.Texture2DArray.MipSlice = (uint)Math.Max(0, a.MipLevel);
                    desc.Anonymous.Texture2DArray.FirstArraySlice = a.IsCubeFace ? (uint)Math.Clamp(a.CubeFace, 0, 5) : 0u;
                    desc.Anonymous.Texture2DArray.ArraySize = 1;
                }
                else
                    desc.Anonymous.Texture2D.MipSlice = (uint)Math.Max(0, a.MipLevel);

                ComPtr<ID3D11RenderTargetView> rtv = default;
                device->CreateRenderTargetView((ID3D11Resource*)tex.Texture2D.Get(), &desc, rtv.GetAddressOf()).ThrowIfFailed();
                if (res.ColorCount < res.ColorRtvs.Length)
                    res.ColorRtvs[res.ColorCount++] = rtv.Move();
                else
                    rtv.Dispose();
            }
        }

        fb.Handle = _resources.AllocateHandle();
        _resources.Framebuffers[fb.Handle] = res;
    }

    private void DisposeFramebufferResource(GraphicsFrameBuffer fb)
    {
        if (fb.Handle == 0) return;
        if (_resources.Framebuffers.Remove(fb.Handle, out D3D11FramebufferResource? res))
        {
            res.Dispose();
            _state.Invalidate();
        }
        fb.Handle = 0;
    }

    // ─────────────────────────── Shaders ───────────────────────────

    private D3D11ShaderResource? GetOrCreateShader(CompiledShaderBytecode bytecode)
    {
        if (bytecode.Format != ShaderBytecodeFormat.Dxbc)
            return null;
        bool hasGraphics = bytecode.VertexBytecode.Length > 0 && bytecode.FragmentBytecode.Length > 0;
        bool hasCompute = bytecode.ComputeBytecode.Length > 0;
        if (!hasGraphics && !hasCompute)
            return null;

        var key = new CompiledShaderBytecodeHandle(bytecode);
        if (_resources.BytecodeShaders.TryGetValue(key, out D3D11ShaderResource? cached))
            return cached;

        ID3D11Device* device = _device.Get();
        var shader = new D3D11ShaderResource
        {
            VertexBytecode = bytecode.VertexBytecode,
            FragmentBytecode = bytecode.FragmentBytecode,
            ComputeBytecode = bytecode.ComputeBytecode,
            Reflection = D3D11ShaderReflectionInfo.Reflect(
                bytecode.VertexBytecode, bytecode.FragmentBytecode, bytecode.ComputeBytecode),
        };

        if (hasGraphics)
        {
            fixed (byte* pVs = bytecode.VertexBytecode)
                device->CreateVertexShader(pVs, (nuint)bytecode.VertexBytecode.Length, null, shader.VertexShader.GetAddressOf()).ThrowIfFailed();
            fixed (byte* pPs = bytecode.FragmentBytecode)
                device->CreatePixelShader(pPs, (nuint)bytecode.FragmentBytecode.Length, null, shader.PixelShader.GetAddressOf()).ThrowIfFailed();
        }
        if (hasCompute)
        {
            fixed (byte* pCs = bytecode.ComputeBytecode)
                device->CreateComputeShader(pCs, (nuint)bytecode.ComputeBytecode.Length, null, shader.ComputeShader.GetAddressOf()).ThrowIfFailed();
        }

        CreateStageConstantBuffers(device, shader.Reflection.Vertex.ConstantBuffers, shader.VertexCB);
        CreateStageConstantBuffers(device, shader.Reflection.Fragment.ConstantBuffers, shader.PixelCB);
        CreateStageConstantBuffers(device, shader.Reflection.Compute.ConstantBuffers, shader.ComputeCB);

        _resources.BytecodeShaders[key] = shader;
        return shader;
    }

    private static void CreateStageConstantBuffers(
        ID3D11Device* device,
        Dictionary<int, D3D11ConstantBufferInfo> reflected,
        D3D11ConstantBufferSet target)
    {
        foreach (var kv in reflected)
        {
            uint size = (uint)((kv.Value.Size + 15) & ~15);
            if (size == 0) size = 16;
            var desc = new D3D11_BUFFER_DESC
            {
                ByteWidth = size,
                Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
                BindFlags = D3D11_BIND_FLAG.D3D11_BIND_CONSTANT_BUFFER,
            };
            ComPtr<ID3D11Buffer> cb = default;
            device->CreateBuffer(&desc, null, cb.GetAddressOf()).ThrowIfFailed();
            target.Buffers[kv.Key] = cb.Move();
            target.Staging[kv.Key] = new byte[size];
        }
    }
}
