// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

using XEngine.Runtime.Backends.D3D11;

using Vortice.Win32;
using Vortice.Win32.Graphics;
using static Vortice.Win32.Graphics.D3D;
using static Vortice.Win32.Graphics.D3D11;
using static Vortice.Win32.Graphics.FXC;

namespace XEngine.Runtime.RHI.Shaders;

/// <summary>
/// Compiles XEngine HLSL to DXBC (Shader Model 5.0) via <c>d3dcompiler_47.dll</c>
/// for the Direct3D 11 backend. Uses the same SLANGPROGRAM HLSL sources as D3D12/Vulkan
/// and resolves <c>#include "XEngineCG"</c> style headers from the embedded
/// <c>Assets/Defaults</c> library. Desktop-only; never shipped on mobile/web players.
/// </summary>
public sealed unsafe class FxcShaderCompiler : IShaderCompiler
{
    // FXC's O3 unroller rejects some dynamic light loops in the Standard HLSL (X3511);
    // O1 + PREFER_FLOW_CONTROL keeps those loops intact on SM5.0.
    private const D3DCOMPILE CompileFlags =
        D3DCOMPILE.D3DCOMPILE_PACK_MATRIX_COLUMN_MAJOR |
        D3DCOMPILE.D3DCOMPILE_OPTIMIZATION_LEVEL1 |
        D3DCOMPILE.D3DCOMPILE_PREFER_FLOW_CONTROL;

    private static readonly object s_includeLock = new();
    private static Dictionary<string, string>? s_includeCache;

    public ShaderCompileResult Compile(ShaderCompileRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.TargetBackend != GraphicsBackend.Direct3D11)
            return ShaderCompileResult.Fail($"FxcShaderCompiler only targets Direct3D11 (got {request.TargetBackend}).");
        if (request.Language != ShaderLanguage.Hlsl)
            return ShaderCompileResult.Fail($"FxcShaderCompiler requires HLSL source (got {request.Language}).");

        try
        {
            bool hasGraphics = !string.IsNullOrWhiteSpace(request.VertexSource) && !string.IsNullOrWhiteSpace(request.FragmentSource);
            bool hasCompute = !string.IsNullOrWhiteSpace(request.ComputeSource);
            if (!hasGraphics && !hasCompute)
                return ShaderCompileResult.Fail("FxcShaderCompiler requires vertex+fragment or compute source.");
            if (hasGraphics && hasCompute)
                return ShaderCompileResult.Fail("FxcShaderCompiler does not compile combined graphics and compute sources.");

            byte[]? vsBytes = null;
            byte[]? psBytes = null;
            byte[]? csBytes = null;

            if (hasGraphics)
            {
                string vsSource = ApplyFxcSamplerRemap(ApplyFxcLoopAttributes(ExpandIncludes(request.VertexSource!)));
                string psSource = ApplyFxcSamplerRemap(ApplyFxcLoopAttributes(ExpandIncludes(request.FragmentSource!)));

                vsBytes = CompileStage(vsSource, request.VertexEntryPoint, "vs_5_0", request.Keywords, request.ExtraDefines, "vertex");
                psBytes = CompileStage(psSource, request.FragmentEntryPoint, "ps_5_0", request.Keywords, request.ExtraDefines, "pixel");
            }
            else
            {
                string csSource = ApplyFxcSamplerRemap(ApplyFxcLoopAttributes(ExpandIncludes(request.ComputeSource!)));
                csBytes = CompileStage(csSource, request.ComputeEntryPoint, "cs_5_0", request.Keywords, request.ExtraDefines, "compute");
            }

            D3D11ShaderReflectionInfo reflection = D3D11ShaderReflectionInfo.Reflect(vsBytes, psBytes, csBytes);
            ShaderBindingLayout layout = BuildBindingLayout(reflection);
            ShaderVertexInputLayout vertexInput = new() { Inputs = [.. reflection.Vertex.Inputs] };

            return new ShaderCompileResult
            {
                Success = true,
                Format = ShaderBytecodeFormat.Dxbc,
                VertexBytecode = vsBytes,
                FragmentBytecode = psBytes,
                ComputeBytecode = csBytes,
                BindingLayout = layout,
                VertexInputLayout = vertexInput,
            };
        }
        catch (Exception ex)
        {
            return ShaderCompileResult.Fail($"FXC DXBC compile failed: {ex.Message}");
        }
    }

    private static byte[] CompileStage(
        string source,
        string entryPoint,
        string target,
        IReadOnlyDictionary<string, bool>? keywords,
        IReadOnlyList<string>? extraDefines,
        string stageName)
    {
        var defines = new List<(string Name, string Value)>();
        if (keywords != null)
        {
            foreach (var kv in keywords)
                if (kv.Value)
                    defines.Add((kv.Key, "1"));
        }
        if (extraDefines != null)
        {
            foreach (string define in extraDefines)
                defines.Add((define, "1"));
        }

        var nativeDefines = new D3D_SHADER_MACRO[defines.Count + 1];
        var allocations = new List<nint>();
        try
        {
            for (int i = 0; i < defines.Count; i++)
            {
                nativeDefines[i].Name = (byte*)Marshal.StringToCoTaskMemUTF8(defines[i].Name);
                nativeDefines[i].Definition = (byte*)Marshal.StringToCoTaskMemUTF8(defines[i].Value);
                allocations.Add((nint)nativeDefines[i].Name);
                allocations.Add((nint)nativeDefines[i].Definition);
            }

            byte[] sourceBytes = Encoding.UTF8.GetBytes(source);
            byte[] entryBytes = Encoding.UTF8.GetBytes(entryPoint);
            byte[] targetBytes = Encoding.UTF8.GetBytes(target);

            using ComPtr<ID3DBlob> code = default;
            using ComPtr<ID3DBlob> errors = default;
            HRESULT hr;
            fixed (byte* pSource = sourceBytes)
            fixed (byte* pEntry = entryBytes)
            fixed (byte* pTarget = targetBytes)
            fixed (D3D_SHADER_MACRO* pDefines = nativeDefines)
            {
                hr = D3DCompile(
                    pSource,
                    (nuint)sourceBytes.Length,
                    null,
                    nativeDefines.Length > 1 ? pDefines : null,
                    null,
                    pEntry,
                    pTarget,
                    CompileFlags,
                    0u,
                    code.GetAddressOf(),
                    errors.GetAddressOf());
            }

            if (hr.Failure)
            {
                string? errorText = errors.Get() != null
                    ? Marshal.PtrToStringUTF8((nint)errors.Get()->GetBufferPointer())
                    : null;
                throw new InvalidOperationException($"FXC {stageName} compile ({target}, {entryPoint}) failed: {errorText?.Trim() ?? hr.ToString()}");
            }

            ID3DBlob* blob = code.Get();
            byte[] result = new byte[(int)blob->GetBufferSize()];
            if (result.Length > 0)
                Marshal.Copy((nint)blob->GetBufferPointer(), result, 0, result.Length);
            return result;
        }
        finally
        {
            foreach (nint ptr in allocations)
                Marshal.FreeCoTaskMem(ptr);
        }
    }

    private static ShaderBindingLayout BuildBindingLayout(D3D11ShaderReflectionInfo reflection)
    {
        var buffers = new List<ShaderBindingSlot>(reflection.ConstantBuffers.Count);
        foreach (var kv in reflection.ConstantBuffers)
        {
            D3D11ConstantBufferInfo cb = kv.Value;
            var fields = new ShaderUniformField[cb.Variables.Count];
            for (int i = 0; i < cb.Variables.Count; i++)
            {
                D3D11VariableDesc v = cb.Variables[i];
                fields[i] = new ShaderUniformField(
                    v.Name,
                    v.Offset,
                    v.Size,
                    v.ScalarType == D3D_SHADER_VARIABLE_TYPE.D3D_SVT_INT ? ShaderScalarType.Int32 : ShaderScalarType.Float32,
                    (byte)(v.Rows > 0 ? v.Rows : 1),
                    (byte)(v.Columns > 0 ? v.Columns : 1),
                    v.Elements,
                    v.Elements > 1 ? v.ElementSize : 0,
                    v.Class is D3D_SHADER_VARIABLE_CLASS.D3D_SVC_MATRIX_ROWS or D3D_SHADER_VARIABLE_CLASS.D3D_SVC_MATRIX_COLUMNS
                        ? 16 : 0);
            }

            buffers.Add(new ShaderBindingSlot(
                ShaderBindingKind.Buffer,
                kv.Key,
                cb.Name,
                byteSize: cb.Size,
                uniformFields: fields,
                physicalBinding: kv.Key,
                physicalSpace: 0));
        }

        var textures = new List<ShaderBindingSlot>(reflection.Textures.Count);
        foreach (var kv in reflection.Textures)
        {
            textures.Add(new ShaderBindingSlot(
                ShaderBindingKind.Texture,
                kv.Key,
                kv.Value,
                physicalBinding: kv.Key,
                physicalSpace: 0));
        }

        var samplers = new List<ShaderBindingSlot>(reflection.Samplers.Count);
        foreach (var kv in reflection.Samplers)
        {
            samplers.Add(new ShaderBindingSlot(
                ShaderBindingKind.Sampler,
                kv.Key,
                kv.Value,
                physicalBinding: kv.Key,
                physicalSpace: 0));
        }

        foreach (var kv in reflection.UnorderedAccessViews)
        {
            buffers.Add(new ShaderBindingSlot(
                ShaderBindingKind.StorageBuffer,
                kv.Key,
                kv.Value,
                stages: ShaderStageMask.Compute,
                physicalBinding: kv.Key,
                physicalSpace: 0));
        }

        return new ShaderBindingLayout
        {
            Buffers = buffers.ToArray(),
            Textures = textures.ToArray(),
            Samplers = samplers.ToArray(),
        };
    }

    private static readonly Regex s_forLoop = new(
        @"^(\s*)(for\s*\(([^;]*);([^;]*);([^)]*)\))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex s_constantBound = new(
        @"^\s*[A-Za-z_]\w*\s*(?:<|<=|!=|>)\s*(?:[0-9]|[12][0-9]|3[01])\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex s_whileLoop = new(
        @"^(\s*)(while\s*\()",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex s_samplerMacro = new(
        @"^\s*#define\s+(XENGINE_\w+_SAMPLER_REGISTER)\s+s(\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);
    private static readonly Regex s_samplerDecl = new(
        @"^(\s*(?:SamplerState|SamplerComparisonState)\s+(\w+)\s*:\s*register\()([A-Za-z_]\w*|s\d+)(\))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    /// <summary>
    /// FXC's SM5.0 automatic unroller tries to unroll loops with texture-gradient operations
    /// and dynamic bounds (e.g. Standard's clustered light loop with up to 33+ iterations),
    /// failing with X3511. Annotating dynamic loops with <c>[loop]</c> keeps them as real
    /// SM5.0 dynamic loops; constant small loops keep their existing unroll behavior.
    /// </summary>
    private static string ApplyFxcLoopAttributes(string source)
    {
        string[] lines = source.Split('\n');
        var sb = new StringBuilder(source.Length + 256);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            if (!line.Contains("for (", StringComparison.Ordinal) && !line.Contains("while (", StringComparison.Ordinal))
            {
                sb.Append(line).Append('\n');
                continue;
            }

            // Don't duplicate an attribute already placed on the preceding line ([loop] / [unroll]).
            bool hasPriorAttribute = false;
            for (int p = i - 1; p >= 0 && p >= i - 3; p--)
            {
                string prev = lines[p].Trim();
                if (prev.Length == 0) continue;
                hasPriorAttribute = prev.StartsWith("[loop", StringComparison.Ordinal) ||
                                    prev.StartsWith("[unroll", StringComparison.Ordinal);
                break;
            }
            if (hasPriorAttribute)
            {
                sb.Append(line).Append('\n');
                continue;
            }

            Match forMatch = s_forLoop.Match(line);
            if (forMatch.Success)
            {
                if (!s_constantBound.IsMatch(forMatch.Groups[4].Value))
                    line = forMatch.Groups[1].Value + "[loop] " + forMatch.Groups[2].Value + line.Substring(forMatch.Length);
            }
            else
            {
                Match whileMatch = s_whileLoop.Match(line);
                if (whileMatch.Success)
                    line = whileMatch.Groups[1].Value + "[loop] " + whileMatch.Groups[2].Value + line.Substring(whileMatch.Length);
            }
            sb.Append(line).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// SM5.0 (ps_5_0) exposes at most 16 sampler registers (s0..s15), while the shared
    /// SM6/Slang shader library assigns samplers up to s35. Remap out-of-range sampler
    /// declarations onto a free s0..s15 slot (or alias onto an existing sampler when all
    /// 16 are occupied). The D3D11 executor binds sampler state by reflected slot, so
    /// aliasing preserves sampling behaviour with per-texture sampler states.
    /// </summary>
    private static string ApplyFxcSamplerRemap(string source)
    {
        var macroSlots = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (Match m in s_samplerMacro.Matches(source))
            macroSlots[m.Groups[1].Value] = int.Parse(m.Groups[2].Value);
        if (macroSlots.Count == 0 && !s_samplerDecl.IsMatch(source))
            return source;

        string[] lines = source.Split('\n');
        bool[] used = new bool[16];
        var declarations = new List<(int Line, int Slot, string Name, string Token, string Prefix, string Suffix)>();

        for (int i = 0; i < lines.Length; i++)
        {
            Match m = s_samplerDecl.Match(lines[i]);
            if (!m.Success) continue;
            string token = m.Groups[3].Value;
            int slot = ResolveSamplerSlot(token, macroSlots);
            if (slot < 0) continue;

            declarations.Add((i, slot, m.Groups[2].Value, token, m.Groups[1].Value, m.Groups[4].Value));
            if (slot < 16) used[slot] = true;
        }

        int freeSlot = -1;
        for (int s = 0; s < 16; s++)
            if (!used[s]) { freeSlot = s; break; }
        if (freeSlot < 0) freeSlot = 15;

        string? canonicalName = null;
        var remappedMacros = new HashSet<string>(StringComparer.Ordinal);
        for (int k = 0; k < declarations.Count; k++)
        {
            var (lineIdx, slot, name, token, prefix, suffix) = declarations[k];
            if (slot < 16)
            {
                if (slot == freeSlot) canonicalName = name;
                continue;
            }

            if (canonicalName == null)
            {
                string oldLine = lines[lineIdx];
                lines[lineIdx] = prefix + "s" + freeSlot + suffix + oldLine.Substring(s_samplerDecl.Match(oldLine).Length);
                canonicalName = name;
            }
            else
            {
                // All 16 hardware slots are taken: alias the extra sampler variable to the
                // canonical declaration instead of emitting a duplicate register binding.
                lines[lineIdx] = "#define " + name + " " + canonicalName;
            }
            if (!token.StartsWith("s", StringComparison.Ordinal))
                remappedMacros.Add(token);
        }

        if (remappedMacros.Count == 0)
            return string.Join('\n', lines);

        var preamble = new StringBuilder();
        foreach (string macro in remappedMacros)
            preamble.Append("#define ").Append(macro).Append(" s").Append(freeSlot).Append('\n');
        return preamble.ToString() + string.Join('\n', lines);
    }

    private static int ResolveSamplerSlot(string token, Dictionary<string, int> macroSlots)
    {
        if (token.Length > 1 && token[0] == 's' && int.TryParse(token.AsSpan(1), out int slot))
            return slot;
        return macroSlots.TryGetValue(token, out slot) ? slot : -1;
    }

    /// <summary>
    /// Inlines <c>#include "..."</c> directives from the embedded Assets/Defaults library.
    /// The FXC preprocessor then handles macros and conditional compilation on the expanded
    /// unit, so no COM ID3DInclude vtable is needed.
    /// </summary>
    private static string ExpandIncludes(string source)
    {
        lock (s_includeLock)
            s_includeCache ??= LoadEmbeddedIncludes();

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return ExpandIncludes(source, visited, 0);
    }

    private static string ExpandIncludes(string source, HashSet<string> visited, int depth)
    {
        if (depth > 16)
            throw new InvalidOperationException("HLSL include nesting exceeded 16 levels (possible cycle).");

        string[] lines = source.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder(source.Length + 1024);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.TrimStart();
            if (trimmed.StartsWith("#include", StringComparison.Ordinal))
            {
                int q1 = trimmed.IndexOf('"');
                int q2 = q1 >= 0 ? trimmed.IndexOf('"', q1 + 1) : -1;
                if (q1 >= 0 && q2 > q1)
                {
                    string includeName = trimmed.Substring(q1 + 1, q2 - q1 - 1).Replace('\\', '/');
                    if (!TryResolveInclude(includeName, out string? included))
                        throw new FileNotFoundException($"HLSL include '{includeName}' was not found in Assets/Defaults.");

                    if (visited.Add(includeName))
                        sb.AppendLine(ExpandIncludes(included!, visited, depth + 1));
                    continue;
                }
            }
            sb.AppendLine(line);
        }
        return sb.ToString();
    }

    private static bool TryResolveInclude(string name, out string? content)
    {
        content = null;
        var cache = s_includeCache!;
        // XEngineCG.hlsl is included as "XEngineCG" (no extension); ShaderLibrary headers
        // use relative subpaths such as "ShaderLibrary/ShaderConfig".
        return cache.TryGetValue(name, out content) || cache.TryGetValue(name + ".hlsl", out content);
    }

    private static Dictionary<string, string> LoadEmbeddedIncludes()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Assembly assembly = typeof(FxcShaderCompiler).Assembly;
        string[] names = assembly.GetManifestResourceNames();
        const string marker = ".Assets.Defaults.";

        for (int i = 0; i < names.Length; i++)
        {
            string name = names[i];
            int idx = name.IndexOf(marker, StringComparison.Ordinal);
            if (idx < 0 || !name.EndsWith(".hlsl", StringComparison.OrdinalIgnoreCase))
                continue;

            string relative = name.Substring(idx + marker.Length);
            using Stream? stream = assembly.GetManifestResourceStream(name);
            if (stream == null) continue;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            string text = reader.ReadToEnd();
            map[relative] = text;

            // Alias without extension so #include "XEngineCG" resolves to XEngineCG.hlsl.
            string noExt = relative.Substring(0, relative.Length - ".hlsl".Length);
            map[noExt] = text;
        }
        return map;
    }
}
