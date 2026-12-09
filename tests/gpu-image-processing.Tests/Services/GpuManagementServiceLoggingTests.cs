#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Linq;
using System.Reflection;
using FluentAssertions;
using GpuImageProcessing.Core;
using GpuImageProcessing.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GpuImageProcessing.Tests.Services;

/// <summary>
/// Verifies the logging emitted by <see cref="GpuManagementService"/> using a capturing logger.
/// </summary>
public class GpuManagementServiceLoggingTests
{
    private const int AllocatedEventId = 1002;
    private const int FreedEventId = 1003;
    private const int AllocationFailedEventId = 1004;
    private const int ClCallFailedEventId = 1005;
    private const int DeviceSelectedEventId = 1001;

    private static GpuManagementService CreateService(CapturingLogger<GpuManagementService> logger) =>
        new(logger);

    [Fact]
    public void Constructor_CapturingLogger_LogsDeviceInitializationAtInformation()
    {
        var logger = new CapturingLogger<GpuManagementService>();

        _ = CreateService(logger);

        logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Information && e.Message.Contains("Initializing GPU devices"));
    }

    [Fact]
    public void GetBestDevice_WithDevices_LogsSelectedDeviceAtDebug()
    {
        var logger = new CapturingLogger<GpuManagementService>();
        var sut = CreateService(logger);

        var selected = sut.GetBestDevice();

        selected.Should().NotBeNull();
        logger.Entries.Should().ContainSingle(e =>
                e.EventId.Id == DeviceSelectedEventId &&
                e.Level == LogLevel.Debug &&
                e.Message.Contains(selected!.Name))
            .Which.Message.Should().Contain("Selected GPU device");
    }

    [Fact]
    public void AllocateMemory_ValidRequest_LogsAllocationAtDebug()
    {
        var logger = new CapturingLogger<GpuManagementService>();
        var sut = CreateService(logger);
        var device = sut.GetAvailableDevices().First();

        var allocated = sut.AllocateMemory(1024, device.Id);

        allocated.Should().BeTrue();
        logger.Entries.Should().ContainSingle(e => e.EventId.Id == AllocatedEventId)
            .Which.Should().Match<CapturedLogEntry>(e =>
                e.Level == LogLevel.Debug &&
                e.Message == $"Allocated 1024 bytes on device {device.Name}; total allocated 1024 bytes");
    }

    [Fact]
    public void DeallocateMemory_AfterAllocation_LogsFreeAtDebug()
    {
        var logger = new CapturingLogger<GpuManagementService>();
        var sut = CreateService(logger);
        var device = sut.GetAvailableDevices().First();
        sut.AllocateMemory(2048, device.Id);

        sut.DeallocateMemory(2048, device.Id);

        logger.Entries.Should().ContainSingle(e => e.EventId.Id == FreedEventId)
            .Which.Should().Match<CapturedLogEntry>(e =>
                e.Level == LogLevel.Debug &&
                e.Message == $"Freed 2048 bytes on device {device.Name}; total allocated 0 bytes");
    }

    [Fact]
    public void AllocateMemory_InsufficientMemory_LogsErrorWithErrorCodeAndThrows()
    {
        var logger = new CapturingLogger<GpuManagementService>();
        var sut = CreateService(logger);
        var device = sut.GetAvailableDevices().First();

        var act = () => sut.AllocateMemory(long.MaxValue / 2, device.Id);

        act.Should().Throw<GpuException>()
            .Which.ErrorCode.Should().Be(AppConstants.ErrorCodes.InsufficientMemory);
        logger.Entries.Should().ContainSingle(e => e.EventId.Id == AllocationFailedEventId)
            .Which.Should().Match<CapturedLogEntry>(e =>
                e.Level == LogLevel.Error &&
                e.Message.Contains($"failed with error code {AppConstants.ErrorCodes.InsufficientMemory}"));
    }

    [Fact]
    public void AllocateMemory_UnknownDevice_LogsErrorWithDeviceNotAvailableCodeAndThrows()
    {
        var logger = new CapturingLogger<GpuManagementService>();
        var sut = CreateService(logger);

        var act = () => sut.AllocateMemory(64, Guid.NewGuid());

        act.Should().Throw<GpuException>()
            .Which.ErrorCode.Should().Be(AppConstants.ErrorCodes.DeviceNotAvailable);
        logger.Entries.Should().ContainSingle(e => e.EventId.Id == AllocationFailedEventId)
            .Which.Level.Should().Be(LogLevel.Error);
    }

    [Fact]
    public void CheckCl_NonZeroNativeCode_LogsErrorWithNativeCode()
    {
        var logger = new CapturingLogger<GpuManagementService>();
        var sut = CreateService(logger);
        // Constructor discovery may already log native failures on machines without OpenCL; assert on the delta only.
        var before = logger.Entries.Count;

        var returned = InvokeCheckCl(sut, -61, "GetDeviceInfo");

        returned.Should().Be(-61, "the native status must be passed through unchanged");
        logger.Entries.Skip(before).Should().ContainSingle(e => e.EventId.Id == ClCallFailedEventId)
            .Which.Should().Match<CapturedLogEntry>(e =>
                e.Level == LogLevel.Error &&
                e.Message == "OpenCL call GetDeviceInfo failed with native code -61");
    }

    [Fact]
    public void CheckCl_ClSuccess_LogsNothing()
    {
        var logger = new CapturingLogger<GpuManagementService>();
        var sut = CreateService(logger);
        var before = logger.Entries.Count;

        var returned = InvokeCheckCl(sut, 0, "GetDeviceInfo");

        returned.Should().Be(0);
        logger.Entries.Skip(before).Should().BeEmpty();
    }

    [Fact]
    public void Service_WithNullLogger_AllocatesAndFreesWithoutLogging()
    {
        var sut = new GpuManagementService(NullLogger<GpuManagementService>.Instance);
        var device = sut.GetAvailableDevices().First();

        var act = () =>
        {
            sut.AllocateMemory(512, device.Id);
            sut.DeallocateMemory(512, device.Id);
            sut.GetBestDevice();
        };

        act.Should().NotThrow();
    }

    /// <summary>
    /// <c>CheckCl</c> is private (no InternalsVisibleTo for the test assembly), so it is invoked via reflection.
    /// </summary>
    private static int InvokeCheckCl(GpuManagementService sut, int nativeCode, string operation)
    {
        var method = typeof(GpuManagementService).GetMethod("CheckCl",
            BindingFlags.NonPublic | BindingFlags.Instance);
        method.Should().NotBeNull("CheckCl is expected to exist on GpuManagementService");
        return (int)method!.Invoke(sut, new object[] { nativeCode, operation })!;
    }
}
