// SPDX-License-Identifier: GPL-3.0-only
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using RdpSync.Linux.Core.Platform;
using RdpSync.Linux.Core.Security;

namespace RdpSync.Linux.Core.Rdp;

public enum FreeRdpNativeState
{
    Connecting = 1,
    Connected = 2,
    Disconnected = 3,
    Error = 4,
}

public sealed record RdpCertificateChallenge(
    string BindingKey,
    string Host,
    int Port,
    string PresentedSha256,
    string? ExistingPinnedSha256,
    string Subject,
    string Issuer,
    bool IsChanged)
{
    public static string FormatColonFingerprint(string hex64)
    {
        if (string.IsNullOrWhiteSpace(hex64) || hex64.Length != 64)
            return hex64 ?? string.Empty;
        var sb = new StringBuilder(95);
        for (int i = 0; i < 64; i += 2)
        {
            if (i > 0) sb.Append(':');
            sb.Append(char.ToUpperInvariant(hex64[i]));
            sb.Append(char.ToUpperInvariant(hex64[i + 1]));
        }
        return sb.ToString();
    }
}

/// <summary>
/// Owner-only (0600) TOFU &amp; changed-certificate MITM blocking store for RDP TLS endpoints.
/// </summary>
public sealed class RdpCertificatePins
{
    private static readonly object Gate = new();
    private readonly string _pinsDir;

    public RdpCertificatePins(string pinsDir)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pinsDir);
        _pinsDir = Path.GetFullPath(pinsDir);
        RdpSyncPaths.CreatePrivateDirectory(_pinsDir);
    }

    public static string ComputeBindingKey(string profileId, string host, int port, string serverName = "")
    {
        var raw = $"{profileId}\0{(host ?? string.Empty).Trim().ToLowerInvariant()}:{port}\0{(serverName ?? string.Empty).Trim().ToLowerInvariant()}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string NormalizeSha256Hex(string fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint))
            throw new InvalidDataException("空的 RDP TLS 证书指纹。");
        var cleaned = fingerprint.Trim()
            .Replace("SHA256:", "", StringComparison.OrdinalIgnoreCase)
            .Replace("SHA-256:", "", StringComparison.OrdinalIgnoreCase)
            .Replace(":", "", StringComparison.Ordinal)
            .Replace(" ", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        if (cleaned.Length != 64 || Convert.FromHexString(cleaned).Length != 32)
            throw new InvalidDataException("无效的 RDP TLS SHA-256 证书指纹。");
        return cleaned;
    }

    private string GetPinPath(string bindingKey) => Path.Combine(_pinsDir, bindingKey + ".sha256");

    public string? ReadPinnedFingerprint(string bindingKey)
    {
        lock (Gate)
        {
            var path = GetPinPath(bindingKey);
            if (!File.Exists(path)) return null;
            return NormalizeSha256Hex(File.ReadAllText(path, Encoding.UTF8));
        }
    }

    /// <summary>
    /// Returns <c>null</c> if already pinned and exact SHA-256 matches; otherwise returns a challenge
    /// describing either first-time TOFU (<c>IsChanged == false</c>) or MITM cert change (<c>IsChanged == true</c>).
    /// </summary>
    public RdpCertificateChallenge? Evaluate(
        string bindingKey,
        string host,
        int port,
        string presentedSha256,
        string subject,
        string issuer,
        bool nativeFlaggedChanged = false)
    {
        var normalized = NormalizeSha256Hex(presentedSha256);
        lock (Gate)
        {
            var existing = ReadPinnedFingerprint(bindingKey);
            if (existing != null && CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(existing),
                    Encoding.ASCII.GetBytes(normalized)))
            {
                return null;
            }

            bool isChanged = existing != null || nativeFlaggedChanged;
            return new RdpCertificateChallenge(
                bindingKey,
                host,
                port,
                normalized,
                existing,
                subject ?? string.Empty,
                issuer ?? string.Empty,
                isChanged);
        }
    }

    public void SaveApprovedPin(string bindingKey, string sha256Hex)
    {
        var normalized = NormalizeSha256Hex(sha256Hex);
        lock (Gate)
        {
            RdpSyncPaths.CreatePrivateDirectory(_pinsDir);
            var target = GetPinPath(bindingKey);
            var tmp = Path.Combine(_pinsDir, $".{bindingKey}.{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(tmp, normalized + "\n", new UTF8Encoding(false, true));
                LinuxSecretProtector.EnforceOwnerOnlyFileMode(tmp);
                File.Move(tmp, target, overwrite: true);
                LinuxSecretProtector.EnforceOwnerOnlyFileMode(target);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }
    }
}

public static class FreeRdpMouseFlags
{
    public const ushort Move = 0x0800;
    public const ushort Down = 0x8000;
    public const ushort Button1 = 0x1000; // Left
    public const ushort Button2 = 0x2000; // Right
    public const ushort Button3 = 0x4000; // Middle
    public const ushort Wheel = 0x0200;
    public const ushort HWheel = 0x0400;
    public const ushort WheelNegative = 0x0100;
    public const ushort WheelRotationMask = 0x00FF;

    public const ushort XButtonDown = 0x0080;
    public const ushort XButton1 = 0x0001;
    public const ushort XButton2 = 0x0002;
}

internal static class FreeRdpNativeInterop
{
    public const string LibraryName = "rdpsync_freerdp";
    private static int _resolverInstalled;

#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void EnsureResolver()
    {
        if (Interlocked.Exchange(ref _resolverInstalled, 1) != 0)
            return;
        NativeLibrary.SetDllImportResolver(typeof(FreeRdpNativeInterop).Assembly, ResolveLibrary);
    }

    private static IntPtr ResolveLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return IntPtr.Zero;

        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "librdpsync_freerdp.so"),
            Path.Combine(baseDir, "runtimes", "linux-x64", "native", "librdpsync_freerdp.so"),
            "/usr/lib/rdpsync/librdpsync_freerdp.so",
            "/usr/local/lib/rdpsync/librdpsync_freerdp.so",
        };

        var probe = new DirectoryInfo(baseDir);
        for (int depth = 0; depth < 6 && probe != null; depth++, probe = probe.Parent)
        {
            candidates.Add(Path.Combine(probe.FullName, "RdpSync.Linux.Native", "build", "librdpsync_freerdp.so"));
            candidates.Add(Path.Combine(probe.FullName, "linux", "RdpSync.Linux.Native", "build", "librdpsync_freerdp.so"));
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out var handle))
                return handle;
        }

        return NativeLibrary.TryLoad("librdpsync_freerdp.so", assembly, searchPath, out var fallback)
            ? fallback
            : IntPtr.Zero;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int VerifyCertCallback(
        IntPtr userData,
        IntPtr hostUtf8,
        int port,
        IntPtr sha256HexUtf8,
        IntPtr subjectUtf8,
        IntPtr issuerUtf8,
        int isChanged);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void FrameCallback(
        IntPtr userData,
        IntPtr bgraBuffer,
        int width,
        int height,
        int stride,
        int dirtyX,
        int dirtyY,
        int dirtyW,
        int dirtyH);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ResizeCallback(IntPtr userData, int width, int height);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ClipboardTextCallback(IntPtr userData, IntPtr utf8Text);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void StateCallback(IntPtr userData, int state, IntPtr secModeUtf8, IntPtr messageUtf8);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeConnectConfig
    {
        public IntPtr Host;
        public int Port;
        public IntPtr Username;
        public IntPtr Password;
        public IntPtr Domain;
        public IntPtr ServerName;
        public int Width;
        public int Height;
        public int ColorDepth;
        public int AutoResize;
        public int EnableClipboard;
        public int AudioMode;
        public int EnableAudioCapture;
        public int EnableSharedDir;
        public IntPtr SharedDirPath;
        public IntPtr ConfigDir;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeCallbacks
    {
        public IntPtr UserData;
        public IntPtr OnVerifyCertificate;
        public IntPtr OnFrame;
        public IntPtr OnDesktopResize;
        public IntPtr OnRemoteClipboardText;
        public IntPtr OnStateChanged;
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr rdpsync_rdp_version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_self_check(byte[] errBuf, int errBufLen);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr rdpsync_rdp_create(ref NativeConnectConfig cfg, ref NativeCallbacks cbs);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_start(IntPtr session);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_send_mouse(IntPtr session, ushort flags, int x, int y, int extended);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_send_key_scancode(IntPtr session, ushort scancode, int pressed, int extended);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_send_unicode(IntPtr session, ushort utf16Code, int pressed);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_send_ctrl_alt_del(IntPtr session);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_request_resize(IntPtr session, int width, int height);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_set_clipboard_text(IntPtr session, IntPtr utf8Text);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int rdpsync_rdp_get_stats(
        IntPtr session,
        out long outFrames,
        out long outCadCount,
        out int outDispReady,
        out int outRdpdrMounted);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void rdpsync_rdp_stop(IntPtr session);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void rdpsync_rdp_destroy(IntPtr session);
}

public sealed record FreeRdpSessionOptions
{
    public required string ProfileId { get; init; }
    public required string Host { get; init; }
    public int Port { get; init; } = 3389;
    public string Username { get; init; } = string.Empty;
    public string Password { get; init; } = string.Empty;
    public string Domain { get; init; } = string.Empty;
    public string ServerName { get; init; } = string.Empty;
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public int ColorDepth { get; init; } = 32;
    public bool AutoResize { get; init; } = true;
    public bool EnableClipboard { get; init; } = true;
    public RdpAudioMode AudioMode { get; init; } = RdpAudioMode.PlayOnLocal;
    public bool EnableAudioCapture { get; init; } = false;
    public bool EnableSharedDirectory { get; init; } = false;
    public string SharedDirectoryPath { get; init; } = string.Empty;
    public required string FreeRdpConfigDir { get; init; }
}

public sealed class FreeRdpManagedSession : IDisposable
{
    private readonly FreeRdpSessionOptions _options;
    private readonly RdpCertificatePins _pins;
    private readonly string _bindingKey;
    private readonly object _lifecycleGate = new();

    private readonly FreeRdpNativeInterop.VerifyCertCallback _verifyDelegate;
    private readonly FreeRdpNativeInterop.FrameCallback _frameDelegate;
    private readonly FreeRdpNativeInterop.ResizeCallback _resizeDelegate;
    private readonly FreeRdpNativeInterop.ClipboardTextCallback _clipboardDelegate;
    private readonly FreeRdpNativeInterop.StateCallback _stateDelegate;

    private IntPtr _nativeSession;
    private bool _disposed;

    public delegate void FrameHandler(IntPtr bgraBuffer, int width, int height, int stride, int dirtyX, int dirtyY, int dirtyW, int dirtyH);

    public Func<RdpCertificateChallenge, bool>? CertificateChallengeHandler { get; set; }
    public event FrameHandler? FrameArrived;
    public event Action<int, int>? DesktopResized;
    public event Action<string>? RemoteClipboardTextReceived;
    public event Action<FreeRdpNativeState, string, string>? StateChanged;

    public static string GetFreeRdpVersion()
    {
        FreeRdpNativeInterop.EnsureResolver();
        var ptr = FreeRdpNativeInterop.rdpsync_rdp_version();
        return ptr == IntPtr.Zero ? string.Empty : (Marshal.PtrToStringUTF8(ptr) ?? string.Empty);
    }

    public static (bool Ok, string Error) RunRuntimeSelfCheck()
    {
        FreeRdpNativeInterop.EnsureResolver();
        var buf = new byte[512];
        var rc = FreeRdpNativeInterop.rdpsync_rdp_self_check(buf, buf.Length);
        int nul = Array.IndexOf(buf, (byte)0);
        var err = Encoding.UTF8.GetString(buf, 0, nul >= 0 ? nul : buf.Length).Trim();
        return (rc == 1, err);
    }

    public FreeRdpManagedSession(FreeRdpSessionOptions options, RdpCertificatePins pins)
    {
        FreeRdpNativeInterop.EnsureResolver();
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _pins = pins ?? throw new ArgumentNullException(nameof(pins));
        _bindingKey = RdpCertificatePins.ComputeBindingKey(options.ProfileId, options.Host, options.Port, options.ServerName);

        _verifyDelegate = OnNativeVerifyCertificate;
        _frameDelegate = OnNativeFrame;
        _resizeDelegate = OnNativeResize;
        _clipboardDelegate = OnNativeClipboard;
        _stateDelegate = OnNativeState;
    }

    public void Start()
    {
        lock (_lifecycleGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_nativeSession != IntPtr.Zero)
                throw new InvalidOperationException("FreeRDP session already started.");

            RdpSyncPaths.CreatePrivateDirectory(_options.FreeRdpConfigDir);

            // Enforce strict Windows-aligned security boundary: rdpdr is mounted ONLY when explicitly opted in AND path exists!
            bool allowShared = _options.EnableSharedDirectory
                && !string.IsNullOrWhiteSpace(_options.SharedDirectoryPath)
                && Directory.Exists(_options.SharedDirectoryPath);

            IntPtr pHost = Marshal.StringToCoTaskMemUTF8(_options.Host);
            IntPtr pUser = Marshal.StringToCoTaskMemUTF8(_options.Username ?? string.Empty);
            IntPtr pPass = Marshal.StringToCoTaskMemUTF8(_options.Password ?? string.Empty);
            IntPtr pDom = Marshal.StringToCoTaskMemUTF8(_options.Domain ?? string.Empty);
            IntPtr pSrv = Marshal.StringToCoTaskMemUTF8(_options.ServerName ?? string.Empty);
            IntPtr pShare = Marshal.StringToCoTaskMemUTF8(allowShared ? _options.SharedDirectoryPath : string.Empty);
            IntPtr pCfgDir = Marshal.StringToCoTaskMemUTF8(_options.FreeRdpConfigDir);

            try
            {
                var cfg = new FreeRdpNativeInterop.NativeConnectConfig
                {
                    Host = pHost,
                    Port = _options.Port,
                    Username = pUser,
                    Password = pPass,
                    Domain = pDom,
                    ServerName = pSrv,
                    Width = Math.Clamp(_options.Width, 320, 8192),
                    Height = Math.Clamp(_options.Height, 240, 8192),
                    ColorDepth = _options.ColorDepth is 16 or 24 or 32 ? _options.ColorDepth : 32,
                    AutoResize = _options.AutoResize ? 1 : 0,
                    EnableClipboard = _options.EnableClipboard ? 1 : 0,
                    AudioMode = (int)_options.AudioMode,
                    EnableAudioCapture = _options.EnableAudioCapture ? 1 : 0,
                    EnableSharedDir = allowShared ? 1 : 0,
                    SharedDirPath = pShare,
                    ConfigDir = pCfgDir,
                };

                var cbs = new FreeRdpNativeInterop.NativeCallbacks
                {
                    UserData = IntPtr.Zero,
                    OnVerifyCertificate = Marshal.GetFunctionPointerForDelegate(_verifyDelegate),
                    OnFrame = Marshal.GetFunctionPointerForDelegate(_frameDelegate),
                    OnDesktopResize = Marshal.GetFunctionPointerForDelegate(_resizeDelegate),
                    OnRemoteClipboardText = Marshal.GetFunctionPointerForDelegate(_clipboardDelegate),
                    OnStateChanged = Marshal.GetFunctionPointerForDelegate(_stateDelegate),
                };

                _nativeSession = FreeRdpNativeInterop.rdpsync_rdp_create(ref cfg, ref cbs);
                if (_nativeSession == IntPtr.Zero)
                    throw new InvalidOperationException("初始化原生 FreeRDP 3 会话上下文失败。");

                int rc = FreeRdpNativeInterop.rdpsync_rdp_start(_nativeSession);
                if (rc != 0)
                {
                    FreeRdpNativeInterop.rdpsync_rdp_destroy(_nativeSession);
                    _nativeSession = IntPtr.Zero;
                    throw new InvalidOperationException($"启动 FreeRDP 3 事件线程失败 (rc={rc})。");
                }
            }
            finally
            {
                ZeroAndFreeUtf8(pPass);
                ZeroAndFreeUtf8(pUser);
                ZeroAndFreeUtf8(pDom);
                Marshal.ZeroFreeCoTaskMemUTF8(pHost);
                Marshal.ZeroFreeCoTaskMemUTF8(pSrv);
                Marshal.ZeroFreeCoTaskMemUTF8(pShare);
                Marshal.ZeroFreeCoTaskMemUTF8(pCfgDir);
            }
        }
    }

    private static void ZeroAndFreeUtf8(IntPtr ptr)
    {
        if (ptr != IntPtr.Zero)
            Marshal.ZeroFreeCoTaskMemUTF8(ptr);
    }

    public bool SendMouse(ushort flags, int x, int y, bool extended = false)
    {
        var s = Volatile.Read(ref _nativeSession);
        return s != IntPtr.Zero && FreeRdpNativeInterop.rdpsync_rdp_send_mouse(s, flags, x, y, extended ? 1 : 0) == 0;
    }

    public bool SendKeyScancode(ushort scancode, bool pressed, int extendedBank = 0)
    {
        var s = Volatile.Read(ref _nativeSession);
        return s != IntPtr.Zero && FreeRdpNativeInterop.rdpsync_rdp_send_key_scancode(s, scancode, pressed ? 1 : 0, extendedBank) == 0;
    }

    public bool SendUnicode(ushort utf16Unit, bool pressed)
    {
        var s = Volatile.Read(ref _nativeSession);
        return s != IntPtr.Zero && FreeRdpNativeInterop.rdpsync_rdp_send_unicode(s, utf16Unit, pressed ? 1 : 0) == 0;
    }

    public bool SendCtrlAltDel()
    {
        var s = Volatile.Read(ref _nativeSession);
        return s != IntPtr.Zero && FreeRdpNativeInterop.rdpsync_rdp_send_ctrl_alt_del(s) == 0;
    }

    public bool RequestResize(int width, int height)
    {
        var s = Volatile.Read(ref _nativeSession);
        return s != IntPtr.Zero && FreeRdpNativeInterop.rdpsync_rdp_request_resize(s, width, height) == 0;
    }

    public bool SetLocalClipboardText(string text)
    {
        if (text == null) return false;
        var s = Volatile.Read(ref _nativeSession);
        if (s == IntPtr.Zero) return false;
        IntPtr p = Marshal.StringToCoTaskMemUTF8(text);
        try
        {
            return FreeRdpNativeInterop.rdpsync_rdp_set_clipboard_text(s, p) == 0;
        }
        finally
        {
            Marshal.ZeroFreeCoTaskMemUTF8(p);
        }
    }

    public (long Frames, long CtrlAltDelCount, bool DispReady, bool RdpdrMounted) GetStats()
    {
        var s = Volatile.Read(ref _nativeSession);
        if (s == IntPtr.Zero) return (0, 0, false, false);
        int rc = FreeRdpNativeInterop.rdpsync_rdp_get_stats(s, out var frames, out var cad, out var disp, out var rdpdr);
        return rc == 0 ? (frames, cad, disp != 0, rdpdr != 0) : (0, 0, false, false);
    }

    private int OnNativeVerifyCertificate(
        IntPtr userData,
        IntPtr hostUtf8,
        int port,
        IntPtr sha256HexUtf8,
        IntPtr subjectUtf8,
        IntPtr issuerUtf8,
        int isChanged)
    {
        try
        {
            var host = Marshal.PtrToStringUTF8(hostUtf8) ?? _options.Host;
            var sha = Marshal.PtrToStringUTF8(sha256HexUtf8) ?? string.Empty;
            var subj = Marshal.PtrToStringUTF8(subjectUtf8) ?? string.Empty;
            var iss = Marshal.PtrToStringUTF8(issuerUtf8) ?? string.Empty;

            var challenge = _pins.Evaluate(_bindingKey, host, port, sha, subj, iss, isChanged != 0);
            if (challenge == null)
                return 1; // Exact pinned SHA-256 matched!

            var handler = CertificateChallengeHandler;
            if (handler == null)
                return 0; // Fail-closed when no UI/reviewer is bound

            bool approved = handler(challenge);
            if (approved)
            {
                _pins.SaveApprovedPin(_bindingKey, challenge.PresentedSha256);
                return 1;
            }
            return 0;
        }
        catch
        {
            return 0;
        }
    }

    private void OnNativeFrame(IntPtr userData, IntPtr bgra, int w, int h, int stride, int dx, int dy, int dw, int dh)
    {
        FrameArrived?.Invoke(bgra, w, h, stride, dx, dy, dw, dh);
    }

    private void OnNativeResize(IntPtr userData, int w, int h)
    {
        DesktopResized?.Invoke(w, h);
    }

    private void OnNativeClipboard(IntPtr userData, IntPtr utf8Text)
    {
        if (utf8Text == IntPtr.Zero) return;
        var text = Marshal.PtrToStringUTF8(utf8Text);
        if (!string.IsNullOrEmpty(text))
            RemoteClipboardTextReceived?.Invoke(text);
    }

    private void OnNativeState(IntPtr userData, int state, IntPtr secUtf8, IntPtr msgUtf8)
    {
        var sec = Marshal.PtrToStringUTF8(secUtf8) ?? "TLS";
        var msg = Marshal.PtrToStringUTF8(msgUtf8) ?? string.Empty;
        StateChanged?.Invoke((FreeRdpNativeState)state, sec, msg);
    }

    public void Stop()
    {
        lock (_lifecycleGate)
        {
            if (_nativeSession != IntPtr.Zero)
            {
                FreeRdpNativeInterop.rdpsync_rdp_stop(_nativeSession);
            }
        }
    }

    public void Dispose()
    {
        lock (_lifecycleGate)
        {
            if (_disposed) return;
            _disposed = true;
            var handle = _nativeSession;
            _nativeSession = IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                FreeRdpNativeInterop.rdpsync_rdp_destroy(handle);
            }
        }
        GC.KeepAlive(_verifyDelegate);
        GC.KeepAlive(_frameDelegate);
        GC.KeepAlive(_resizeDelegate);
        GC.KeepAlive(_clipboardDelegate);
        GC.KeepAlive(_stateDelegate);
    }
}
