namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>One model output, dequantized to float, independent of the runtime that produced it
/// (TFLite, HailoRT, RKNN). <see cref="Shape"/> is the runtime's own dims (e.g. <c>[1, 10, 4]</c>).</summary>
public sealed record RawTensor(string Name, int[] Shape, float[] Data)
{
    public int ElementCount => Data.Length;
}

/// <summary>The element type of a model's input or output tensor.</summary>
public enum TensorElementType
{
    UInt8,
    Int8,
    Float32,
    Int32,
    Int16,
    Float16,
}

/// <summary>Affine quantization of a tensor: <c>real = Scale * (q - ZeroPoint)</c>. A tensor with
/// <see cref="Scale"/> 0 is not quantized (float).</summary>
public readonly record struct QuantParams(float Scale, int ZeroPoint)
{
    public bool IsQuantized => Scale != 0;

    public float Dequantize(int q) => IsQuantized ? Scale * (q - ZeroPoint) : q;

    public int Quantize(float real, int min, int max) =>
        Math.Clamp((int)MathF.Round(real / Scale) + ZeroPoint, min, max);

    /// <summary>Dequantizes a uint8 buffer into floats.</summary>
    public void Dequantize(ReadOnlySpan<byte> source, Span<float> destination)
    {
        for (var i = 0; i < source.Length; i++) destination[i] = IsQuantized ? Scale * (source[i] - ZeroPoint) : source[i];
    }

    /// <summary>Dequantizes an int8 buffer into floats.</summary>
    public void Dequantize(ReadOnlySpan<sbyte> source, Span<float> destination)
    {
        for (var i = 0; i < source.Length; i++) destination[i] = IsQuantized ? Scale * (source[i] - ZeroPoint) : source[i];
    }
}

/// <summary>
/// Packs the pipeline's network-sized BGRA frame (<c>W*H*4</c>, see IDetectionEngine) into what an
/// accelerator model takes: interleaved (NHWC) 3-channel pixels, RGB or BGR, as uint8, int8 or float.
/// Pure and allocation-free given a destination; unit-tested directly.
/// </summary>
public static class TensorPacking
{
    /// <summary>BGRA to 3-channel uint8, 0-255 as is (the usual Edge TPU / Hailo / RKNN input).</summary>
    public static void BgraToU8(ReadOnlySpan<byte> bgra, Span<byte> destination, bool rgb)
    {
        var pixels = bgra.Length / 4;
        if (destination.Length < pixels * 3) throw new ArgumentException("Destination is too small.", nameof(destination));
        for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
        {
            if (rgb)
            {
                destination[d] = bgra[s + 2];
                destination[d + 1] = bgra[s + 1];
                destination[d + 2] = bgra[s];
            }
            else
            {
                destination[d] = bgra[s];
                destination[d + 1] = bgra[s + 1];
                destination[d + 2] = bgra[s + 2];
            }
        }
    }

    /// <summary>BGRA to 3-channel int8, through the input's quantization. The real value fed in is the
    /// pixel scaled to 0-1 when the quantization spans about that range (scale near 1/255, the common
    /// int8 export), else the raw 0-255 pixel.</summary>
    public static void BgraToI8(ReadOnlySpan<byte> bgra, Span<sbyte> destination, bool rgb, QuantParams quant)
    {
        var pixels = bgra.Length / 4;
        if (destination.Length < pixels * 3) throw new ArgumentException("Destination is too small.", nameof(destination));
        var unitRange = UnitRange(quant);
        // 256 possible pixel values: quantize each once.
        Span<sbyte> lut = stackalloc sbyte[256];
        for (var v = 0; v < 256; v++)
            lut[v] = (sbyte)(quant.IsQuantized ? quant.Quantize(unitRange ? v / 255f : v, sbyte.MinValue, sbyte.MaxValue) : v - 128);
        for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
        {
            destination[d] = lut[rgb ? bgra[s + 2] : bgra[s]];
            destination[d + 1] = lut[bgra[s + 1]];
            destination[d + 2] = lut[rgb ? bgra[s] : bgra[s + 2]];
        }
    }

    /// <summary>BGRA to 3-channel float, divided by 255 when <paramref name="normalize"/>.</summary>
    public static void BgraToF32(ReadOnlySpan<byte> bgra, Span<float> destination, bool rgb, bool normalize)
    {
        var pixels = bgra.Length / 4;
        if (destination.Length < pixels * 3) throw new ArgumentException("Destination is too small.", nameof(destination));
        var k = normalize ? 1f / 255f : 1f;
        for (int p = 0, s = 0, d = 0; p < pixels; p++, s += 4, d += 3)
        {
            destination[d] = (rgb ? bgra[s + 2] : bgra[s]) * k;
            destination[d + 1] = bgra[s + 1] * k;
            destination[d + 2] = (rgb ? bgra[s] : bgra[s + 2]) * k;
        }
    }

    /// <summary>Whether an input's quantization expects 0-1 values (scale about 1/255) rather than 0-255.</summary>
    internal static bool UnitRange(QuantParams quant) => quant.IsQuantized && quant.Scale < 1f / 64f;
}
