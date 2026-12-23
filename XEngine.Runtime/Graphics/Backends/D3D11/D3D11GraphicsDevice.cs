// This file is part of the XEngine Game Engine
// Licensed under the MIT License. See the LICENSE file in the project root for details.

using System;

using XEngine.Runtime.RHI;

using Vortice.Win32;
using Vortice.Win32.Graphics;
using static Vortice.Win32.Apis;
using static Vortice.Win32.Graphics.D3D;
using static Vortice.Win32.Graphics.D3D11;
using static Vortice.Win32.Graphics.DXGI;
using static Vortice.Win32.Graphics.DXGICommon;

namespace XEngine.Runtime.Backends.D3D11;

/// <summary>
/// Direct3D 11 <see cref="IGraphicsDevice"/> using Vortice.Win32 (LibraryImport + unsafe COM
/// vtables, no C shim, AOT-compatible). Explicitly selected with <c>--graphics=d3d11</c>;
/// never chosen by Auto.
/// </summary>
public sealed unsafe class D3D11GraphicsDevice : IGraphicsDevice
{
    private readonly GraphicsDeviceOptions _options;
    private IWindowSurface? _surface;
    private bool _initialized;
    private bool _shutdown;
    private ulong _fenceValue;

    private ComPtr<ID3D11Device> _device;
    private ComPtr<ID3D11DeviceContext> _context;
    private ComPtr<IDXGISwapChain> _swapChain;
    private ComPtr<ID3D11Texture2D> _backBuffer;
    private ComPtr<ID3D11RenderTargetView> _backBufferRtv;

    private D3D11CommandExecutor? _executor;
    private GraphicsDeviceCapabilities _capabilities = new() { BackendName = "Direct3D 11" };

    public D3D11GraphicsDevice(GraphicsDeviceOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public GraphicsBackend Backend => GraphicsBackend.Direct3D11;
    public GraphicsDeviceCapabilities Capabilities => _capabilities;
    public bool IsInitialized => _initialized;
    public bool IsDeviceLost => false;

    public void Initialize(IWindowSurface? surface)
    {
        if (_shutdown)
            throw new ObjectDisposedException(nameof(D3D11GraphicsDevice));
        if (_initialized)
            return;

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Direct3D 11 is only available on Windows.");

        _surface = surface;
        var (width, height) = surface?.FramebufferSize ?? (1, 1);
        if (width <= 0) width = 1;
        if (height <= 0) height = 1;

        D3D_FEATURE_LEVEL[] levels =
        [
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_1,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_0,
        ];

        D3D11_CREATE_DEVICE_FLAG flags = (D3D11_CREATE_DEVICE_FLAG)0;
        if (_options.EnableValidation)
            flags |= D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_DEBUG;

        var desc = new DXGI_SWAP_CHAIN_DESC
        {
            BufferDesc = new DXGI_MODE_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                RefreshRate = new DXGI_RATIONAL { Numerator = 60, Denominator = 1 },
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            },
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            OutputWindow = surface?.NativeHandle ?? 0,
            Windowed = true,
            SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_DISCARD,
            Flags = 0,
        };

        D3D_FEATURE_LEVEL selectedLevel;
        HRESULT hr;
        fixed (D3D_FEATURE_LEVEL* pLevels = levels)
        {
            hr = surface == null
                ? D3D11CreateDevice(
                    null,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    flags,
                    pLevels,
                    (uint)levels.Length,
                    D3D11_SDK_VERSION,
                    _device.GetAddressOf(),
                    &selectedLevel,
                    _context.GetAddressOf())
                : D3D11CreateDeviceAndSwapChain(
                    null,
                    D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
                    IntPtr.Zero,
                    flags,
                    pLevels,
                    (uint)levels.Length,
                    D3D11_SDK_VERSION,
                    &desc,
                    _swapChain.GetAddressOf(),
                    _device.GetAddressOf(),
                    &selectedLevel,
                    _context.GetAddressOf());

            hr.ThrowIfFailed();
        }

        if (_swapChain.Get() != null)
        {
            hr = _swapChain.Get()->GetBuffer(0, __uuidof<ID3D11Texture2D>(), (void**)_backBuffer.GetAddressOf());
            hr.ThrowIfFailed();
            hr = _device.Get()->CreateRenderTargetView(
                (ID3D11Resource*)_backBuffer.Get(), null, _backBufferRtv.GetAddressOf());
            hr.ThrowIfFailed();
        }

        int maxDimension = 8192; // D3D11 guaranteed minimum for 10_0/11_0 feature level.
        _capabilities = new GraphicsDeviceCapabilities
        {
            BackendName = selectedLevel switch
            {
                D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0 => "Direct3D 11.0",
                D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_10_1 => "Direct3D 10.1",
                _ => "Direct3D 10.0",
            },
            MaxTextureSize = maxDimension,
            MaxCubeMapTextureSize = maxDimension,
            SupportedColorSampleCounts = 1 | 2 | 4,
            SupportedDepthSampleCounts = 1 | 2 | 4,
            SupportsWireframeRasterization = true,
            SupportsCompute = selectedLevel >= D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0,
            MaxFramesInFlight = 2,
        };

        _executor = new D3D11CommandExecutor(_device, _context, _backBufferRtv);
        _initialized = true;
    }

    public void Shutdown()
    {
        if (_shutdown)
            return;
        _shutdown = true;
        _executor?.Dispose();
        _executor = null;
        _backBufferRtv.Dispose();
        _backBuffer.Dispose();
        _swapChain.Dispose();
        _context.Dispose();
        _device.Dispose();
        _initialized = false;
    }

    public void BeginFrame()
    {
        // D3D11 immediate context executes inline; no frame acquire needed.
    }

    public void EndFrame()
    {
        if (_swapChain.Get() != null)
        {
            uint sync = _options.VSync ? 1u : 0u;
            _swapChain.Get()->Present(sync, (DXGI_PRESENT)0).ThrowIfFailed();
        }
        _fenceValue++;
    }

    public void Resize(int width, int height)
    {
        if (_swapChain.Get() == null || width <= 0 || height <= 0)
            return;

        _backBufferRtv.Dispose();
        _backBuffer.Dispose();

        var desc = new DXGI_SWAP_CHAIN_DESC
        {
            BufferDesc = new DXGI_MODE_DESC
            {
                Width = (uint)width,
                Height = (uint)height,
                Format = DXGI_FORMAT.DXGI_FORMAT_R8G8B8A8_UNORM,
            },
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            BufferUsage = DXGI_USAGE.DXGI_USAGE_RENDER_TARGET_OUTPUT,
            BufferCount = 2,
            OutputWindow = _surface?.NativeHandle ?? 0,
            Windowed = true,
            SwapEffect = DXGI_SWAP_EFFECT.DXGI_SWAP_EFFECT_DISCARD,
        };

        _swapChain.Get()->ResizeTarget(&desc.BufferDesc).ThrowIfFailed();
        _swapChain.Get()->ResizeBuffers(desc.BufferCount, (uint)width, (uint)height, desc.BufferDesc.Format, desc.Flags).ThrowIfFailed();

        _swapChain.Get()->GetBuffer(0, __uuidof<ID3D11Texture2D>(), (void**)_backBuffer.GetAddressOf()).ThrowIfFailed();
        _device.Get()->CreateRenderTargetView((ID3D11Resource*)_backBuffer.Get(), null, _backBufferRtv.GetAddressOf()).ThrowIfFailed();
        _executor?.RefreshBackBuffer(_backBufferRtv);
    }

    public void Execute(CommandBuffer commandBuffer, bool wait)
    {
        if (_executor == null)
            throw new InvalidOperationException("D3D11 device is not initialized.");
        _executor.Execute(commandBuffer);
        if (wait)
            WaitIdle();
    }

    public void WaitIdle() => _fenceValue++;
    public ulong GetFenceValue() => _fenceValue;
    public void WaitFence(ulong fenceValue) { }

    public bool SupportsOcclusionQueries => true;

    public bool TryGetOcclusionQueryResult(ulong queryId, out bool passed)
    {
        if (_executor != null)
            return _executor.TryGetOcclusionQueryResult(queryId, out passed);
        passed = false;
        return false;
    }

    /// <summary>Diagnostic summary of redundant state-binding elimination and cbuffer uploads.</summary>
    internal string GetDrawCacheStats() => _executor?.FormatStats() ?? "(no executor)";

    internal ComPtr<ID3D11RenderTargetView> BackBufferRtv => _backBufferRtv;
    internal ComPtr<ID3D11Device> Device => _device;
    internal ComPtr<ID3D11DeviceContext> Context => _context;

    /// <summary>
    /// Drains the D3D11 debug layer's stored validation messages (only populated when the
    /// device was created with <see cref="GraphicsDeviceOptions.EnableValidation"/>).
    /// Used by diagnostics and render tests to assert clean API usage.
    /// </summary>
    internal string DrainDebugMessages()
    {
        using ComPtr<ID3D11InfoQueue> queue = default;
        if (_device.Get()->QueryInterface(__uuidof<ID3D11InfoQueue>(), (void**)queue.GetAddressOf()).Failure)
            return string.Empty;

        ulong count = queue.Get()->GetNumStoredMessages();
        if (count == 0)
            return string.Empty;

        var sb = new System.Text.StringBuilder();
        byte[] buffer = new byte[4096];
        for (ulong i = 0; i < count; i++)
        {
            nuint length = 0;
            queue.Get()->GetMessage(i, null, &length);
            if (length == 0) continue;
            if (length > (nuint)buffer.Length)
                Array.Resize(ref buffer, checked((int)length));
            fixed (byte* pCurrent = buffer)
            {
                D3D11_MESSAGE* message = (D3D11_MESSAGE*)pCurrent;
                if (queue.Get()->GetMessage(i, message, &length).Failure) continue;
                string text = System.Runtime.InteropServices.Marshal.PtrToStringUTF8((nint)message->pDescription,
                    (int)message->DescriptionByteLength) ?? string.Empty;
                sb.Append('[').Append(message->Severity).Append("] ").Append(message->ID).Append(": ").AppendLine(text.Trim());
            }
        }
        queue.Get()->ClearStoredMessages();
        return sb.ToString();
    }

    public void Dispose() => Shutdown();
}
