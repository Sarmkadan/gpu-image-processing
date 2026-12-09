#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using GpuImageProcessing.Core;
using GpuImageProcessing.Domain;
using Silk.NET.OpenCL;

namespace GpuImageProcessing.Services;

/// <summary>
/// Service for managing GPU devices and resources.
/// </summary>
public partial class GpuManagementService
{
    private readonly List<GpuDevice> _devices = [];
    private readonly ILogger<GpuManagementService> _logger;
    private long _allocatedMemory;
    private readonly object _lockObject = new();
    private bool _useFallback;

    /// <summary>
    /// <see langword="true"/> when no OpenCL device was found at startup and
    /// processing is handled by the CPU fallback instead.
    /// </summary>
    public bool UseFallback => _useFallback;

    /// <summary>
    /// Creates a service without device discovery and with a <see cref="NullLogger{T}"/> (no logging) for derived types.
    /// </summary>
    protected GpuManagementService() { _logger = NullLogger<GpuManagementService>.Instance; }

    /// <summary>
    /// Creates a service that discovers devices and logs device selection, memory
    /// allocation/release (Debug) and OpenCL or allocation failures (Error, with native codes).
    /// </summary>
    /// <param name="logger">Logger to write to.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="logger"/> is null.</exception>
    public GpuManagementService(ILogger<GpuManagementService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        InitializeDevices();
    }

    /// <summary>
    /// Gets all available GPU devices.
    /// </summary>
    public virtual IEnumerable<GpuDevice> GetAvailableDevices()
    {
        lock (_lockObject)
        {
            return _devices.Where(d => d.IsAvailable).ToList();
        }
    }

    /// <summary>
    /// Gets a specific GPU device by ID.
    /// </summary>
    public virtual GpuDevice? GetDeviceById(Guid deviceId)
    {
        lock (_lockObject)
        {
            return _devices.FirstOrDefault(d => d.Id == deviceId);
        }
    }

    /// <summary>
    /// Gets the best device based on performance score.
    /// </summary>
    public virtual GpuDevice? GetBestDevice()
    {
        GpuDevice? selected;
        lock (_lockObject)
        {
            selected = _devices
                .Where(d => d.IsAvailable && d.Validate())
                .OrderByDescending(d => d.CalculatePerformanceScore())
                .FirstOrDefault();
        }

        if (selected != null)
            Log.DeviceSelected(_logger, selected.Name, selected.DeviceType.ToString(), selected.CalculatePerformanceScore());
        return selected;
    }

    /// <summary>
    /// Gets device with most available memory.
    /// </summary>
    public virtual GpuDevice? GetDeviceWithMostMemory()
    {
        lock (_lockObject)
        {
            return _devices
                .Where(d => d.IsAvailable)
                .OrderByDescending(d => d.GetAvailableMemory())
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// Allocates GPU memory for an operation.
    /// </summary>
    public virtual bool AllocateMemory(long bytes, Guid deviceId)
    {
        if (bytes <= 0)
            return false;

        var device = GetDeviceById(deviceId);
        if (device == null || !device.IsAvailable)
        {
            Log.AllocationFailed(_logger, bytes, device?.Name ?? deviceId.ToString(), AppConstants.ErrorCodes.DeviceNotAvailable);
            throw new GpuException("Device not available", null, AppConstants.ErrorCodes.DeviceNotAvailable);
        }

        if (!device.HasSufficientMemory(bytes))
        {
            _logger.LogWarning("Insufficient GPU memory on device {DeviceName}: requested {Bytes}, available {Available}",
                device.Name, bytes, device.GetAvailableMemory());
            Log.AllocationFailed(_logger, bytes, device.Name, AppConstants.ErrorCodes.InsufficientMemory);
            throw new GpuException("Insufficient GPU memory", device.Name, AppConstants.ErrorCodes.InsufficientMemory);
        }

        lock (_lockObject)
        {
            _allocatedMemory += bytes;
            device.MaxAllocatableMemoryBytes -= bytes;

            if (device.IsMemoryWarningRequired())
            {
                _logger.LogWarning("GPU memory usage on {DeviceName} is above threshold: {UsagePercent}%",
                    device.Name, device.GetMemoryUsagePercent());
            }

            Log.MemoryAllocated(_logger, bytes, device.Name, _allocatedMemory);
            return true;
        }
    }

    /// <summary>
    /// Deallocates GPU memory.
    /// </summary>
    public virtual void DeallocateMemory(long bytes, Guid deviceId)
    {
        if (bytes <= 0)
            return;

        var device = GetDeviceById(deviceId);
        if (device == null)
            return;

        lock (_lockObject)
        {
            _allocatedMemory -= bytes;
            device.MaxAllocatableMemoryBytes += bytes;
            Log.MemoryFreed(_logger, bytes, device.Name, _allocatedMemory);
        }
    }

    /// <summary>
    /// Gets total allocated memory across all devices.
    /// </summary>
    public virtual long GetTotalAllocatedMemory()
    {
        lock (_lockObject)
        {
            return _allocatedMemory;
        }
    }

    /// <summary>
    /// Validates if a device meets requirements for operation.
    /// </summary>
    public virtual bool ValidateDevice(Guid deviceId, long requiredMemory, int requiredComputeUnits = 1)
    {
        var device = GetDeviceById(deviceId);
        if (device == null || !device.Validate())
            return false;

        if (!device.HasSufficientMemory(requiredMemory))
            return false;

        if (device.MaxComputeUnits < requiredComputeUnits)
            return false;

        return true;
    }

    /// <summary>
    /// Gets memory usage statistics.
    /// </summary>
    public virtual Dictionary<string, object> GetMemoryStatistics()
    {
        lock (_lockObject)
        {
            var totalMemory = _devices.Sum(d => d.GlobalMemoryBytes);
            var totalAvailable = _devices.Sum(d => d.GetAvailableMemory());
            var totalAllocated = _allocatedMemory;

            return new Dictionary<string, object>
            {
                { "TotalGpuMemory", totalMemory },
                { "TotalAvailableMemory", totalAvailable },
                { "TotalAllocatedMemory", totalAllocated },
                { "MemoryUsagePercent", totalMemory > 0 ? ((totalMemory - totalAvailable) / (double)totalMemory * 100) : 0.0 },
                { "DeviceCount", _devices.Count },
                { "AvailableDeviceCount", _devices.Count(d => d.IsAvailable) }
            };
        }
    }

    private unsafe void InitializeDevices()
    {
        try
        {
            _logger.LogInformation("Initializing GPU devices using OpenCL...");

            CL cl = CL.GetApi();

            // Get number of platforms
            uint numPlatforms;
            CheckCl(cl.GetPlatformIDs(0, null, &numPlatforms), "GetPlatformIDs");
            if (numPlatforms == 0)
            {
                _logger.LogWarning("No OpenCL platforms found. Falling back to CPU-based processing.");
                _useFallback = true;
                AddCpuFallbackDevice();
                return;
            }

            // Get platform IDs
            var platformIds = new nint[numPlatforms];
            CheckCl(cl.GetPlatformIDs(numPlatforms, platformIds, (uint*)null), "GetPlatformIDs");

            foreach (var platformId in platformIds)
            {
                // Get platform name
                byte[] platformNameBytes = new byte[256];
                fixed (byte* ptr = platformNameBytes)
                {
                    CheckCl(cl.GetPlatformInfo(platformId, PlatformInfo.Name, (nuint)platformNameBytes.Length, ptr, null), "GetPlatformInfo");
                }
                string platformName = Encoding.ASCII.GetString(platformNameBytes.Where(b => b != 0).ToArray());

                _logger.LogInformation("Found OpenCL Platform: {PlatformName}", platformName);

                // Get number of devices for this platform
                uint numDevices;
                CheckCl(cl.GetDeviceIDs(platformId, DeviceType.All, 0, null, &numDevices), "GetDeviceIDs");
                if (numDevices == 0)
                {
                    _logger.LogInformation("No devices found for platform {PlatformName}.", platformName);
                    continue;
                }

                // Get device IDs
                var deviceIds = new nint[numDevices];
                CheckCl(cl.GetDeviceIDs(platformId, DeviceType.All, numDevices, deviceIds, (uint*)null), "GetDeviceIDs");

                foreach (var deviceId in deviceIds)
                {
                    GpuDevice gpuDevice = new GpuDevice();
                    gpuDevice.Id = Guid.NewGuid(); // Generate a new GUID for internal use

                    // Get device name
                    byte[] deviceNameBytes = new byte[256];
                    fixed (byte* ptr = deviceNameBytes)
                    {
                        CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.Name, (nuint)deviceNameBytes.Length, ptr, null), "GetDeviceInfo");
                    }
                    gpuDevice.Name = Encoding.ASCII.GetString(deviceNameBytes.Where(b => b != 0).ToArray());

                    // Get device vendor
                    byte[] deviceVendorBytes = new byte[256];
                    fixed (byte* ptr = deviceVendorBytes)
                    {
                        CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.Vendor, (nuint)deviceVendorBytes.Length, ptr, null), "GetDeviceInfo");
                    }
                    gpuDevice.Vendor = Encoding.ASCII.GetString(deviceVendorBytes.Where(b => b != 0).ToArray());

                    // Get device type
                    DeviceType devType;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.Type, (nuint)sizeof(DeviceType), &devType, null), "GetDeviceInfo");
                    gpuDevice.DeviceType = MapOpenCLDeviceType(devType);

                    // Get global memory
                    ulong globalMem;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.GlobalMemSize, (nuint)sizeof(ulong), &globalMem, null), "GetDeviceInfo");
                    gpuDevice.GlobalMemoryBytes = (long)globalMem;
                    gpuDevice.MaxAllocatableMemoryBytes = (long)globalMem; // Assume all is allocatable initially

                    // Get local memory
                    ulong localMem;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.LocalMemSize, (nuint)sizeof(ulong), &localMem, null), "GetDeviceInfo");
                    gpuDevice.LocalMemoryBytes = (long)localMem;

                    // Get max compute units
                    uint maxComputeUnits;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.MaxComputeUnits, (nuint)sizeof(uint), &maxComputeUnits, null), "GetDeviceInfo");
                    gpuDevice.MaxComputeUnits = (int)maxComputeUnits;

                    // Get max work group size
                    nuint maxWorkGroupSize;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.MaxWorkGroupSize, (nuint)sizeof(nuint), &maxWorkGroupSize, null), "GetDeviceInfo");
                    gpuDevice.MaxWorkGroupSize = (int)maxWorkGroupSize;

                    // Get max clock frequency
                    uint maxClockFrequency;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.MaxClockFrequency, (nuint)sizeof(uint), &maxClockFrequency, null), "GetDeviceInfo");
                    gpuDevice.MaxClockFrequencyMhz = maxClockFrequency;

                    // Get OpenCL C version
                    byte[] versionBytes = new byte[256];
                    fixed (byte* ptr = versionBytes)
                    {
                        CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.OpenclCVersion, (nuint)versionBytes.Length, ptr, null), "GetDeviceInfo");
                    }
                    gpuDevice.Version = Encoding.ASCII.GetString(versionBytes.Where(b => b != 0).ToArray());

                    // Get driver version
                    byte[] driverVersionBytes = new byte[256];
                    fixed (byte* ptr = driverVersionBytes)
                    {
                        CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.DriverVersion, (nuint)driverVersionBytes.Length, ptr, null), "GetDeviceInfo");
                    }
                    gpuDevice.Driver = Encoding.ASCII.GetString(driverVersionBytes.Where(b => b != 0).ToArray());

                    // Supports Double Precision
                    // Check for extension "cl_khr_fp64" or CL_DEVICE_DOUBLE_FP_CONFIG
                    ulong doubleFpConfig;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.DoubleFPConfig, (nuint)sizeof(ulong), &doubleFpConfig, null), "GetDeviceInfo");
                    gpuDevice.SupportsDoublePrecision = (doubleFpConfig & (ulong)DeviceFpConfig.CorrectlyRoundedDivideSqrt) != 0;


                    // Supports Half Precision
                    // Check for extension "cl_khr_fp16" or CL_DEVICE_HALF_FP_CONFIG
                    ulong halfFpConfig;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.HalfFPConfig, (nuint)sizeof(ulong), &halfFpConfig, null), "GetDeviceInfo");
                    gpuDevice.SupportsHalfPrecision = (halfFpConfig & (ulong)DeviceFpConfig.Denorm) != 0;

                    // Max work item dimensions and sizes
                    uint maxWorkItemDims;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.MaxWorkItemDimensions, (nuint)sizeof(uint), &maxWorkItemDims, null), "GetDeviceInfo");
                    gpuDevice.MaxWorkItemDimensions = (int)maxWorkItemDims;

                    nuint[] maxWorkItemSizes = new nuint[maxWorkItemDims];
                    fixed (nuint* ptr = maxWorkItemSizes)
                    {
                        CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.MaxWorkItemSizes, (nuint)(sizeof(nuint) * maxWorkItemDims), ptr, null), "GetDeviceInfo");
                    }
                    gpuDevice.MaxWorkItemSizes = maxWorkItemSizes.Select(s => (int)s).ToArray();

                    // Wavefront size
                    uint preferredWorkGroupSizeMultiple;
                    CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.PreferredWorkGroupSizeMultiple, (nuint)sizeof(uint), &preferredWorkGroupSizeMultiple, null), "GetDeviceInfo");
                    gpuDevice.WavefrontSize = (int)preferredWorkGroupSizeMultiple;


                    gpuDevice.IsAvailable = true; // Mark as available if successfully detected and properties retrieved

                    // Add extensions (example for KHR_fp64)
                    byte[] extensionsBytes = new byte[1024];
                    fixed (byte* ptr = extensionsBytes)
                    {
                        CheckCl(cl.GetDeviceInfo(deviceId, DeviceInfo.Extensions, (nuint)extensionsBytes.Length, ptr, null), "GetDeviceInfo");
                    }
                    string extensionsString = Encoding.ASCII.GetString(extensionsBytes.Where(b => b != 0).ToArray());
                    foreach (var ext in extensionsString.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        gpuDevice.Extensions[ext] = "supported";
                    }

                    lock (_lockObject)
                    {
                        _devices.Add(gpuDevice);
                    }
                    _logger.LogInformation("  Detected device: {DeviceName} ({DeviceType}) from {Vendor}",
                        gpuDevice.Name, gpuDevice.DeviceType, gpuDevice.Vendor);
                }
            }

            if (_devices.Count == 0)
            {
                _logger.LogWarning("No GPU devices detected using OpenCL. Falling back to CPU-based processing.");
                _useFallback = true;
                AddCpuFallbackDevice();
            }

            _logger.LogInformation("Finished GPU device initialization. Detected {DeviceCount} device(s).", _devices.Count);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to initialize GPU devices using OpenCL.");
            _useFallback = true;
            _logger.LogWarning("No OpenCL device available, falling back to CPU-based processing.");
            AddCpuFallbackDevice();
            // Do not re-throw; the library remains operational via CPU fallback.
        }
    }

    /// <summary>
    /// Returns the OpenCL <c>cl_int</c> status unchanged, logging an Error with the native code when it is not CL_SUCCESS.
    /// </summary>
    private int CheckCl(int nativeCode, string operation)
    {
        if (nativeCode != 0)
            Log.ClCallFailed(_logger, operation, nativeCode);
        return nativeCode;
    }

    private GpuDeviceType MapOpenCLDeviceType(DeviceType openClDeviceType)
    {
        if (openClDeviceType.HasFlag(DeviceType.Gpu))
            return GpuDeviceType.Gpu;
        if (openClDeviceType.HasFlag(DeviceType.Cpu))
            return GpuDeviceType.Cpu;
        if (openClDeviceType.HasFlag(DeviceType.Accelerator))
            return GpuDeviceType.Accelerator;
        return GpuDeviceType.Unknown;
    }

    private void AddCpuFallbackDevice()
    {
        var cpuDevice = new GpuDevice
        {
            Name = "CPU Fallback",
            DeviceType = GpuDeviceType.Cpu,
            Vendor = "System",
            Version = "N/A",
            Driver = "N/A",
            GlobalMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            LocalMemoryBytes = 256 * 1024,
            MaxAllocatableMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            MaxComputeUnits = Environment.ProcessorCount,
            MaxWorkGroupSize = 1,
            MaxWorkItemDimensions = 1,
            MaxWorkItemSizes = [1],
            MaxClockFrequencyMhz = 0,
            SupportsDoublePrecision = true,
            SupportsHalfPrecision = false,
            IsAvailable = true
        };

        lock (_lockObject)
        {
            _devices.Clear();
            _devices.Add(cpuDevice);
        }

        _logger.LogInformation("CPU fallback device registered: {Cores} logical core(s).", cpuDevice.MaxComputeUnits);
    }

    private void AddSimulatedDevice()
    {
        var device1 = new GpuDevice
        {
            Name = "NVIDIA GeForce RTX 3090 (Simulated)",
            DeviceType = GpuDeviceType.Gpu,
            Vendor = "NVIDIA",
            Version = "12.4",
            Driver = "535.0",
            GlobalMemoryBytes = 24 * 1024L * 1024 * 1024,
            LocalMemoryBytes = 96 * 1024,
            MaxAllocatableMemoryBytes = 24 * 1024L * 1024 * 1024,
            MaxComputeUnits = 82,
            MaxWorkGroupSize = 1024,
            MaxWorkItemDimensions = 3,
            MaxWorkItemSizes = [1024, 1024, 64],
            MaxClockFrequencyMhz = 2520.0,
            SupportsDoublePrecision = true,
            SupportsHalfPrecision = true,
            IsAvailable = true,
            ComputeCapabilityMajor = 8,
            ComputeCapabilityMinor = 6,
            WavefrontSize = 32
        };

        lock (_lockObject)
        {
            _devices.Clear(); // Clear any partially detected devices
            _devices.Add(device1);
        }
    }

    /// <summary>
    /// Source-generated log messages. Debug for allocation/selection, Error for failures.
    /// </summary>
    private static partial class Log
    {
        [LoggerMessage(EventId = 1001, Level = LogLevel.Debug,
            Message = "Selected GPU device {DeviceName} ({DeviceType}), performance score {Score:F2}")]
        public static partial void DeviceSelected(ILogger logger, string deviceName, string deviceType, double score);

        [LoggerMessage(EventId = 1002, Level = LogLevel.Debug,
            Message = "Allocated {Bytes} bytes on device {DeviceName}; total allocated {TotalAllocated} bytes")]
        public static partial void MemoryAllocated(ILogger logger, long bytes, string deviceName, long totalAllocated);

        [LoggerMessage(EventId = 1003, Level = LogLevel.Debug,
            Message = "Freed {Bytes} bytes on device {DeviceName}; total allocated {TotalAllocated} bytes")]
        public static partial void MemoryFreed(ILogger logger, long bytes, string deviceName, long totalAllocated);

        [LoggerMessage(EventId = 1004, Level = LogLevel.Error,
            Message = "GPU allocation of {Bytes} bytes on {DeviceName} failed with error code {ErrorCode}")]
        public static partial void AllocationFailed(ILogger logger, long bytes, string deviceName, int errorCode);

        [LoggerMessage(EventId = 1005, Level = LogLevel.Error,
            Message = "OpenCL call {Operation} failed with native code {NativeCode}")]
        public static partial void ClCallFailed(ILogger logger, string operation, int nativeCode);
    }
}
