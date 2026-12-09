#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using GpuImageProcessing.Configuration;
using GpuImageProcessing.Domain;
using GpuImageProcessing.Pipeline;
using GpuImageProcessing.Services;
using GpuImageProcessing.Tests.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace GpuImageProcessing.Tests.Pipeline;

/// <summary>
/// Verifies the structured log events emitted by <see cref="ComputeShaderPipeline"/> during pass
/// dispatch and by <see cref="WorkgroupOptimizationCache"/> on cache hits and misses.
/// </summary>
public class ComputeShaderPipelineLoggingTests
{
    private const int PassCompileStartedId = 1001;
    private const int PassCompileCompletedId = 1002;
    private const int PassLowOccupancyId = 1003;
    private const int CacheHitId = 1101;
    private const int CacheMissId = 1102;

    private readonly Guid _deviceId = Guid.NewGuid();
    private readonly GpuDevice _device;
    private readonly Mock<IWorkgroupOptimizer> _optimizer = new();
    private readonly Mock<GpuManagementService> _gpu = new(Mock.Of<ILogger<GpuManagementService>>());
    private readonly Mock<PerformanceMonitoringService> _perf = new();

    public ComputeShaderPipelineLoggingTests()
    {
        _device = new GpuDevice { Id = _deviceId, Name = "Log GPU", IsAvailable = true };
        _gpu.Setup(g => g.GetDeviceById(_deviceId)).Returns(_device);
        _gpu.Setup(g => g.AllocateMemory(It.IsAny<long>(), _deviceId)).Returns(true);
    }

    private ComputeShaderPipeline CreatePipeline(CapturingLogger<ComputeShaderPipeline> logger,
        ComputeShaderPipelineOptions? options = null) => new(
            _optimizer.Object, _gpu.Object, _perf.Object,
            options ?? new ComputeShaderPipelineOptions(), logger);

    private void SetOccupancy(double occupancy) =>
        _optimizer.Setup(o => o.Compute(It.IsAny<GpuDevice>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<int>(), It.IsAny<WorkgroupOptimizationStrategy>()))
            .Returns(new WorkgroupConfiguration { WorkgroupSizeX = 16, WorkgroupSizeY = 16, EstimatedOccupancy = occupancy });

    [Fact]
    public async Task ExecuteAsync_SuccessfulPass_LogsCompileStartAndCompletionWithHashAndDuration()
    {
        SetOccupancy(0.9);
        var logger = new CapturingLogger<ComputeShaderPipeline>();
        const string source = "__kernel void blur() {}";
        var pass = new ComputeShaderPass("blur", source);

        var result = await CreatePipeline(logger).ExecuteAsync(new[] { pass }, _deviceId);

        result.Succeeded.Should().BeTrue();
        var started = logger.Entries.Should().ContainSingle(e => e.EventId.Id == PassCompileStartedId).Which;
        started.Level.Should().Be(LogLevel.Debug);
        started.Message.Should().Contain("'blur'").And.Contain($"({source.Length} chars)");

        var completed = logger.Entries.Should().ContainSingle(e => e.EventId.Id == PassCompileCompletedId).Which;
        completed.Level.Should().Be(LogLevel.Information);
        completed.Message.Should().StartWith("Pass 'blur' compile completed in ")
            .And.Contain(" ms: source ");

        // The same hash must be reported at start and end so the two events can be correlated.
        var startHash = started.Message.Split("source ", 2)[1].Split(' ')[0];
        var endHash = completed.Message.Split("source ", 2)[1];
        endHash.Should().Be(startHash);
        startHash.Should().HaveLength(16);

        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ExecuteAsync_SameSource_ProducesSameHashAndDifferentSourceProducesDifferentHash()
    {
        SetOccupancy(0.9);
        var logger = new CapturingLogger<ComputeShaderPipeline>();
        var pipeline = CreatePipeline(logger);

        await pipeline.ExecuteAsync(new[] { new ComputeShaderPass("a", "same") }, _deviceId);
        await pipeline.ExecuteAsync(new[] { new ComputeShaderPass("b", "same") }, _deviceId);
        await pipeline.ExecuteAsync(new[] { new ComputeShaderPass("c", "other") }, _deviceId);

        var hashes = logger.Entries
            .Where(e => e.EventId.Id == PassCompileStartedId)
            .Select(e => e.Message.Split("source ", 2)[1].Split(' ')[0])
            .ToList();

        hashes.Should().HaveCount(3);
        hashes[0].Should().Be(hashes[1]);
        hashes[2].Should().NotBe(hashes[0]);
    }

    [Fact]
    public async Task ExecuteAsync_LowOccupancyWithProfiling_LogsWarning()
    {
        SetOccupancy(0.05);
        var logger = new CapturingLogger<ComputeShaderPipeline>();
        var options = new ComputeShaderPipelineOptions { EnableProfiling = true, OccupancyWarningThreshold = 0.3 };

        await CreatePipeline(logger, options).ExecuteAsync(new[] { new ComputeShaderPass("sharpen", "src") }, _deviceId);

        var warning = logger.Entries.Should().ContainSingle(e => e.EventId.Id == PassLowOccupancyId).Which;
        warning.Level.Should().Be(LogLevel.Warning);
        warning.Message.Should().StartWith("Pass 'sharpen' low occupancy ")
            .And.Contain("(threshold ");
    }

    [Fact]
    public async Task ExecuteAsync_LowOccupancyWithoutProfiling_DoesNotLogWarning()
    {
        SetOccupancy(0.05);
        var logger = new CapturingLogger<ComputeShaderPipeline>();

        await CreatePipeline(logger).ExecuteAsync(new[] { new ComputeShaderPass("sharpen", "src") }, _deviceId);

        logger.Entries.Should().NotContain(e => e.EventId.Id == PassLowOccupancyId);
    }

    [Fact]
    public void Cache_FirstLookupLogsMissThenHitWithDeviceAndWorkgroup()
    {
        var logger = new CapturingLogger<WorkgroupOptimizationCache>();
        using var cache = new WorkgroupOptimizationCache(logger, enableDiskCache: false);
        var config = new WorkgroupConfiguration { WorkgroupSizeX = 8, WorkgroupSizeY = 4, EstimatedOccupancy = 0.5 };
        int computeCalls = 0;

        WorkgroupConfiguration Compute()
        {
            computeCalls++;
            return config;
        }

        cache.GetOrAdd(_device, "kernel", 100, 50, 0, WorkgroupOptimizationStrategy.Balanced, Compute);
        cache.GetOrAdd(_device, "kernel", 100, 50, 0, WorkgroupOptimizationStrategy.Balanced, Compute);

        computeCalls.Should().Be(1);

        var miss = logger.Entries.Should().ContainSingle(e => e.EventId.Id == CacheMissId).Which;
        miss.Level.Should().Be(LogLevel.Debug);
        miss.Message.Should().StartWith("Cache MISS for device 'Log GPU' shader '")
            .And.Contain("size [128x64] -> [8x4]");

        var hit = logger.Entries.Should().ContainSingle(e => e.EventId.Id == CacheHitId).Which;
        hit.Level.Should().Be(LogLevel.Debug);
        hit.Message.Should().StartWith("Cache HIT for device 'Log GPU' shader '")
            .And.Contain("size [128x64] -> [8x4]");
    }

    [Fact]
    public void Cache_DifferentKernelSource_LogsMissAgain()
    {
        var logger = new CapturingLogger<WorkgroupOptimizationCache>();
        using var cache = new WorkgroupOptimizationCache(logger, enableDiskCache: false);
        var config = new WorkgroupConfiguration { WorkgroupSizeX = 8, WorkgroupSizeY = 8, EstimatedOccupancy = 0.5 };

        cache.GetOrAdd(_device, "kernel-a", 64, 64, 0, WorkgroupOptimizationStrategy.Balanced, () => config);
        cache.GetOrAdd(_device, "kernel-b", 64, 64, 0, WorkgroupOptimizationStrategy.Balanced, () => config);

        logger.Entries.Count(e => e.EventId.Id == CacheMissId).Should().Be(2);
        logger.Entries.Should().NotContain(e => e.EventId.Id == CacheHitId);
    }
}
