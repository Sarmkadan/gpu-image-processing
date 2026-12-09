#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using FluentAssertions;
using GpuImageProcessing.Fallback;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace GpuImageProcessing.IntegrationTests;

/// <summary>
/// End-to-end tests for a three-stage grayscale → Gaussian blur → threshold pipeline run on a
/// generated 512x512 RGB image. Every test runs on the CPU fallback path, which is also the
/// software path used in CI. The library has no OpenCL-backed execution for these stages, so
/// there is no GPU device to skip on; the tests never need one.
/// </summary>
public sealed class EndToEndPipelineTests
{
    private const int Size = 512;

    // Error bound, in 0..255 units, for the grayscale and blur stages against the
    // double-precision reference. Grayscale truncation and weight rounding contribute under
    // 2 LSB and the blur's byte rounding adds at most 1 LSB, so 4 LSB leaves margin.
    // Pixels whose reference luma lies within this band of the threshold may legitimately
    // land on either side of it.
    private const double ThresholdBandLsb = 4.0;

    // Per-pixel bound for the grayscale → blur output (byte values) against the reference.
    // The measured worst case for the correct pipeline is 1.6 LSB (grayscale weights and
    // truncation, then the blur's byte rounding). 2.5 LSB leaves margin for platform float
    // differences while still rejecting a sigma of 2.0 in place of 1.4 (about 3.1 LSB).
    private const double BlurToleranceLsb = 2.5;

    // The library threshold compares against (byte)(0.5 * 255) = 127 on a rounded byte, so the
    // reference cut-off is the exact midpoint 127.5.
    private const double ThresholdLimit = PipelineStages.ThresholdValue * 255.0;

    private const int LifecycleIterations = 50;
    private const long MaxManagedHeapGrowthBytes = 16L * 1024 * 1024;

    [Fact]
    public async Task ThreeStagePipeline_512x512Image_MatchesCpuReferencePerPixel()
    {
        var input = TestImages.CreateGradientWithChecker(Size, Size);
        var builder = PipelineStages.Create(NewProcessor(), Size, Size);

        var actual = await builder.ExecuteAsync(input);

        var luma = ReferenceCpu.Luma(input, Size, Size);
        var blurred = ReferenceCpu.GaussianBlur(luma, Size, Size, PipelineStages.GaussianSize, PipelineStages.GaussianSigma);
        AssertThresholdMatchesReference(actual, blurred);
    }

    [Fact]
    public async Task GrayscaleBlurStages_512x512Image_MatchBlurReferencePerPixel()
    {
        var input = TestImages.CreateGradientWithChecker(Size, Size);
        var builder = PipelineStages.CreateGrayscaleBlur(NewProcessor(), Size, Size);

        var actual = await builder.ExecuteAsync(input);

        var luma = ReferenceCpu.Luma(input, Size, Size);
        var blurred = ReferenceCpu.GaussianBlur(luma, Size, Size, PipelineStages.GaussianSize, PipelineStages.GaussianSigma);
        int pixelCount = Size * Size;
        actual.Should().HaveCount(pixelCount * PipelineStages.Channels);

        double maxError = 0;
        int maxIndex = 0;
        for (int p = 0; p < pixelCount; p++)
        {
            for (int c = 0; c < PipelineStages.Channels; c++)
            {
                double error = Math.Abs(actual[p * PipelineStages.Channels + c] - blurred[p]);
                if (error > maxError)
                {
                    maxError = error;
                    maxIndex = p;
                }
            }
        }

        maxError.Should().BeLessThanOrEqualTo(BlurToleranceLsb,
            $"blur output must be within {BlurToleranceLsb} LSB of the reference; worst pixel is ({maxIndex % Size},{maxIndex / Size})");
    }

    [Fact]
    public async Task ThreeStagePipeline_SameContextRunTwice_ProducesIdenticalBytes()
    {
        var input = TestImages.CreateGradientWithChecker(Size, Size);
        var processor = NewProcessor();
        var builder = PipelineStages.Create(processor, Size, Size);

        var first = await builder.ExecuteAsync(input);
        var second = await builder.ExecuteAsync(input);

        second.Should().Equal(first, "the stages are pure functions of their input");
    }

    [Fact]
    public async Task ThreeStagePipeline_RepeatedLifecycle_NoExceptionAndNoManagedMemoryGrowth()
    {
        var input = TestImages.CreateGradientWithChecker(Size, Size);

        // Warm up so JIT compilation and one-time allocations are excluded from the baseline.
        await RunLifecycleAsync(input);
        long baseline = MeasureManagedHeapBytes();

        for (int i = 0; i < LifecycleIterations; i++)
        {
            await RunLifecycleAsync(input);
        }

        long growth = MeasureManagedHeapBytes() - baseline;
        growth.Should().BeLessThan(MaxManagedHeapGrowthBytes,
            $"{LifecycleIterations} create/execute/release cycles must not retain buffers");
    }

    [Fact]
    public async Task ThreeStagePipeline_Output_ContainsBothThresholdLevels()
    {
        var input = TestImages.CreateGradientWithChecker(Size, Size);

        var actual = await PipelineStages.Create(NewProcessor(), Size, Size).ExecuteAsync(input);

        // Guards against a vacuous pass where the pipeline returns a constant image.
        actual.Should().Contain((byte)0);
        actual.Should().Contain((byte)255);
    }

    private static CpuImageProcessor NewProcessor() =>
        new(NullLogger<CpuImageProcessor>.Instance);

    private static async Task RunLifecycleAsync(byte[] input)
    {
        // PipelineBuilder holds no unmanaged resources and is not IDisposable, so releasing a
        // pipeline means dropping its references. The processor and stage objects go out of
        // scope here, and the heap check below verifies that nothing is retained.
        var builder = PipelineStages.Create(NewProcessor(), Size, Size);
        var output = await builder.ExecuteAsync(input);
        output.Should().HaveCount(input.Length);
    }

    private static long MeasureManagedHeapBytes()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return GC.GetTotalMemory(forceFullCollection: true);
    }

    private static void AssertThresholdMatchesReference(byte[] actual, double[] preThreshold)
    {
        int pixelCount = Size * Size;
        actual.Should().HaveCount(pixelCount * PipelineStages.Channels);

        int mismatchCount = 0;
        var samples = new List<string>();
        for (int p = 0; p < pixelCount; p++)
        {
            double value = preThreshold[p];
            if (Math.Abs(value - ThresholdLimit) <= ThresholdBandLsb)
            {
                continue;
            }

            byte expected = value >= ThresholdLimit ? (byte)255 : (byte)0;
            for (int c = 0; c < PipelineStages.Channels; c++)
            {
                byte got = actual[p * PipelineStages.Channels + c];
                if (got == expected)
                {
                    continue;
                }

                mismatchCount++;
                if (samples.Count < 5)
                {
                    samples.Add($"pixel ({p % Size},{p / Size}) channel {c}: expected {expected}, got {got} (reference {value:F2})");
                }
            }
        }

        mismatchCount.Should().Be(0,
            "every pixel outside the ±{0} LSB threshold band must match the reference. First mismatches: {1}",
            ThresholdBandLsb, string.Join("; ", samples));
    }
}
