using System.Runtime.InteropServices;

namespace UltimateAiPlayer.Core;

// DXGI_ADAPTER_DESC1 uses SIZE_T for DedicatedVideoMemory. Win32_VideoController.AdapterRAM
// is only 32 bits, so it can silently truncate modern cards' capacities.
internal static class AdapterMemory
{
    internal static string? Read()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try { return ReadDxgi(); }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        { return null; }
    }

    private static string? ReadDxgi()
    {
        var iid = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        var items = new List<string>();
        if (CreateDXGIFactory1(ref iid, out var factory) < 0) return null;
        try
        {
            var enumerate = Method<EnumAdapters1>(factory, 12);
            for (uint index = 0; index < 32 && enumerate(factory, index, out var adapter) >= 0; index++)
            {
                try
                {
                    if (Method<GetDesc1>(adapter, 10)(adapter, out var desc) >= 0 && (desc.Flags & 2) == 0)
                        items.Add($"{desc.Description.Trim()} · {desc.DedicatedMemory.ToUInt64() / 1048576} МиБ");
                }
                finally { Marshal.Release(adapter); }
            }
        }
        finally { Marshal.Release(factory); }
        return items.Count == 0 ? null : string.Join(" / ", items);
    }

    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDesc
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Vendor, Device, Subsystem, Revision;
        public UIntPtr DedicatedMemory, DedicatedSystemMemory, SharedMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1(IntPtr factory, uint index, out IntPtr adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1(IntPtr adapter, out AdapterDesc desc);
    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(ref Guid iid, out IntPtr factory);
}
