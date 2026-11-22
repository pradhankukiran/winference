using System.Runtime.InteropServices;

namespace Winference.Infrastructure.Gpu;

/// <summary>Asks Windows (DXGI, its graphics device layer) how much memory the AMD GPU can use.</summary>
public static unsafe class GpuMemory
{
    private const uint AmdVendorId = 0x1002;
    private const uint SoftwareAdapterFlag = 2;

    /// <summary>
    /// The GPU's own memory plus the share of system memory Windows lends it. On Ryzen AI chips the GPU
    /// has almost no memory of its own, so this is mostly the shared part. Null when no AMD GPU is found.
    /// </summary>
    public static long? AmdGpuBytes()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var factoryId = new Guid("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
        IntPtr factory;
        try { if (CreateDXGIFactory1(&factoryId, &factory) < 0 || factory == IntPtr.Zero) return null; }
        catch (DllNotFoundException) { return null; }
        try
        {
            long? largest = null;
            var enumAdapters = (delegate* unmanaged[Stdcall]<IntPtr, uint, IntPtr*, int>)Method(factory, 12); // EnumAdapters1
            for (uint index = 0; index < 16; index++)
            {
                IntPtr adapter;
                if (enumAdapters(factory, index, &adapter) < 0) break; // no more adapters
                try
                {
                    AdapterDescription description;
                    var getDescription = (delegate* unmanaged[Stdcall]<IntPtr, AdapterDescription*, int>)Method(adapter, 10); // GetDesc1
                    if (getDescription(adapter, &description) >= 0 && description.VendorId == AmdVendorId &&
                        (description.Flags & SoftwareAdapterFlag) == 0)
                        largest = Math.Max(largest ?? 0, (long)description.DedicatedVideoMemory + (long)description.SharedSystemMemory);
                }
                finally { Release(adapter); }
            }
            return largest;
        }
        finally { Release(factory); }
    }

    private static void* Method(IntPtr instance, int slot) => (*(void***)instance)[slot];

    private static void Release(IntPtr instance) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Method(instance, 2))(instance);

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDescription // DXGI_ADAPTER_DESC1
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public uint LuidLow;
        public int LuidHigh;
        public uint Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CreateDXGIFactory1(Guid* id, IntPtr* factory);
}
