using System;
using System.Runtime.InteropServices;

namespace BiliDesk.Services.Playback;

/// <summary>
/// libmpv 软件渲染（<c>MPV_RENDER_API_TYPE_SW</c>）的最小封装（卡片悬停预览用）。
///
/// 生命周期与线程约定（见 mpv render.h）：
///   · <c>mpv_render_context_create</c> 必须在 <c>mpv_initialize</c> 之后、加载文件之前创建；
///   · 渲染上下文必须先于 mpv core 释放（<see cref="Dispose"/> 先于引擎 Dispose）；
///   · 更新回调运行在 mpv 线程，不能在里面调 <c>mpv_render_*</c>，只通知调用方排到 UI 线程；
///   · <see cref="HasFrame"/>/<see cref="Render"/> 由同一 UI 线程串行调用（预览会话的
///     <c>_disposed</c> 闸门保证 Dispose 后不会再进入）。
/// </summary>
internal sealed class MpvRenderContext : IDisposable
{
    private const string Lib = "libmpv-2.dll";
    private const CallingConvention Cc = CallingConvention.Cdecl;

    private const int ParamApiType = 1;
    private const int ParamSwSize = 17;
    private const int ParamSwFormat = 18;
    private const int ParamSwStride = 19;
    private const int ParamSwPointer = 20;
    private const ulong UpdateFrame = 1UL << 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct RenderParam
    {
        public int Type;
        public IntPtr Data;
    }

    [UnmanagedFunctionPointer(Cc)]
    private delegate void UpdateFn(IntPtr cbCtx);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern int mpv_render_context_create(out IntPtr res, IntPtr mpv, IntPtr @params);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern void mpv_render_context_set_update_callback(IntPtr ctx, IntPtr callback, IntPtr cbCtx);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern ulong mpv_render_context_update(IntPtr ctx);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern int mpv_render_context_render(IntPtr ctx, IntPtr @params);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern void mpv_render_context_report_swap(IntPtr ctx);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern void mpv_render_context_free(IntPtr ctx);

    private readonly UpdateFn _updateDelegate;
    private readonly Action _onUpdate;

    private IntPtr _ctx;
    private IntPtr _renderParams;
    private IntPtr _sizePtr;
    private IntPtr _stridePtr;
    private IntPtr _formatString;
    private IntPtr _apiString;
    private int _disposed;

    public MpvRenderContext(IntPtr mpvHandle, Action onUpdate)
    {
        if (mpvHandle == IntPtr.Zero) throw new ArgumentException("mpv 句柄为空", nameof(mpvHandle));
        _onUpdate = onUpdate ?? throw new ArgumentNullException(nameof(onUpdate));
        _updateDelegate = OnUpdateCallback;

        var paramSize = Marshal.SizeOf<RenderParam>();
        _apiString = Marshal.StringToCoTaskMemUTF8("sw");
        var createParams = Marshal.AllocHGlobal(paramSize * 2);
        try
        {
            Marshal.StructureToPtr(new RenderParam { Type = ParamApiType, Data = _apiString }, createParams, false);
            Marshal.StructureToPtr(new RenderParam { Type = 0, Data = IntPtr.Zero }, createParams + paramSize, false);
            var rc = mpv_render_context_create(out var ctx, mpvHandle, createParams);
            if (rc < 0)
                throw new InvalidOperationException($"mpv_render_context_create(sw) 失败：rc={rc}");
            _ctx = ctx;

            _formatString = Marshal.StringToCoTaskMemUTF8("bgr0");
            _sizePtr = Marshal.AllocHGlobal(8);
            _stridePtr = Marshal.AllocHGlobal(8);
            _renderParams = Marshal.AllocHGlobal(paramSize * 5);
            WriteParam(0, ParamSwSize, _sizePtr);
            WriteParam(1, ParamSwFormat, _formatString);
            WriteParam(2, ParamSwStride, _stridePtr);
            WriteParam(3, ParamSwPointer, IntPtr.Zero);   // 每次 Render 直接写像素指针（data 即 void*，不是指针的指针）
            WriteParam(4, 0, IntPtr.Zero);

            mpv_render_context_set_update_callback(_ctx, Marshal.GetFunctionPointerForDelegate(_updateDelegate), IntPtr.Zero);
        }
        catch
        {
            Dispose();
            throw;
        }
        finally
        {
            Marshal.FreeHGlobal(createParams);
            FreeString(ref _apiString);
        }
    }

    private void WriteParam(int index, int type, IntPtr data)
    {
        var p = _renderParams + Marshal.SizeOf<RenderParam>() * index;
        Marshal.StructureToPtr(new RenderParam { Type = type, Data = data }, p, false);
    }

    private void OnUpdateCallback(IntPtr cbCtx)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _onUpdate(); } catch { /* 只能通知，不能把异常抛回 mpv 线程 */ }
    }

    /// <summary>询问 mpv 是否有新帧可渲染（<c>mpv_render_context_update</c> 的 FRAME 位）。</summary>
    public bool HasFrame()
    {
        var ctx = _ctx;
        if (Volatile.Read(ref _disposed) != 0 || ctx == IntPtr.Zero) return false;
        try { return (mpv_render_context_update(ctx) & UpdateFrame) != 0; }
        catch { return false; }
    }

    /// <summary>
    /// 把当前画面软件渲染到 <paramref name="buffer"/>（<see cref="PixelFormats.Bgr32"/> 等价的 BGR0）：
    /// stride 必须为 4 的倍数（调用方按 64 字节对齐）；返回 mpv 错误码（≥0 成功）。
    /// </summary>
    public int Render(IntPtr buffer, int width, int height, int stride)
    {
        var ctx = _ctx;
        if (Volatile.Read(ref _disposed) != 0 || ctx == IntPtr.Zero || buffer == IntPtr.Zero) return -1;
        try
        {
            Marshal.WriteInt32(_sizePtr, 0, width);
            Marshal.WriteInt32(_sizePtr, 4, height);
            Marshal.WriteInt64(_stridePtr, 0, stride);
            // SW_POINTER 的 param.data 就是像素首地址（render.h: Type: void*）；
            // 不能传"存放指针的变量地址" —— 那会让 mpv 往 8 字节变量里写整帧 → 堆破坏崩溃。
            WriteParam(3, ParamSwPointer, buffer);
            var rc = mpv_render_context_render(ctx, _renderParams);
            if (rc >= 0) mpv_render_context_report_swap(ctx);
            return rc;
        }
        catch { return -1; }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        var ctx = _ctx;
        _ctx = IntPtr.Zero;
        if (ctx != IntPtr.Zero)
        {
            try { mpv_render_context_set_update_callback(ctx, IntPtr.Zero, IntPtr.Zero); } catch { }
            try { mpv_render_context_free(ctx); } catch { }
        }
        FreeHGlobal(ref _renderParams);
        FreeHGlobal(ref _sizePtr);
        FreeHGlobal(ref _stridePtr);
        FreeString(ref _formatString);
        FreeString(ref _apiString);
        GC.SuppressFinalize(this);
    }

    private static void FreeHGlobal(ref IntPtr p)
    {
        var v = p;
        p = IntPtr.Zero;
        if (v != IntPtr.Zero) { try { Marshal.FreeHGlobal(v); } catch { } }
    }

    private static void FreeString(ref IntPtr p)
    {
        var v = p;
        p = IntPtr.Zero;
        if (v != IntPtr.Zero) { try { Marshal.FreeCoTaskMem(v); } catch { } }
    }
}
