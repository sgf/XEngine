// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using Vortice.Win32.Graphics;
using static Vortice.Win32.Graphics.D3D;
using static Vortice.Win32.Graphics.D3D11;
using static Vortice.Win32.Graphics.DXGICommon;

namespace XEngine.Runtime.Backends.D3D11;

/// <summary>
/// Maps engine graphics enums to DXGI / Direct3D 11 formats and pipeline state enums.
/// Kept separate from the executor so formats and states are auditable in one place.
/// </summary>
internal static class D3D11Formats
{
    public static int BytesPerPixel(TextureImageFormat format) => format switch
    {
        TextureImageFormat.Color4b or TextureImageFormat.Color4bSrgb => 4,
        TextureImageFormat.Byte => 1,
        TextureImageFormat.Short => 2,
        TextureImageFormat.Short2 => 4,
        TextureImageFormat.Short4 => 8,
        TextureImageFormat.Float or TextureImageFormat.Int or TextureImageFormat.UnsignedInt => 4,
        TextureImageFormat.Float2 or TextureImageFormat.Int2 or TextureImageFormat.UnsignedInt2 => 8,
        TextureImageFormat.Float3 or TextureImageFormat.Int3 or TextureImageFormat.UnsignedInt3 => 12,
        TextureImageFormat.Float4 or TextureImageFormat.Int4 or TextureImageFormat.UnsignedInt4 => 16,
        TextureImageFormat.UnsignedShort => 2,
        TextureImageFormat.UnsignedShort2 => 4,
        TextureImageFormat.UnsignedShort4 => 8,
        TextureImageFormat.Depth24f or TextureImageFormat.Depth32f or TextureImageFormat.Depth24Stencil8 => 4,
        TextureImageFormat.Depth16f => 2,
        _ => throw new NotSupportedException($"D3D11 upload for {format} is not supported."),
    };

    public static DXGI_FORMAT ToDxgiFormat(TextureImageFormat format) => format switch
    {
        TextureImageFormat.Color4b => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
        TextureImageFormat.Color4bSrgb => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM_SRGB,
        TextureImageFormat.Byte => DXGI_FORMAT.DXGI_FORMAT_R8_UINT,
        TextureImageFormat.Float => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT,
        TextureImageFormat.Float2 => DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT,
        TextureImageFormat.Float3 => DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT,
        TextureImageFormat.Float4 => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
        TextureImageFormat.Short => DXGI_FORMAT.DXGI_FORMAT_R16_FLOAT,
        TextureImageFormat.Short2 => DXGI_FORMAT.DXGI_FORMAT_R16G16_FLOAT,
        TextureImageFormat.Short3 => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        TextureImageFormat.Short4 => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_FLOAT,
        TextureImageFormat.Int => DXGI_FORMAT.DXGI_FORMAT_R32_SINT,
        TextureImageFormat.Int2 => DXGI_FORMAT.DXGI_FORMAT_R32G32_SINT,
        TextureImageFormat.Int3 => DXGI_FORMAT.DXGI_FORMAT_R32G32B32_SINT,
        TextureImageFormat.Int4 => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_SINT,
        TextureImageFormat.UnsignedShort => DXGI_FORMAT.DXGI_FORMAT_R16_UINT,
        TextureImageFormat.UnsignedShort2 => DXGI_FORMAT.DXGI_FORMAT_R16G16_UINT,
        TextureImageFormat.UnsignedShort3 => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UINT,
        TextureImageFormat.UnsignedShort4 => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_UINT,
        TextureImageFormat.UnsignedInt => DXGI_FORMAT.DXGI_FORMAT_R32_UINT,
        TextureImageFormat.UnsignedInt2 => DXGI_FORMAT.DXGI_FORMAT_R32G32_UINT,
        TextureImageFormat.UnsignedInt3 => DXGI_FORMAT.DXGI_FORMAT_R32G32B32_UINT,
        TextureImageFormat.UnsignedInt4 => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_UINT,
        TextureImageFormat.Depth16f => DXGI_FORMAT.DXGI_FORMAT_D16_UNORM,
        TextureImageFormat.Depth24f => DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT,
        TextureImageFormat.Depth32f => DXGI_FORMAT.DXGI_FORMAT_D32_FLOAT,
        TextureImageFormat.Depth24Stencil8 => DXGI_FORMAT.DXGI_FORMAT_D24_UNORM_S8_UINT,
        _ => throw new NotSupportedException($"D3D11 does not support texture format {format}."),
    };

    /// <summary>
    /// Depth attachments use typed depth formats for DSV creation, but SRVs need a readable
    /// depth representation. Returns the matching SRV format for depth formats, or the normal
    /// format otherwise.
    /// </summary>
    public static DXGI_FORMAT ToShaderResourceFormat(TextureImageFormat format) => format switch
    {
        TextureImageFormat.Depth16f => DXGI_FORMAT.DXGI_FORMAT_R16_UNORM,
        TextureImageFormat.Depth24f => DXGI_FORMAT.DXGI_FORMAT_R24_UNORM_X8_TYPELESS,
        TextureImageFormat.Depth24Stencil8 => DXGI_FORMAT.DXGI_FORMAT_R24_UNORM_X8_TYPELESS,
        TextureImageFormat.Depth32f => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT,
        _ => ToDxgiFormat(format),
    };

    public static bool IsDepth(TextureImageFormat format) => format is
        TextureImageFormat.Depth16f or TextureImageFormat.Depth24f or
        TextureImageFormat.Depth32f or TextureImageFormat.Depth24Stencil8;

    public static D3D_PRIMITIVE_TOPOLOGY ToTopology(Topology topology) => topology switch
    {
        Topology.Points => D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_POINTLIST,
        Topology.Lines => D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_LINELIST,
        Topology.LineStrip => D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_LINESTRIP,
        Topology.Triangles => D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST,
        Topology.TriangleStrip => D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP,
        // LineLoop / TriangleFan / Quads have no D3D11 equivalent and are not expanded here.
        _ => D3D_PRIMITIVE_TOPOLOGY.D3D_PRIMITIVE_TOPOLOGY_UNDEFINED,
    };

    public static DXGI_FORMAT ToVertexFormat(VertexFormat.VertexType type, byte count, bool normalized) =>
        (type, count, normalized) switch
        {
            (VertexFormat.VertexType.Float, 1, _) => DXGI_FORMAT.DXGI_FORMAT_R32_FLOAT,
            (VertexFormat.VertexType.Float, 2, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32_FLOAT,
            (VertexFormat.VertexType.Float, 3, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32B32_FLOAT,
            (VertexFormat.VertexType.Float, 4, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
            (VertexFormat.VertexType.Byte, 4, true) => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_SNORM,
            (VertexFormat.VertexType.Byte, 4, false) => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_SINT,
            (VertexFormat.VertexType.UnsignedByte, 4, true) => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            (VertexFormat.VertexType.UnsignedByte, 4, false) => DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UINT,
            (VertexFormat.VertexType.Short, 2, true) => DXGI_FORMAT.DXGI_FORMAT_R16G16_SNORM,
            (VertexFormat.VertexType.Short, 2, false) => DXGI_FORMAT.DXGI_FORMAT_R16G16_SINT,
            (VertexFormat.VertexType.Short, 4, true) => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_SNORM,
            (VertexFormat.VertexType.Short, 4, false) => DXGI_FORMAT.DXGI_FORMAT_R16G16B16A16_SINT,
            (VertexFormat.VertexType.Int, 1, _) => DXGI_FORMAT.DXGI_FORMAT_R32_SINT,
            (VertexFormat.VertexType.Int, 2, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32_SINT,
            (VertexFormat.VertexType.Int, 3, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32B32_SINT,
            (VertexFormat.VertexType.Int, 4, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_SINT,
            (VertexFormat.VertexType.UnsignedInt, 1, _) => DXGI_FORMAT.DXGI_FORMAT_R32_UINT,
            (VertexFormat.VertexType.UnsignedInt, 2, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32_UINT,
            (VertexFormat.VertexType.UnsignedInt, 3, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32B32_UINT,
            (VertexFormat.VertexType.UnsignedInt, 4, _) => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_UINT,
            _ => DXGI_FORMAT.DXGI_FORMAT_R32G32B32A32_FLOAT,
        };

    public static void GetVertexSemantic(uint semantic, out string name, out uint index)
    {
        switch ((VertexFormat.VertexSemantic)semantic)
        {
            case VertexFormat.VertexSemantic.Position: name = "POSITION"; index = 0; return;
            case VertexFormat.VertexSemantic.TexCoord0: name = "TEXCOORD"; index = 0; return;
            case VertexFormat.VertexSemantic.TexCoord1: name = "TEXCOORD"; index = 1; return;
            case VertexFormat.VertexSemantic.TexCoord2: name = "TEXCOORD"; index = 2; return;
            case VertexFormat.VertexSemantic.TexCoord3: name = "TEXCOORD"; index = 3; return;
            case VertexFormat.VertexSemantic.Normal: name = "NORMAL"; index = 0; return;
            case VertexFormat.VertexSemantic.Color: name = "COLOR"; index = 0; return;
            case VertexFormat.VertexSemantic.Tangent: name = "TANGENT"; index = 0; return;
            case VertexFormat.VertexSemantic.BoneIndex: name = "BLENDINDICES"; index = 0; return;
            case VertexFormat.VertexSemantic.BoneWeight: name = "BLENDWEIGHT"; index = 0; return;
            default: name = "TEXCOORD"; index = semantic; return;
        }
    }

    public static D3D11_COMPARISON_FUNC ToComparison(RasterizerState.DepthMode mode) => mode switch
    {
        RasterizerState.DepthMode.Never => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
        RasterizerState.DepthMode.Less => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS,
        RasterizerState.DepthMode.Equal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_EQUAL,
        RasterizerState.DepthMode.Lequal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL,
        RasterizerState.DepthMode.Greater => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER,
        RasterizerState.DepthMode.Notequal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NOT_EQUAL,
        RasterizerState.DepthMode.Gequal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL,
        RasterizerState.DepthMode.Always => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
        _ => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL,
    };

    public static D3D11_COMPARISON_FUNC ToComparison(RasterizerState.StencilFunction function) => function switch
    {
        RasterizerState.StencilFunction.Never => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NEVER,
        RasterizerState.StencilFunction.Less => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS,
        RasterizerState.StencilFunction.Equal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_EQUAL,
        RasterizerState.StencilFunction.Lequal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_LESS_EQUAL,
        RasterizerState.StencilFunction.Greater => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER,
        RasterizerState.StencilFunction.Notequal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_NOT_EQUAL,
        RasterizerState.StencilFunction.Gequal => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_GREATER_EQUAL,
        RasterizerState.StencilFunction.Always => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
        _ => D3D11_COMPARISON_FUNC.D3D11_COMPARISON_ALWAYS,
    };

    public static D3D11_STENCIL_OP ToStencilOp(RasterizerState.StencilOp op) => op switch
    {
        RasterizerState.StencilOp.Keep => D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
        RasterizerState.StencilOp.Zero => D3D11_STENCIL_OP.D3D11_STENCIL_OP_ZERO,
        RasterizerState.StencilOp.Replace => D3D11_STENCIL_OP.D3D11_STENCIL_OP_REPLACE,
        RasterizerState.StencilOp.Incr => D3D11_STENCIL_OP.D3D11_STENCIL_OP_INCR_SAT,
        RasterizerState.StencilOp.IncrWrap => D3D11_STENCIL_OP.D3D11_STENCIL_OP_INCR,
        RasterizerState.StencilOp.Decr => D3D11_STENCIL_OP.D3D11_STENCIL_OP_DECR_SAT,
        RasterizerState.StencilOp.DecrWrap => D3D11_STENCIL_OP.D3D11_STENCIL_OP_DECR,
        RasterizerState.StencilOp.Invert => D3D11_STENCIL_OP.D3D11_STENCIL_OP_INVERT,
        _ => D3D11_STENCIL_OP.D3D11_STENCIL_OP_KEEP,
    };

    public static D3D11_CULL_MODE ToCullMode(RasterizerState.PolyFace face) => face switch
    {
        RasterizerState.PolyFace.None => D3D11_CULL_MODE.D3D11_CULL_NONE,
        RasterizerState.PolyFace.Front => D3D11_CULL_MODE.D3D11_CULL_FRONT,
        RasterizerState.PolyFace.Back => D3D11_CULL_MODE.D3D11_CULL_BACK,
        _ => D3D11_CULL_MODE.D3D11_CULL_NONE,
    };

    public static D3D11_BLEND ToBlend(RasterizerState.Blending b) => b switch
    {
        RasterizerState.Blending.Zero => D3D11_BLEND.D3D11_BLEND_ZERO,
        RasterizerState.Blending.One => D3D11_BLEND.D3D11_BLEND_ONE,
        RasterizerState.Blending.SrcColor => D3D11_BLEND.D3D11_BLEND_SRC_COLOR,
        RasterizerState.Blending.OneMinusSrcColor => D3D11_BLEND.D3D11_BLEND_INV_SRC_COLOR,
        RasterizerState.Blending.DstColor => D3D11_BLEND.D3D11_BLEND_DEST_COLOR,
        RasterizerState.Blending.OneMinusDstColor => D3D11_BLEND.D3D11_BLEND_INV_DEST_COLOR,
        RasterizerState.Blending.SrcAlpha => D3D11_BLEND.D3D11_BLEND_SRC_ALPHA,
        RasterizerState.Blending.OneMinusSrcAlpha => D3D11_BLEND.D3D11_BLEND_INV_SRC_ALPHA,
        RasterizerState.Blending.DstAlpha => D3D11_BLEND.D3D11_BLEND_DEST_ALPHA,
        RasterizerState.Blending.OneMinusDstAlpha => D3D11_BLEND.D3D11_BLEND_INV_DEST_ALPHA,
        RasterizerState.Blending.ConstantColor => D3D11_BLEND.D3D11_BLEND_BLEND_FACTOR,
        RasterizerState.Blending.OneMinusConstantColor => D3D11_BLEND.D3D11_BLEND_INV_BLEND_FACTOR,
        RasterizerState.Blending.ConstantAlpha => D3D11_BLEND.D3D11_BLEND_BLEND_FACTOR,
        RasterizerState.Blending.OneMinusConstantAlpha => D3D11_BLEND.D3D11_BLEND_INV_BLEND_FACTOR,
        RasterizerState.Blending.SrcAlphaSaturate => D3D11_BLEND.D3D11_BLEND_SRC_ALPHA_SAT,
        RasterizerState.Blending.Src1Color => D3D11_BLEND.D3D11_BLEND_SRC1_COLOR,
        RasterizerState.Blending.OneMinusSrc1Color => D3D11_BLEND.D3D11_BLEND_INV_SRC1_COLOR,
        RasterizerState.Blending.Src1Alpha => D3D11_BLEND.D3D11_BLEND_SRC1_ALPHA,
        RasterizerState.Blending.OneMinusSrc1Alpha => D3D11_BLEND.D3D11_BLEND_INV_SRC1_ALPHA,
        _ => D3D11_BLEND.D3D11_BLEND_ONE,
    };

    public static D3D11_BLEND_OP ToBlendOp(RasterizerState.BlendMode mode) => mode switch
    {
        RasterizerState.BlendMode.Add => D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
        RasterizerState.BlendMode.Subtract => D3D11_BLEND_OP.D3D11_BLEND_OP_SUBTRACT,
        RasterizerState.BlendMode.ReverseSubtract => D3D11_BLEND_OP.D3D11_BLEND_OP_REV_SUBTRACT,
        RasterizerState.BlendMode.Min => D3D11_BLEND_OP.D3D11_BLEND_OP_MIN,
        RasterizerState.BlendMode.Max => D3D11_BLEND_OP.D3D11_BLEND_OP_MAX,
        _ => D3D11_BLEND_OP.D3D11_BLEND_OP_ADD,
    };

    public static D3D11_COLOR_WRITE_ENABLE ToColorWriteMask(RasterizerState.ColorChannels mask)
    {
        D3D11_COLOR_WRITE_ENABLE result = 0;
        if ((mask & RasterizerState.ColorChannels.Red) != 0) result |= D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_RED;
        if ((mask & RasterizerState.ColorChannels.Green) != 0) result |= D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_GREEN;
        if ((mask & RasterizerState.ColorChannels.Blue) != 0) result |= D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_BLUE;
        if ((mask & RasterizerState.ColorChannels.Alpha) != 0) result |= D3D11_COLOR_WRITE_ENABLE.D3D11_COLOR_WRITE_ENABLE_ALPHA;
        return result;
    }

    public static D3D11_TEXTURE_ADDRESS_MODE ToAddressMode(TextureWrap wrap, byte axis) => wrap switch
    {
        TextureWrap.Repeat => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_WRAP,
        TextureWrap.MirroredRepeat => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_MIRROR,
        TextureWrap.ClampToBorder => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_BORDER,
        TextureWrap.ClampToEdge => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
        _ => D3D11_TEXTURE_ADDRESS_MODE.D3D11_TEXTURE_ADDRESS_CLAMP,
    };

    public static D3D11_FILTER ToFilter(TextureMin min, TextureMag mag, bool comparison)
    {
        bool minLinear = min is TextureMin.Linear or TextureMin.LinearMipmapNearest or TextureMin.LinearMipmapLinear;
        bool magLinear = mag == TextureMag.Linear;
        bool mipLinear = min is TextureMin.NearestMipmapLinear or TextureMin.LinearMipmapLinear;
        bool mipNearest = min is TextureMin.NearestMipmapNearest or TextureMin.LinearMipmapNearest;

        if (comparison)
        {
            if (!minLinear && !magLinear && !mipLinear && !mipNearest) return D3D11_FILTER.D3D11_FILTER_COMPARISON_MIN_MAG_MIP_POINT;
            if (minLinear && magLinear && mipLinear) return D3D11_FILTER.D3D11_FILTER_COMPARISON_MIN_MAG_MIP_LINEAR;
            if (minLinear && magLinear && mipNearest) return D3D11_FILTER.D3D11_FILTER_COMPARISON_MIN_MAG_LINEAR_MIP_POINT;
            return D3D11_FILTER.D3D11_FILTER_COMPARISON_MIN_MAG_MIP_LINEAR;
        }

        if (!minLinear && !magLinear && !mipLinear && !mipNearest) return D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_POINT;
        if (minLinear && magLinear && mipLinear) return D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
        if (minLinear && magLinear && mipNearest) return D3D11_FILTER.D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
        if (!minLinear && !magLinear && mipNearest) return D3D11_FILTER.D3D11_FILTER_MIN_MAG_POINT_MIP_LINEAR;
        return D3D11_FILTER.D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    }
}
