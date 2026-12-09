#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using GpuImageProcessing.Core;
using GpuImageProcessing.Domain;
using GpuImageProcessing.Fallback;
using Microsoft.Extensions.Logging.Abstractions;

namespace GpuImageProcessing.IntegrationTests;

/// <summary>
/// Builds the three-stage grayscale → Gaussian blur → threshold pipeline under test.
/// Grayscale and threshold run through the public <see cref="CpuImageProcessor"/> API. The
/// blur runs the <see cref="ConvolutionKernel"/> from <see cref="ConvolutionKernel.CreateGaussian"/>,
/// because the CPU backend's GaussianBlur is a box blur and does not consume ConvolutionKernel.
/// </summary>
public static class PipelineStages
{
    /// <summary>Threshold as a fraction of full scale, passed as the <c>thresholdValue</c> parameter.</summary>
    public const float ThresholdValue = 0.5f;

    /// <summary>Gaussian kernel side length in pixels (odd).</summary>
    public const int GaussianSize = 5;

    /// <summary>Gaussian standard deviation in pixels.</summary>
    public const float GaussianSigma = 1.4f;

    /// <summary>Channels per pixel for the RGB pipeline.</summary>
    public const int Channels = 3;

    /// <summary>
    /// Creates a pipeline builder with the three stages wired in order. Each call builds fresh
    /// stage objects; the returned builder is ready for <see cref="PipelineBuilder.ExecuteAsync"/>.
    /// </summary>
    /// <param name="processor">CPU processor that runs the grayscale and threshold stages.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>A builder whose stages expect RGB bytes of size <c>width * height * 3</c>.</returns>
    public static PipelineBuilder Create(CpuImageProcessor processor, int width, int height) =>
        new PipelineBuilder(NullLogger<PipelineBuilder>.Instance)
            .AddStage("grayscale", GrayscaleStage(processor, width, height))
            .AddStage("gaussian-blur", GaussianBlurStage(width, height))
            .AddStage("threshold", ThresholdStage(processor, width, height));

    /// <summary>
    /// Creates a builder with only the grayscale and Gaussian blur stages, so the blur output can
    /// be checked directly before thresholding hides its differences.
    /// </summary>
    /// <param name="processor">CPU processor that runs the grayscale stage.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>A builder producing blurred RGB bytes of size <c>width * height * 3</c>.</returns>
    public static PipelineBuilder CreateGrayscaleBlur(CpuImageProcessor processor, int width, int height) =>
        new PipelineBuilder(NullLogger<PipelineBuilder>.Instance)
            .AddStage("grayscale", GrayscaleStage(processor, width, height))
            .AddStage("gaussian-blur", GaussianBlurStage(width, height));

    /// <summary>Creates the grayscale stage, which calls <see cref="CpuImageProcessor.ToGrayscale"/>.</summary>
    public static Func<byte[], CancellationToken, Task<byte[]>> GrayscaleStage(CpuImageProcessor processor, int width, int height) =>
        (pixels, _) => Task.FromResult(Grayscale(processor, pixels, width, height));

    /// <summary>Creates the Gaussian blur stage, which convolves with a <see cref="ConvolutionKernel"/>.</summary>
    public static Func<byte[], CancellationToken, Task<byte[]>> GaussianBlurStage(int width, int height)
    {
        var kernel = ConvolutionKernel.CreateGaussian(
            NullLogger<ConvolutionKernel>.Instance, GaussianSize, GaussianSigma);
        return (pixels, _) => Task.FromResult(ConvolveWithKernel(pixels, width, height, Channels, kernel));
    }

    /// <summary>Creates the threshold stage, which calls <see cref="CpuImageProcessor.ApplyFilterAsync"/>.</summary>
    public static Func<byte[], CancellationToken, Task<byte[]>> ThresholdStage(CpuImageProcessor processor, int width, int height)
    {
        var thresholdConfig = new FilterConfiguration
        {
            Name = "threshold",
            FilterType = FilterType.Threshold,
            Parameters = { ["thresholdValue"] = ThresholdValue }
        };
        return (pixels, ct) => ThresholdAsync(processor, pixels, width, height, thresholdConfig, ct);
    }

    private static byte[] Grayscale(CpuImageProcessor processor, byte[] pixels, int width, int height)
    {
        var image = NewImage(pixels, width, height);
        return processor.ToGrayscale(image).PixelData
            ?? throw new InvalidOperationException("CPU grayscale returned no pixel data.");
    }

    private static async Task<byte[]> ThresholdAsync(
        CpuImageProcessor processor, byte[] pixels, int width, int height,
        FilterConfiguration config, CancellationToken ct)
    {
        var image = NewImage(pixels, width, height);
        var result = await processor.ApplyFilterAsync(image, config, ct).ConfigureAwait(false);
        return result.PixelData
            ?? throw new InvalidOperationException("CPU threshold returned no pixel data.");
    }

    private static Image NewImage(byte[] pixels, int width, int height) =>
        new(width, height, Channels) { BitsPerPixel = Channels * 8, PixelData = pixels };

    /// <summary>
    /// Convolves each channel with the kernel's coefficients, divides by its divisor, adds its bias,
    /// and clamps the result to 0..255. Out-of-range neighbours are replicated from the nearest edge.
    /// </summary>
    private static byte[] ConvolveWithKernel(byte[] src, int width, int height, int channels, ConvolutionKernel kernel)
    {
        float[] coeff = kernel.ToFlatArray();
        int kw = kernel.Width;
        int kh = kernel.Height;
        int rx = kw / 2;
        int ry = kh / 2;
        float divisor = kernel.Divisor;
        float bias = kernel.Bias;

        var dst = new byte[src.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < channels; c++)
                {
                    float acc = 0f;
                    for (int ky = 0; ky < kh; ky++)
                    {
                        int sy = Math.Clamp(y + ky - ry, 0, height - 1);
                        for (int kx = 0; kx < kw; kx++)
                        {
                            int sx = Math.Clamp(x + kx - rx, 0, width - 1);
                            acc += src[(sy * width + sx) * channels + c] * coeff[ky * kw + kx];
                        }
                    }
                    float v = acc / divisor + bias;
                    dst[(y * width + x) * channels + c] = (byte)Math.Clamp((int)MathF.Round(v), 0, 255);
                }
            }
        }
        return dst;
    }
}
