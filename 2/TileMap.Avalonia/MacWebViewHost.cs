using System;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Platform;

namespace TileMapAvalonia;

/// <summary>
/// Нативный WKWebView внутри Avalonia без внешнего браузера и без
/// коммерческого WebView-пакета. Реализован для macOS, где работает WebKit.
/// </summary>
public sealed class MacWebViewHost : NativeControlHost
{
    private Uri? _url;
    private IntPtr _webView;

    public Uri? Url
    {
        get => _url;
        set
        {
            _url = value;
            if (_webView != IntPtr.Zero && value != null)
                LoadUrl(_webView, value);
        }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("Встроенный WKWebView реализован для macOS.");

        IntPtr configurationClass = GetClass("WKWebViewConfiguration");
        IntPtr configuration = Send(Send(configurationClass, Sel("alloc")), Sel("init"));
        IntPtr webViewClass = GetClass("WKWebView");
        _webView = SendFrameConfiguration(
            Send(webViewClass, Sel("alloc")),
            Sel("initWithFrame:configuration:"),
            new NativeRect(0, 0, 1, 1),
            configuration);

        if (_url != null)
            LoadUrl(_webView, _url);

        return new PlatformHandle(_webView, "NSView");
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        if (_webView != IntPtr.Zero)
        {
            Send(_webView, Sel("stopLoading"));
            Send(_webView, Sel("release"));
            _webView = IntPtr.Zero;
        }
        base.DestroyNativeControlCore(control);
    }

    private static void LoadUrl(IntPtr webView, Uri url)
    {
        IntPtr utf8 = Marshal.StringToCoTaskMemUTF8(url.AbsoluteUri);
        IntPtr nsString = Send(
            Send(GetClass("NSString"), Sel("alloc")),
            Sel("initWithUTF8String:"),
            utf8);
        Marshal.FreeCoTaskMem(utf8);
        IntPtr nsUrl = Send(
            GetClass("NSURL"),
            Sel("URLWithString:"),
            nsString);
        Send(nsString, Sel("release"));
        IntPtr request = Send(
            Send(GetClass("NSURLRequest"), Sel("alloc")),
            Sel("initWithURL:"),
            nsUrl);
        Send(webView, Sel("loadRequest:"), request);
        Send(request, Sel("release"));
    }

    private static IntPtr GetClass(string name) =>
        objc_getClass(name);

    private static IntPtr Sel(string name) =>
        sel_registerName(name);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public double X;
        public double Y;
        public double Width;
        public double Height;

        public NativeRect(double x, double y, double width, double height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }
    }

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_getClass")]
    private static extern IntPtr objc_getClass(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "sel_registerName")]
    private static extern IntPtr sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr argument);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern IntPtr SendFrameConfiguration(
        IntPtr receiver, IntPtr selector, NativeRect frame, IntPtr configuration);
}
