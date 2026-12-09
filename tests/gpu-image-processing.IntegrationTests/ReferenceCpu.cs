#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace GpuImageProcessing.IntegrationTests;

/// <summary>
/// Independent double-precision CPU reference for the end-to-end pipeline. It deliberately
/// does not call the library's filter code or <see cref="Core.ConvolutionKernel"/>: the
/// Gaussian weights are computed directly from the formula, and no intermediate is rounded
/// to bytes, so the result is the exact mathematical answer the pipeline approximates.
/// </summary>
public static class ReferenceCpu
{
    /// <summary>
    /// Computes BT.601 luma per pixel as <c>0.299 R + 0.587 G + 0.114 B</c>, without rounding.
    /// </summary>
    /// <param name="rgb">Interleaved RGB bytes, length <c>width * height * 3</c>.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <returns>One luma value per pixel in the range 0.0 to 255.0, row-major.</returns>
    public static double[] Luma(byte[] rgb, int width, int height)
    {
        var luma = new double[width * height];
        for (int i = 0; i < luma.Length; i++)
        {
            luma[i] = rgb[i * 3] * 0.299 + rgb[i * 3 + 1] * 0.587 + rgb[i * 3 + 2] * 0.114;
        }
        return luma;
    }

    /// <summary>
    /// Applies a normalized 2D Gaussian blur with replicated (clamped) edges.
    /// </summary>
    /// <param name="src">Single-channel values, row-major, length <c>width * height</c>.</param>
    /// <param name="width">Image width in pixels.</param>
    /// <param name="height">Image height in pixels.</param>
    /// <param name="size">Odd kernel side length (for example 5).</param>
    /// <param name="sigma">Gaussian standard deviation in pixels (must be positive).</param>
    /// <returns>Blurred values in the same units as <paramref name="src"/>, without rounding.</returns>
    public static double[] GaussianBlur(double[] src, int width, int height, int size, double sigma)
    {
        int r = size / 2;
        var weights = new double[size * size];
        double sum = 0;
        for (int dy = -r; dy <= r; dy++)
        {
            for (int dx = -r; dx <= r; dx++)
            {
                double w = Math.Exp(-(dx * dx + dy * dy) / (2.0 * sigma * sigma));
                weights[(dy + r) * size + (dx + r)] = w;
                sum += w;
            }
        }
        for (int i = 0; i < weights.Length; i++)
        {
            weights[i] /= sum;
        }

        var dst = new double[src.Length];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                double acc = 0;
                for (int dy = -r; dy <= r; dy++)
                {
                    int sy = Math.Clamp(y + dy, 0, height - 1);
                    for (int dx = -r; dx <= r; dx++)
                    {
                        int sx = Math.Clamp(x + dx, 0, width - 1);
                        acc += src[sy * width + sx] * weights[(dy + r) * size + (dx + r)];
                    }
                }
                dst[y * width + x] = acc;
            }
        }
        return dst;
    }
}
