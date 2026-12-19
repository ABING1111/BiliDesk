using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace BiliDesk.Services.Playback;

/// <summary>mpv 属性格式（client.h: enum mpv_format）。</summary>
public enum MpvFormat
{
    None = 0,
    String = 1,
    OsdString = 2,
    Flag = 3,
    Int64 = 4,
    Double = 5,
    Node = 6,
    NodeArray = 7,
    NodeMap = 8,
    ByteArray = 9,
}

internal enum MpvEventId
{
    None = 0,
    Shutdown = 1,
    LogMessage = 2,
    GetPropertyReply = 3,
    SetPropertyReply = 4,
    CommandReply = 5,
    StartFile = 6,
    EndFile = 7,
    FileLoaded = 8,
    Idle = 11,
    Tick = 14,
    ClientMessage = 16,
    VideoReconfig = 17,
    AudioReconfig = 18,
    Seek = 20,
    PlaybackRestart = 21,
    PropertyChange = 22,
    QueueOverflow = 24,
    Hook = 25,
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEvent
{
    public int EventId;
    public int Error;
    public ulong ReplyUserdata;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventProperty
{
    public IntPtr Name;
    public MpvFormat Format;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventEndFile
{
    public int Reason;
    public int Error;
    public long PlaylistEntryId;
    public long PlaylistInsertId;
    public int PlaylistInsertNumEntries;
}

[StructLayout(LayoutKind.Sequential)]
internal struct MpvEventLogMessage
{
    public IntPtr Prefix;
    public IntPtr Level;
    public IntPtr Text;
    public int LogLevel;
}

/// <summary>
/// libmpv-2.dll 的最小 P/Invoke 面（对应 client.h MPV_CLIENT_API_VERSION 2.7，mpv v0.42 构建）。
///
/// ★ 只保留引擎真正要用的导出：生命周期 / 选项与属性 / 命令 / 事件与日志 / 属性观察。
///   （逐文件选项不走 command_node：mpv 0.42 的 loadfile 第 4 参在实测里没生效；
///     改用初始化后设 options/audio-files、options/start 两个属性再 loadfile，见 MpvPlayerEngine.Load。）
///   任何扩展（render API 等）加到对应类里，不要在这里堆无关导出。
/// ★ 所有字符串参数按 UTF-8 传递；返回的 char* 由 mpv 分配，必须 mpv_free。
/// </summary>
internal static class MpvNative
{
    private const string Lib = "libmpv-2.dll";
    private const CallingConvention Cc = CallingConvention.Cdecl;

    [DllImport(Lib, CallingConvention = Cc)]
    public static extern IntPtr mpv_create();

    [DllImport(Lib, CallingConvention = Cc)]
    public static extern int mpv_initialize(IntPtr ctx);

    [DllImport(Lib, CallingConvention = Cc)]
    public static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern int mpv_set_option_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    public static int SetOptionString(IntPtr ctx, string name, string data) => mpv_set_option_string(ctx, name, data);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern int mpv_set_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    public static int SetPropertyString(IntPtr ctx, string name, string data) => mpv_set_property_string(ctx, name, data);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern IntPtr mpv_get_property_string(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);

    public static string? GetPropertyString(IntPtr ctx, string name)
    {
        var p = mpv_get_property_string(ctx, name);
        if (p == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUTF8(p); }
        finally { mpv_free(p); }
    }

    [DllImport(Lib, CallingConvention = Cc, EntryPoint = "mpv_get_property")]
    public static extern int GetPropertyDouble(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, MpvFormat format, out double data);

    [DllImport(Lib, CallingConvention = Cc, EntryPoint = "mpv_get_property")]
    public static extern int GetPropertyInt64(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, MpvFormat format, out long data);

    [DllImport(Lib, CallingConvention = Cc, EntryPoint = "mpv_get_property")]
    public static extern int GetPropertyFlag(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, MpvFormat format, out int data);

    [DllImport(Lib, CallingConvention = Cc)]
    public static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, MpvFormat format);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern int mpv_request_log_messages(IntPtr ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string minLevel);

    public static int RequestLogMessages(IntPtr ctx, string minLevel) => mpv_request_log_messages(ctx, minLevel);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern IntPtr mpv_error_string(int error);

    public static string ErrorString(int error) => Marshal.PtrToStringUTF8(mpv_error_string(error)) ?? ("error " + error);

    [DllImport(Lib, CallingConvention = Cc)]
    public static extern void mpv_free(IntPtr data);

    [DllImport(Lib, CallingConvention = Cc)]
    private static extern int mpv_command(IntPtr ctx, IntPtr args);

    public static int Command(IntPtr ctx, params string[] args)
    {
        var ptrs = new IntPtr[args.Length + 1];
        try
        {
            for (var i = 0; i < args.Length; i++) ptrs[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            var arr = Marshal.AllocHGlobal(IntPtr.Size * (args.Length + 1));
            try
            {
                for (var i = 0; i < args.Length; i++) Marshal.WriteIntPtr(arr, i * IntPtr.Size, ptrs[i]);
                Marshal.WriteIntPtr(arr, args.Length * IntPtr.Size, IntPtr.Zero);
                return mpv_command(ctx, arr);
            }
            finally { Marshal.FreeHGlobal(arr); }
        }
        finally
        {
            foreach (var p in ptrs) if (p != IntPtr.Zero) Marshal.FreeCoTaskMem(p);
        }
    }

    [DllImport(Lib, CallingConvention = Cc)]
    public static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(Lib, CallingConvention = Cc)]
    public static extern ulong mpv_client_api_version();
}
