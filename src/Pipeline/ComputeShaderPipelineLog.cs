#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace GpuImageProcessing.Pipeline;

/// <summary>
/// Structured log events emitted while kernel passes are prepared and dispatched, and while
/// the workgroup optimisation cache is consulted. Defined with <see cref="LoggerMessage"/> so that
/// no string formatting happens unless the level is enabled.
/// </summary>
internal static class ComputeShaderPipelineLog
{
    /// <summary>Length of the hex prefix used as the source hash in log output.</summary>
    internal const int SourceHashLength = 16;

    /// <summary>Event ids for pipeline pass events (1000-1099) and cache events (1100-1199).</summary>
    internal static class EventIds
    {
        /// <summary>A pass started its compile/dispatch phase.</summary>
        public static readonly EventId PassCompileStarted = new(1001, nameof(PassCompileStarted));

        /// <summary>A pass finished its compile/dispatch phase successfully.</summary>
        public static readonly EventId PassCompileCompleted = new(1002, nameof(PassCompileCompleted));

        /// <summary>A pass reported low occupancy (diagnostic).</summary>
        public static readonly EventId PassLowOccupancy = new(1003, nameof(PassLowOccupancy));

        /// <summary>A pass failed during compile/dispatch.</summary>
        public static readonly EventId PassFailed = new(1004, nameof(PassFailed));

        /// <summary>Workgroup optimisation cache hit.</summary>
        public static readonly EventId CacheHit = new(1101, nameof(CacheHit));

        /// <summary>Workgroup optimisation cache miss.</summary>
        public static readonly EventId CacheMiss = new(1102, nameof(CacheMiss));
    }

    private static readonly Action<ILogger, string, string, int, Exception?> _passCompileStarted =
        LoggerMessage.Define<string, string, int>(
            LogLevel.Debug,
            EventIds.PassCompileStarted,
            "Pass '{Kernel}' compile started: source {SourceHash} ({SourceLength} chars)");

    private static readonly Action<ILogger, string, double, string, Exception?> _passCompileCompleted =
        LoggerMessage.Define<string, double, string>(
            LogLevel.Information,
            EventIds.PassCompileCompleted,
            "Pass '{Kernel}' compile completed in {DurationMs:F1} ms: source {SourceHash}");

    private static readonly Action<ILogger, string, double, double, Exception?> _passLowOccupancy =
        LoggerMessage.Define<string, double, double>(
            LogLevel.Warning,
            EventIds.PassLowOccupancy,
            "Pass '{Kernel}' low occupancy {Occupancy:P0} (threshold {Threshold:P0})");

    private static readonly Action<ILogger, string, double, Exception?> _passFailed =
        LoggerMessage.Define<string, double>(
            LogLevel.Error,
            EventIds.PassFailed,
            "Pass '{Kernel}' failed after {DurationMs:F1} ms");

    private static readonly Action<ILogger, string, string, int, int, int, int, Exception?> _cacheHit =
        LoggerMessage.Define<string, string, int, int, int, int>(
            LogLevel.Debug,
            EventIds.CacheHit,
            "Cache HIT for device '{Device}' shader '{Hash}' size [{Width}x{Height}] -> [{X}x{Y}]");

    private static readonly Action<ILogger, string, string, int, int, int, int, Exception?> _cacheMiss =
        LoggerMessage.Define<string, string, int, int, int, int>(
            LogLevel.Debug,
            EventIds.CacheMiss,
            "Cache MISS for device '{Device}' shader '{Hash}' size [{Width}x{Height}] -> [{X}x{Y}]");

    /// <summary>Logs the start of a pass's compile/dispatch phase.</summary>
    public static void PassCompileStarted(ILogger logger, string kernel, string sourceHash, int sourceLength)
        => _passCompileStarted(logger, kernel, sourceHash, sourceLength, null);

    /// <summary>Logs successful completion of a pass with its duration and source hash.</summary>
    public static void PassCompileCompleted(ILogger logger, string kernel, double durationMs, string sourceHash)
        => _passCompileCompleted(logger, kernel, durationMs, sourceHash, null);

    /// <summary>Logs a low-occupancy diagnostic at Warning.</summary>
    public static void PassLowOccupancy(ILogger logger, string kernel, double occupancy, double threshold)
        => _passLowOccupancy(logger, kernel, occupancy, threshold, null);

    /// <summary>Logs a pass failure with its exception.</summary>
    public static void PassFailed(ILogger logger, string kernel, double durationMs, Exception exception)
        => _passFailed(logger, kernel, durationMs, exception);

    /// <summary>Logs a workgroup cache hit.</summary>
    public static void CacheHit(ILogger logger, string device, string shaderHash,
        int widthBucket, int heightBucket, int workgroupX, int workgroupY)
        => _cacheHit(logger, device, shaderHash, widthBucket, heightBucket, workgroupX, workgroupY, null);

    /// <summary>Logs a workgroup cache miss.</summary>
    public static void CacheMiss(ILogger logger, string device, string shaderHash,
        int widthBucket, int heightBucket, int workgroupX, int workgroupY)
        => _cacheMiss(logger, device, shaderHash, widthBucket, heightBucket, workgroupX, workgroupY, null);

    /// <summary>
    /// Computes a short, stable SHA-256 prefix of kernel source for log correlation.
    /// </summary>
    public static string ComputeSourceHash(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(source));
        return Convert.ToHexString(hash, 0, SourceHashLength / 2).ToLowerInvariant();
    }
}
