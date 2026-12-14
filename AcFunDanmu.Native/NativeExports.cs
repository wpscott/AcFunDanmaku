using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace AcFunDanmu.Native;

/// <summary>The C ABI exported from the NativeAOT shared library.</summary>
/// <remarks>
/// Every entry point catches its own exceptions: managed exceptions must not cross the boundary. Strings are
/// UTF-8, events are JSON, and every returned string is released with <c>acfun_client_string_free</c>.
/// </remarks>
public static unsafe class NativeExports
{
    /// <summary>Creates a client from an optional JSON config; returns zero on failure.</summary>
    [UnmanagedCallersOnly(EntryPoint = "acfun_client_create")]
    public static IntPtr Create(IntPtr configJson)
    {
        try
        {
            var client = new NativeClient(NativeConfig.Parse(configJson));
            return GCHandle.ToIntPtr(GCHandle.Alloc(client));
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    /// <summary>Starts the login and monitors in the background; zero means accepted.</summary>
    [UnmanagedCallersOnly(EntryPoint = "acfun_client_start")]
    public static int Start(IntPtr handle)
    {
        try
        {
            return Client(handle).Start();
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Stops the monitors and wakes a blocked reader; zero on success.</summary>
    [UnmanagedCallersOnly(EntryPoint = "acfun_client_stop")]
    public static int Stop(IntPtr handle)
    {
        try
        {
            Client(handle).Stop();
            return 0;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Waits up to <paramref name="timeoutMs"/> for the next event.
    /// Returns 1 with a JSON string in <paramref name="json"/>, 0 on timeout or after stop, -1 on error.
    /// </summary>
    [UnmanagedCallersOnly(EntryPoint = "acfun_client_next_event")]
    public static int NextEvent(IntPtr handle, IntPtr* json, int timeoutMs)
    {
        try
        {
            if (json is null) return -1;

            *json = IntPtr.Zero;

            var bytes = Client(handle).NextEvent(timeoutMs);
            if (bytes is null) return 0;

            var memory = Marshal.AllocCoTaskMem(bytes.Length + 1);
            Marshal.Copy(bytes, 0, memory, bytes.Length);
            Marshal.WriteByte(memory, bytes.Length, 0);
            *json = memory;
            return 1;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Runs one notification pass now; zero means accepted.</summary>
    [UnmanagedCallersOnly(EntryPoint = "acfun_client_poll")]
    public static int Poll(IntPtr handle)
    {
        try
        {
            return Client(handle).PollNotifications();
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Releases an event string returned by <c>acfun_client_next_event</c>.</summary>
    [UnmanagedCallersOnly(EntryPoint = "acfun_client_string_free")]
    public static void StringFree(IntPtr json)
    {
        if (json != IntPtr.Zero) Marshal.FreeCoTaskMem(json);
    }

    /// <summary>Stops the client and releases it; no other call is valid afterwards.</summary>
    [UnmanagedCallersOnly(EntryPoint = "acfun_client_destroy")]
    public static void Destroy(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return;

        try
        {
            var target = GCHandle.FromIntPtr(handle);

            if (target.Target is NativeClient client) client.Dispose();

            target.Free();
        }
        catch
        {
            // Destruction is best effort; the handle is gone either way.
        }
    }

    private static NativeClient Client(IntPtr handle) =>
        GCHandle.FromIntPtr(handle).Target as NativeClient
        ?? throw new InvalidOperationException("invalid client handle");
}
