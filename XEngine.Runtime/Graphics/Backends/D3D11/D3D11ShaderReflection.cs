// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

using XEngine.Runtime.RHI;

using Vortice.Win32;
using Vortice.Win32.Graphics;
using static Vortice.Win32.Graphics.D3D;
using static Vortice.Win32.Graphics.D3D11;
using static Vortice.Win32.Graphics.FXC;

namespace XEngine.Runtime.Backends.D3D11;

/// <summary>One reflected constant-buffer variable (name, byte offset, scalar shape).</summary>
internal readonly struct D3D11VariableDesc
{
    public readonly string Name;
    public readonly int Offset;
    public readonly int Size;
    public readonly int Rows;
    public readonly int Columns;
    public readonly int Elements;
    public readonly D3D_SHADER_VARIABLE_CLASS Class;
    public readonly D3D_SHADER_VARIABLE_TYPE ScalarType;

    public D3D11VariableDesc(string name, int offset, int size, int rows, int columns, int elements,
        D3D_SHADER_VARIABLE_CLASS @class, D3D_SHADER_VARIABLE_TYPE scalarType)
    {
        Name = name;
        Offset = offset;
        Size = size;
        Rows = rows;
        Columns = columns;
        Elements = elements;
        Class = @class;
        ScalarType = scalarType;
    }

    /// <summary>Size of one array element, or the variable size when not an array.</summary>
    public int ElementSize => Elements > 1 && Size >= Elements ? Size / Elements : Size;
}

internal sealed class D3D11ConstantBufferInfo
{
    public int Slot;
    public string Name = string.Empty;
    public int Size;
    public readonly List<D3D11VariableDesc> Variables = [];
}

internal sealed class D3D11ShaderStageReflection
{
    public readonly Dictionary<int, D3D11ConstantBufferInfo> ConstantBuffers = [];
    public readonly Dictionary<int, string> Textures = [];
    public readonly Dictionary<int, string> Samplers = [];
    public readonly Dictionary<int, string> UnorderedAccessViews = [];
    public readonly List<ShaderVertexInputSlot> Inputs = [];
}

/// <summary>
/// Reflection of compiled DXBC bytecode via <c>D3DReflect</c> (d3dcompiler_47.dll).
/// Supplies exact cbuffer byte offsets so the D3D11 executor can upload named
/// engine properties without depending on the OpenGL std140 packing layout.
/// </summary>
internal sealed class D3D11ShaderReflectionInfo
{
    public D3D11ShaderStageReflection Vertex { get; } = new();
    public D3D11ShaderStageReflection Fragment { get; } = new();
    public D3D11ShaderStageReflection Compute { get; } = new();

    /// <summary>Union of VS + PS + CS constant buffers keyed by register(bN).</summary>
    public Dictionary<int, D3D11ConstantBufferInfo> ConstantBuffers { get; } = [];

    /// <summary>Union of VS + PS + CS texture bindings keyed by register(tN).</summary>
    public Dictionary<int, string> Textures { get; } = [];

    /// <summary>Union of VS + PS + CS sampler bindings keyed by register(sN).</summary>
    public Dictionary<int, string> Samplers { get; } = [];

    /// <summary>Union of CS unordered access views keyed by register(uN).</summary>
    public Dictionary<int, string> UnorderedAccessViews { get; } = [];

    public static D3D11ShaderReflectionInfo Reflect(byte[]? vertexBytecode, byte[]? fragmentBytecode, byte[]? computeBytecode = null)
    {
        var info = new D3D11ShaderReflectionInfo();
        if (vertexBytecode is { Length: > 0 })
            ReflectStage(vertexBytecode, info.Vertex, isVertex: true);
        if (fragmentBytecode is { Length: > 0 })
            ReflectStage(fragmentBytecode, info.Fragment, isVertex: false);
        if (computeBytecode is { Length: > 0 })
            ReflectStage(computeBytecode, info.Compute, isVertex: false);

        Merge(info.Vertex.ConstantBuffers, info.ConstantBuffers);
        Merge(info.Fragment.ConstantBuffers, info.ConstantBuffers);
        Merge(info.Compute.ConstantBuffers, info.ConstantBuffers);
        MergeNames(info.Vertex.Textures, info.Textures);
        MergeNames(info.Fragment.Textures, info.Textures);
        MergeNames(info.Compute.Textures, info.Textures);
        MergeNames(info.Vertex.Samplers, info.Samplers);
        MergeNames(info.Fragment.Samplers, info.Samplers);
        MergeNames(info.Compute.Samplers, info.Samplers);
        MergeNames(info.Compute.UnorderedAccessViews, info.UnorderedAccessViews);
        return info;
    }

    private static void Merge(Dictionary<int, D3D11ConstantBufferInfo> source, Dictionary<int, D3D11ConstantBufferInfo> target)
    {
        foreach (var kv in source)
        {
            if (!target.TryGetValue(kv.Key, out D3D11ConstantBufferInfo? existing))
            {
                // Clone so merging another stage never mutates a stage's own reflection info.
                var copy = new D3D11ConstantBufferInfo
                {
                    Slot = kv.Value.Slot,
                    Name = kv.Value.Name,
                    Size = kv.Value.Size,
                };
                copy.Variables.AddRange(kv.Value.Variables);
                target[kv.Key] = copy;
                continue;
            }

            if (existing.Size < kv.Value.Size)
                existing.Size = kv.Value.Size;
            foreach (var variable in kv.Value.Variables)
            {
                bool found = false;
                for (int i = 0; i < existing.Variables.Count; i++)
                    if (existing.Variables[i].Name == variable.Name)
                    {
                        found = true;
                        break;
                    }
                if (!found)
                    existing.Variables.Add(variable);
            }
        }
    }

    private static void MergeNames(Dictionary<int, string> source, Dictionary<int, string> target)
    {
        foreach (var kv in source)
            target.TryAdd(kv.Key, kv.Value);
    }

    private static unsafe void ReflectStage(byte[] bytecode, D3D11ShaderStageReflection stage, bool isVertex)
    {
        Guid iid = ID3D11ShaderReflection.IID_ID3D11ShaderReflection;
        ComPtr<ID3D11ShaderReflection> reflector = default;
        fixed (byte* pBytes = bytecode)
        {
            D3DReflect(pBytes, (nuint)bytecode.Length, &iid, (void**)reflector.GetAddressOf()).ThrowIfFailed();
        }

        try
        {
            ID3D11ShaderReflection* r = reflector.Get();
            D3D11_SHADER_DESC desc;
            r->GetDesc(&desc).ThrowIfFailed();

            for (uint i = 0; i < desc.BoundResources; i++)
            {
                D3D11_SHADER_INPUT_BIND_DESC bind;
                r->GetResourceBindingDesc(i, &bind).ThrowIfFailed();
                string name = Marshal.PtrToStringUTF8((nint)bind.Name) ?? string.Empty;
                int slot = (int)bind.BindPoint;

                switch (bind.Type)
                {
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_CBUFFER:
                    {
                        ID3D11ShaderReflectionConstantBuffer* cb = r->GetConstantBufferByName(bind.Name);
                        D3D11_SHADER_BUFFER_DESC cbDesc;
                        cb->GetDesc(&cbDesc).ThrowIfFailed();

                        var info = new D3D11ConstantBufferInfo
                        {
                            Slot = slot,
                            Name = name,
                            Size = (int)cbDesc.Size,
                        };

                        for (uint v = 0; v < cbDesc.Variables; v++)
                        {
                            ID3D11ShaderReflectionVariable* variable = cb->GetVariableByIndex(v);
                            D3D11_SHADER_VARIABLE_DESC varDesc;
                            variable->GetDesc(&varDesc).ThrowIfFailed();
                            D3D11_SHADER_TYPE_DESC typeDesc;
                            variable->GetType()->GetDesc(&typeDesc).ThrowIfFailed();

                            info.Variables.Add(new D3D11VariableDesc(
                                Marshal.PtrToStringUTF8((nint)varDesc.Name) ?? string.Empty,
                                (int)varDesc.StartOffset,
                                (int)varDesc.Size,
                                (int)typeDesc.Rows,
                                (int)typeDesc.Columns,
                                (int)typeDesc.Elements,
                                typeDesc.Class,
                                typeDesc.Type));
                        }

                        stage.ConstantBuffers[slot] = info;
                        break;
                    }
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_TEXTURE:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_STRUCTURED:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_BYTEADDRESS:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_TBUFFER:
                        stage.Textures[slot] = name;
                        break;
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_SAMPLER:
                        stage.Samplers[slot] = name;
                        break;
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_UAV_RWTYPED:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_UAV_RWSTRUCTURED:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_UAV_RWBYTEADDRESS:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_UAV_APPEND_STRUCTURED:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_UAV_CONSUME_STRUCTURED:
                    case D3D_SHADER_INPUT_TYPE.D3D_SIT_UAV_RWSTRUCTURED_WITH_COUNTER:
                        stage.UnorderedAccessViews[slot] = name;
                        break;
                }
            }

            // Only vertex shaders carry user input semantics (pixel shaders carry SV_Position etc.).
            if (isVertex && desc.InputParameters > 0)
            {
                for (uint i = 0; i < desc.InputParameters; i++)
                {
                    D3D11_SIGNATURE_PARAMETER_DESC param;
                    r->GetInputParameterDesc(i, &param).ThrowIfFailed();
                    string semanticName = Marshal.PtrToStringUTF8((nint)param.SemanticName) ?? string.Empty;
                    if (param.SystemValueType != D3D_NAME.D3D_NAME_UNDEFINED)
                        continue;

                    uint semantic = semanticName switch
                    {
                        "POSITION" => (uint)VertexFormat.VertexSemantic.Position,
                        "NORMAL" => (uint)VertexFormat.VertexSemantic.Normal,
                        "COLOR" or "COLOR0" => (uint)VertexFormat.VertexSemantic.Color,
                        "TANGENT" => (uint)VertexFormat.VertexSemantic.Tangent,
                        "BLENDINDICES" => (uint)VertexFormat.VertexSemantic.BoneIndex,
                        "BLENDWEIGHT" => (uint)VertexFormat.VertexSemantic.BoneWeight,
                        "TEXCOORD" => param.SemanticIndex switch
                        {
                            0 => (uint)VertexFormat.VertexSemantic.TexCoord0,
                            1 => (uint)VertexFormat.VertexSemantic.TexCoord1,
                            2 => (uint)VertexFormat.VertexSemantic.TexCoord2,
                            3 => (uint)VertexFormat.VertexSemantic.TexCoord3,
                            _ => (uint)VertexFormat.VertexSemantic.TexCoord0 + param.SemanticIndex,
                        },
                        _ => 0,
                    };
                    stage.Inputs.Add(new ShaderVertexInputSlot(semantic, param.Register, semanticName, param.SemanticIndex));
                }
            }
        }
        finally
        {
            reflector.Dispose();
        }
    }
}
