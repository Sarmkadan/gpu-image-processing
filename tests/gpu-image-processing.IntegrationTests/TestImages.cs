#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace GpuImageProcessing.IntegrationTests;

/// <summary>
/// Generates deterministic RGB test images so the end-to-end tests need no fixture files.
/// </summary>
public static class TestImages
{
    /// <summary>
    /// Creates an interleaved 8-bit RGB image: red ramps left to right, green ramps top to
    /// bottom, and blue alternates between 0 and 255 in 16-pixel blocks. The mix puts
    /// luma on both sides of the mid-grey threshold.
    /// </summary>
    /// <param name="width">Image width in pixels (at least 2).</param>
    /// <param name="height">Image height in pixels (at least 2).</param>
    /// <returns>Pixel bytes, length <c>width * height * 3</c>, row-major, RGB order.</returns>
    public static byte[] CreateGradientWithChecker(int width, int height)
    {
        var pixels = new byte[width * height * 3];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int p = (y * width + x) * 3;
                pixels[p] = (byte)(x * 255 / (width - 1));
                pixels[p + 1] = (byte)(y * 255 / (height - 1));
                pixels[p + 2] = ((x / 16 + y / 16) & 1) == 0 ? (byte)0 : (byte)255;
            }
        }
        return pixels;
    }
}
