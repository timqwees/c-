using Android.Runtime;
using Java.Interop;
using Java.Lang;
using Java.Lang.Reflect;

namespace StudentVpn.Core;

/// <summary>
/// Minimal JNI bridge to the bundled Go engine.
/// The Java classes are packaged as a dex library because the original
/// engine exposes JNI methods rather than a C ABI.
/// </summary>
public static class IncyJniBridge
{
    const string EngineClass = "incycore/Incycore";
    static DialerInvocationHandler? dialerHandler;
    static IntPtr dialerProxy;

    public static bool IsAvailable
    {
        get
        {
            try
            {
                var clazz = JNIEnv.FindClass(EngineClass);
                return clazz != IntPtr.Zero;
            }
            catch
            {
                return false;
            }
        }
    }

    public static void Initialize()
    {
        var clazz = JNIEnv.FindClass(EngineClass);
        if (clazz == IntPtr.Zero)
            throw new InvalidOperationException("Класс incycore.Incycore не найден.");

        var touch = JNIEnv.GetStaticMethodID(clazz, "touch", "()V");
        if (touch != IntPtr.Zero)
            JNIEnv.CallStaticVoidMethod(clazz, touch, System.Array.Empty<JValue>());

        var initMemory = JNIEnv.GetStaticMethodID(clazz, "initMemory", "()V");
        if (initMemory != IntPtr.Zero)
            JNIEnv.CallStaticVoidMethod(clazz, initMemory, System.Array.Empty<JValue>());

        // The original IncyCore init path verifies that the native library is
        // loaded and queries the engine version before accepting a tunnel.
        _ = GetVersion();
    }

    public static void RegisterVpnService(Android.Net.VpnService service)
    {
        ArgumentNullException.ThrowIfNull(service);

        var clazz = JNIEnv.FindClass(EngineClass);
        var method = JNIEnv.GetStaticMethodID(
            clazz,
            "registerDialerController",
            "(Lincycore/DialerController;)V");
        if (method == IntPtr.Zero)
            throw new MissingMethodException(
                "incycore.Incycore.registerDialerController() не найден.");

        // Incy registers a DialerController which protects every native
        // connection from being routed back into its own TUN.
        dialerHandler = new DialerInvocationHandler(service);
        var controllerClass = JNIEnv.FindClass("incycore/DialerController");
        var classLoaderMethod = JNIEnv.GetMethodID(
            controllerClass, "getClassLoader", "()Ljava/lang/ClassLoader;");
        var loader = JNIEnv.CallObjectMethod(
            controllerClass, classLoaderMethod, System.Array.Empty<JValue>());
        var interfaces = JNIEnv.NewArray(new[] { controllerClass });
        var proxyClass = JNIEnv.FindClass("java/lang/reflect/Proxy");
        var proxyMethod = JNIEnv.GetStaticMethodID(
            proxyClass,
            "newProxyInstance",
            "(Ljava/lang/ClassLoader;[Ljava/lang/Class;Ljava/lang/reflect/InvocationHandler;)" +
            "Ljava/lang/reflect/Proxy;");
        if (proxyMethod == IntPtr.Zero)
            throw new MissingMethodException("Java Proxy.newProxyInstance() не найден.");

        var localProxy = JNIEnv.CallStaticObjectMethod(
            proxyClass,
            proxyMethod,
            new JValue(loader),
            new JValue(interfaces),
            new JValue(dialerHandler.Handle));
        dialerProxy = JNIEnv.NewGlobalRef(localProxy);
        JNIEnv.DeleteLocalRef(localProxy);

        try
        {
            JNIEnv.CallStaticVoidMethod(
                clazz,
                method,
                new JValue(dialerProxy));
        }
        finally
        {
            JNIEnv.DeleteLocalRef(interfaces);
            JNIEnv.DeleteLocalRef(loader);
            JNIEnv.DeleteLocalRef(controllerClass);
            JNIEnv.DeleteLocalRef(proxyClass);
            JNIEnv.DeleteLocalRef(clazz);
        }
    }

    public static void UnregisterVpnService()
    {
        // Incy's unregisterVpnService clears the controller owned by the
        // service. The native controller is released when the Go engine stops.
        dialerHandler?.Clear();
        dialerHandler = null;
        if (dialerProxy != IntPtr.Zero)
        {
            JNIEnv.DeleteGlobalRef(dialerProxy);
            dialerProxy = IntPtr.Zero;
        }
    }

    public static void ReleaseMemory()
    {
        try
        {
            var clazz = JNIEnv.FindClass(EngineClass);
            var method = JNIEnv.GetStaticMethodID(clazz, "releaseMemory", "()V");
            if (method != IntPtr.Zero)
                JNIEnv.CallStaticVoidMethod(clazz, method, System.Array.Empty<JValue>());
        }
        catch
        {
            // Cleanup must remain best-effort, just like the original wrapper.
        }
    }

    public static void ResetDns()
    {
        try
        {
            var clazz = JNIEnv.FindClass(EngineClass);
            var method = JNIEnv.GetStaticMethodID(clazz, "resetDns", "()V");
            if (method != IntPtr.Zero)
                JNIEnv.CallStaticVoidMethod(clazz, method, System.Array.Empty<JValue>());
        }
        catch
        {
            // DNS cleanup is best effort, matching IncyCore.
        }
    }

    public static string GetVersion()
    {
        var clazz = JNIEnv.FindClass(EngineClass);
        if (clazz == IntPtr.Zero)
            throw new InvalidOperationException("Класс incycore.Incycore не найден.");

        var method = JNIEnv.GetStaticMethodID(clazz, "version", "()Ljava/lang/String;");
        if (method == IntPtr.Zero)
            throw new MissingMethodException("incycore.Incycore.version() не найден.");

        var result = JNIEnv.CallStaticObjectMethod(clazz, method, System.Array.Empty<JValue>());
        if (result == IntPtr.Zero)
            return string.Empty;

        return JNIEnv.GetString(result, JniHandleOwnership.TransferLocalRef) ?? string.Empty;
    }

    public static void StartXrayWithTunFd(string configuration, int tunFd)
    {
        var clazz = JNIEnv.FindClass(EngineClass);
        var method = JNIEnv.GetStaticMethodID(
            clazz, "startXrayWithTunFd", "(Ljava/lang/String;I)V");
        if (method == IntPtr.Zero)
            throw new MissingMethodException("incycore.Incycore.startXrayWithTunFd() не найден.");

        var config = JNIEnv.NewString(configuration);
        try
        {
            JNIEnv.CallStaticVoidMethod(
                clazz,
                method,
                new JValue(config),
                new JValue(tunFd));
        }
        finally
        {
            JNIEnv.DeleteLocalRef(config);
        }
    }

    public static void StopXray()
    {
        var clazz = JNIEnv.FindClass(EngineClass);
        // IncyCore.stopNativeXray() calls xrayStop(). Keep stopXray as a
        // compatibility fallback for older bundled Ferrum builds.
        var method = JNIEnv.GetStaticMethodID(clazz, "xrayStop", "()V");
        if (method == IntPtr.Zero)
            method = JNIEnv.GetStaticMethodID(clazz, "stopXray", "()V");
        if (method == IntPtr.Zero)
            throw new MissingMethodException("Метод остановки Xray не найден.");

        JNIEnv.CallStaticVoidMethod(clazz, method, System.Array.Empty<JValue>());
    }

    public static bool IsXrayRunning()
    {
        var clazz = JNIEnv.FindClass(EngineClass);
        var method = JNIEnv.GetStaticMethodID(clazz, "xrayIsRunning", "()Z");
        if (method == IntPtr.Zero)
            method = JNIEnv.GetStaticMethodID(clazz, "isXrayRunning", "()Z");
        if (method == IntPtr.Zero)
            throw new MissingMethodException("Метод проверки состояния Xray не найден.");

        return JNIEnv.CallStaticBooleanMethod(clazz, method, System.Array.Empty<JValue>());
    }

    public static long PingConfig(
        string configurationJson,
        int timeoutSeconds,
        string testUrl,
        string proxy = "")
    {
        var clazz = JNIEnv.FindClass(EngineClass);
        var method = JNIEnv.GetStaticMethodID(
            clazz,
            "pingConfig",
            "(Ljava/lang/String;ILjava/lang/String;Ljava/lang/String;)J");
        if (method == IntPtr.Zero)
            throw new MissingMethodException("incycore.Incycore.pingConfig() не найден.");

        var config = JNIEnv.NewString(configurationJson);
        var url = JNIEnv.NewString(testUrl);
        var proxyValue = JNIEnv.NewString(proxy);
        try
        {
            return JNIEnv.CallStaticLongMethod(
                clazz,
                method,
                new JValue(config),
                new JValue(timeoutSeconds),
                new JValue(url),
                new JValue(proxyValue));
        }
        finally
        {
            JNIEnv.DeleteLocalRef(config);
            JNIEnv.DeleteLocalRef(url);
            JNIEnv.DeleteLocalRef(proxyValue);
        }
    }

    public static string QueryXrayStats(bool reset)
    {
        try
        {
            var clazz = JNIEnv.FindClass(EngineClass);
            var method = JNIEnv.GetStaticMethodID(
                clazz, "xrayQueryStats", "(Z)Ljava/lang/String;");
            if (method == IntPtr.Zero)
                return "[]";

            var result = JNIEnv.CallStaticObjectMethod(
                clazz, method, new JValue(reset));
            if (result == IntPtr.Zero)
                return "[]";

            return JNIEnv.GetString(
                result, JniHandleOwnership.TransferLocalRef) ?? "[]";
        }
        catch
        {
            return "[]";
        }
    }

    sealed class DialerInvocationHandler : Java.Lang.Object, IInvocationHandler
    {
        Android.Net.VpnService? service;

        public DialerInvocationHandler(Android.Net.VpnService service) =>
            this.service = service;

        public Java.Lang.Object? Invoke(
            Java.Lang.Object? proxy,
            Method? method,
            Java.Lang.Object[]? args)
        {
            if (method?.Name == "protectFd" &&
                args is { Length: > 0 } &&
                args[0] is Java.Lang.Long fd &&
                service is not null)
            {
                var protectedFd = service.Protect((int)fd.LongValue());
                return Java.Lang.Boolean.ValueOf(protectedFd);
            }

            return Java.Lang.Boolean.ValueOf(false);
        }

        public void Clear() => service = null;
    }
}
