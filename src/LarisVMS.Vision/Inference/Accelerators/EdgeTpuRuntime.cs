using System.Runtime.InteropServices;
using System.Text;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>
/// The TensorFlow Lite C API (<c>libtensorflowlite_c</c>, shipped with the node in
/// <c>onnxruntime-backends/tflite</c>, or installed system-wide), bound by function pointer so a
/// missing library is a clear error at engine build rather than a crash at startup.
/// </summary>
internal static unsafe class TfLiteNative
{
    public const string LibraryName = "libtensorflowlite_c.so";
    public const int Ok = 0;

    // TfLiteType values used here.
    public const int TypeFloat32 = 1, TypeInt32 = 2, TypeUInt8 = 3, TypeInt64 = 4, TypeInt16 = 7, TypeInt8 = 9;

    [StructLayout(LayoutKind.Sequential)]
    public struct QuantizationParams { public float Scale; public int ZeroPoint; }

    private static nint _library;
    public static delegate* unmanaged[Cdecl]<byte*, nint> ModelCreateFromFile;
    public static delegate* unmanaged[Cdecl]<nint, void> ModelDelete;
    public static delegate* unmanaged[Cdecl]<nint> OptionsCreate;
    public static delegate* unmanaged[Cdecl]<nint, void> OptionsDelete;
    public static delegate* unmanaged[Cdecl]<nint, int, void> OptionsSetNumThreads;
    public static delegate* unmanaged[Cdecl]<nint, nint, void> OptionsAddDelegate;
    public static delegate* unmanaged[Cdecl]<nint, nint, nint> InterpreterCreate;
    public static delegate* unmanaged[Cdecl]<nint, void> InterpreterDelete;
    public static delegate* unmanaged[Cdecl]<nint, int> AllocateTensors;
    public static delegate* unmanaged[Cdecl]<nint, int> Invoke;
    public static delegate* unmanaged[Cdecl]<nint, int> InputCount;
    public static delegate* unmanaged[Cdecl]<nint, int, nint> InputTensor;
    public static delegate* unmanaged[Cdecl]<nint, int> OutputCount;
    public static delegate* unmanaged[Cdecl]<nint, int, nint> OutputTensor;
    public static delegate* unmanaged[Cdecl]<nint, int> TensorType;
    public static delegate* unmanaged[Cdecl]<nint, int> TensorNumDims;
    public static delegate* unmanaged[Cdecl]<nint, int, int> TensorDim;
    public static delegate* unmanaged[Cdecl]<nint, nuint> TensorByteSize;
    public static delegate* unmanaged[Cdecl]<nint, byte*> TensorName;
    public static delegate* unmanaged[Cdecl]<nint, QuantizationParams> TensorQuantization;
    public static delegate* unmanaged[Cdecl]<nint, void*, nuint, int> TensorCopyFromBuffer;
    public static delegate* unmanaged[Cdecl]<nint, void*, nuint, int> TensorCopyToBuffer;

    private static readonly Lock Gate = new();

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_library != 0) return;
            var lib = NativeRuntimeLoader.Load(
                [LibraryName, "libtensorflowlite_c.so.2", "tensorflowlite_c"],
                NativeRuntimeLoader.BundledFolder("tflite"),
                "It ships with the LarisVMS node package for Linux x64 (onnxruntime-backends/tflite); reinstall the node, " +
                "or build it with tools/build-tflite-c.sh.");
            nint E(string symbol) => NativeRuntimeLoader.Export(lib, LibraryName, symbol);
            ModelCreateFromFile = (delegate* unmanaged[Cdecl]<byte*, nint>)E("TfLiteModelCreateFromFile");
            ModelDelete = (delegate* unmanaged[Cdecl]<nint, void>)E("TfLiteModelDelete");
            OptionsCreate = (delegate* unmanaged[Cdecl]<nint>)E("TfLiteInterpreterOptionsCreate");
            OptionsDelete = (delegate* unmanaged[Cdecl]<nint, void>)E("TfLiteInterpreterOptionsDelete");
            OptionsSetNumThreads = (delegate* unmanaged[Cdecl]<nint, int, void>)E("TfLiteInterpreterOptionsSetNumThreads");
            OptionsAddDelegate = (delegate* unmanaged[Cdecl]<nint, nint, void>)E("TfLiteInterpreterOptionsAddDelegate");
            InterpreterCreate = (delegate* unmanaged[Cdecl]<nint, nint, nint>)E("TfLiteInterpreterCreate");
            InterpreterDelete = (delegate* unmanaged[Cdecl]<nint, void>)E("TfLiteInterpreterDelete");
            AllocateTensors = (delegate* unmanaged[Cdecl]<nint, int>)E("TfLiteInterpreterAllocateTensors");
            Invoke = (delegate* unmanaged[Cdecl]<nint, int>)E("TfLiteInterpreterInvoke");
            InputCount = (delegate* unmanaged[Cdecl]<nint, int>)E("TfLiteInterpreterGetInputTensorCount");
            InputTensor = (delegate* unmanaged[Cdecl]<nint, int, nint>)E("TfLiteInterpreterGetInputTensor");
            OutputCount = (delegate* unmanaged[Cdecl]<nint, int>)E("TfLiteInterpreterGetOutputTensorCount");
            OutputTensor = (delegate* unmanaged[Cdecl]<nint, int, nint>)E("TfLiteInterpreterGetOutputTensor");
            TensorType = (delegate* unmanaged[Cdecl]<nint, int>)E("TfLiteTensorType");
            TensorNumDims = (delegate* unmanaged[Cdecl]<nint, int>)E("TfLiteTensorNumDims");
            TensorDim = (delegate* unmanaged[Cdecl]<nint, int, int>)E("TfLiteTensorDim");
            TensorByteSize = (delegate* unmanaged[Cdecl]<nint, nuint>)E("TfLiteTensorByteSize");
            TensorName = (delegate* unmanaged[Cdecl]<nint, byte*>)E("TfLiteTensorName");
            TensorQuantization = (delegate* unmanaged[Cdecl]<nint, QuantizationParams>)E("TfLiteTensorQuantizationParams");
            TensorCopyFromBuffer = (delegate* unmanaged[Cdecl]<nint, void*, nuint, int>)E("TfLiteTensorCopyFromBuffer");
            TensorCopyToBuffer = (delegate* unmanaged[Cdecl]<nint, void*, nuint, int>)E("TfLiteTensorCopyToBuffer");
            _library = lib;
        }
    }

    public static int[] Dims(nint tensor)
    {
        var n = TensorNumDims(tensor);
        var dims = new int[n];
        for (var i = 0; i < n; i++) dims[i] = TensorDim(tensor, i);
        return dims;
    }

    public static string Name(nint tensor) => Marshal.PtrToStringUTF8((nint)TensorName(tensor)) ?? "";
}

/// <summary>
/// libedgetpu's TFLite external-delegate entry points (<c>libedgetpu.so.1</c>, from the
/// <c>libedgetpu1-std</c> package): the same plugin ABI pycoral and Frigate load. The device option is
/// <c>"usb"</c>, <c>"pci"</c>, <c>"usb:N"</c>/<c>"pci:N"</c>, or empty for the first Edge TPU found.
/// </summary>
internal static unsafe class EdgeTpuNative
{
    public const string LibraryName = "libedgetpu.so.1";
    private static nint _library;
    public static delegate* unmanaged[Cdecl]<byte**, byte**, nuint, nint, nint> CreateDelegate;
    public static delegate* unmanaged[Cdecl]<nint, void> DestroyDelegate;
    private static readonly Lock Gate = new();

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_library != 0) return;
            var lib = NativeRuntimeLoader.Load([LibraryName, "libedgetpu.so"], NativeRuntimeLoader.BundledFolder("tflite"),
                "Install the Edge TPU runtime: the libedgetpu1-std package (Coral's apt repository), plus gasket-dkms for a PCIe/M.2 " +
                "Coral; then restart the node. In Docker, pass the device through (see Help: AI accelerator modules).");
            CreateDelegate = (delegate* unmanaged[Cdecl]<byte**, byte**, nuint, nint, nint>)
                NativeRuntimeLoader.Export(lib, LibraryName, "tflite_plugin_create_delegate");
            DestroyDelegate = (delegate* unmanaged[Cdecl]<nint, void>)
                NativeRuntimeLoader.Export(lib, LibraryName, "tflite_plugin_destroy_delegate");
            _library = lib;
        }
    }
}

/// <summary>
/// A <c>*_edgetpu.tflite</c> model on a Google Coral: a TFLite interpreter with the Edge TPU delegate.
/// The input is NHWC uint8 (or int8) at the model's size; outputs are copied out and dequantized.
/// A model without Edge TPU ops runs on the CPU through the same interpreter (slowly) — logged by the
/// caller from <see cref="DelegateAttached"/>.
/// </summary>
public sealed unsafe class EdgeTpuRuntime : IAcceleratorRuntime
{
    private readonly nint _model;
    private readonly nint _options;
    private readonly nint _delegate;
    private readonly nint _interpreter;
    private readonly nint _input;
    private readonly int _inputType;
    private readonly QuantParams _inputQuant;
    private readonly byte[] _inputBuffer;

    public (int Width, int Height) InputSize { get; }
    public bool DelegateAttached => _delegate != 0;

    /// <param name="device">libedgetpu's device option: "usb", "pci", "usb:0", "pci:0", or "" for any.</param>
    public EdgeTpuRuntime(string modelPath, string device)
    {
        TfLiteNative.EnsureLoaded();
        EdgeTpuNative.EnsureLoaded();

        _delegate = CreateEdgeTpuDelegate(device);
        if (_delegate == 0)
            throw new InvalidOperationException(
                "No Coral Edge TPU could be opened" + (string.IsNullOrEmpty(device) ? "" : $" ({device})") +
                " — check it is plugged in, that the node's user may use it (the plugdev/apex group), and that no other program has it open.");

        try
        {
            var pathBytes = Encoding.UTF8.GetBytes(modelPath + "\0");
            fixed (byte* p = pathBytes) _model = TfLiteNative.ModelCreateFromFile(p);
            if (_model == 0) throw new InvalidOperationException($"TFLite could not read the model {modelPath}.");

            _options = TfLiteNative.OptionsCreate();
            TfLiteNative.OptionsSetNumThreads(_options, 1);
            TfLiteNative.OptionsAddDelegate(_options, _delegate);
            _interpreter = TfLiteNative.InterpreterCreate(_model, _options);
            if (_interpreter == 0)
                throw new InvalidOperationException(
                    "TFLite could not build an interpreter for the Edge TPU — the model may not be compiled for the Edge TPU " +
                    "(edgetpu_compiler), or libedgetpu and the TFLite library are mismatched versions.");
            if (TfLiteNative.AllocateTensors(_interpreter) != TfLiteNative.Ok)
                throw new InvalidOperationException("TFLite could not allocate the model's tensors.");

            if (TfLiteNative.InputCount(_interpreter) < 1) throw new InvalidOperationException("The model has no input.");
            _input = TfLiteNative.InputTensor(_interpreter, 0);
            var dims = TfLiteNative.Dims(_input);
            if (dims.Length != 4 || dims[3] != 3)
                throw new InvalidOperationException($"Expected an NHWC 3-channel input, got [{string.Join(",", dims)}].");
            InputSize = (dims[2], dims[1]);
            _inputType = TfLiteNative.TensorType(_input);
            var q = TfLiteNative.TensorQuantization(_input);
            _inputQuant = new QuantParams(q.Scale, q.ZeroPoint);
            if (_inputType is not (TfLiteNative.TypeUInt8 or TfLiteNative.TypeInt8 or TfLiteNative.TypeFloat32))
                throw new InvalidOperationException($"Unsupported input tensor type {_inputType}.");
            _inputBuffer = new byte[(int)TfLiteNative.TensorByteSize(_input)];
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static nint CreateEdgeTpuDelegate(string device)
    {
        if (string.IsNullOrEmpty(device)) return EdgeTpuNative.CreateDelegate(null, null, 0, 0);
        var key = Encoding.UTF8.GetBytes("device\0");
        var value = Encoding.UTF8.GetBytes(device + "\0");
        fixed (byte* k = key)
        fixed (byte* v = value)
        {
            byte** keys = stackalloc byte*[1];
            byte** values = stackalloc byte*[1];
            keys[0] = k;
            values[0] = v;
            return EdgeTpuNative.CreateDelegate(keys, values, 1, 0);
        }
    }

    public IReadOnlyList<RawTensor> Run(byte[] bgraFrame, bool rgb)
    {
        switch (_inputType)
        {
            case TfLiteNative.TypeUInt8:
                TensorPacking.BgraToU8(bgraFrame, _inputBuffer, rgb);
                break;
            case TfLiteNative.TypeInt8:
                TensorPacking.BgraToI8(bgraFrame, MemoryMarshal.Cast<byte, sbyte>(_inputBuffer.AsSpan()), rgb, _inputQuant);
                break;
            default:
                TensorPacking.BgraToF32(bgraFrame, MemoryMarshal.Cast<byte, float>(_inputBuffer.AsSpan()), rgb, normalize: true);
                break;
        }
        fixed (byte* p = _inputBuffer)
        {
            if (TfLiteNative.TensorCopyFromBuffer(_input, p, (nuint)_inputBuffer.Length) != TfLiteNative.Ok)
                throw new InvalidOperationException("TFLite rejected the input buffer.");
        }
        if (TfLiteNative.Invoke(_interpreter) != TfLiteNative.Ok)
            throw new InvalidOperationException("Edge TPU inference failed (the device may have been unplugged).");

        var count = TfLiteNative.OutputCount(_interpreter);
        var outputs = new List<RawTensor>(count);
        for (var i = 0; i < count; i++) outputs.Add(ReadOutput(TfLiteNative.OutputTensor(_interpreter, i)));
        return outputs;
    }

    private static RawTensor ReadOutput(nint tensor)
    {
        var dims = TfLiteNative.Dims(tensor);
        var type = TfLiteNative.TensorType(tensor);
        var bytes = (int)TfLiteNative.TensorByteSize(tensor);
        var raw = new byte[bytes];
        fixed (byte* p = raw) TfLiteNative.TensorCopyToBuffer(tensor, p, (nuint)bytes);
        var q = TfLiteNative.TensorQuantization(tensor);
        var quant = new QuantParams(q.Scale, q.ZeroPoint);

        float[] data;
        switch (type)
        {
            case TfLiteNative.TypeFloat32:
                data = MemoryMarshal.Cast<byte, float>(raw.AsSpan()).ToArray();
                break;
            case TfLiteNative.TypeUInt8:
                data = new float[bytes];
                quant.Dequantize(raw, data);
                break;
            case TfLiteNative.TypeInt8:
                data = new float[bytes];
                quant.Dequantize(MemoryMarshal.Cast<byte, sbyte>(raw.AsSpan()), data);
                break;
            case TfLiteNative.TypeInt32:
                data = MemoryMarshal.Cast<byte, int>(raw.AsSpan()).ToArray().Select(v => (float)v).ToArray();
                break;
            case TfLiteNative.TypeInt64:
                data = MemoryMarshal.Cast<byte, long>(raw.AsSpan()).ToArray().Select(v => (float)v).ToArray();
                break;
            case TfLiteNative.TypeInt16:
                data = MemoryMarshal.Cast<byte, short>(raw.AsSpan()).ToArray().Select(v => quant.Dequantize(v)).ToArray();
                break;
            default:
                throw new InvalidOperationException($"Unsupported output tensor type {type}.");
        }
        return new RawTensor(TfLiteNative.Name(tensor), dims, data);
    }

    public void Dispose()
    {
        // Interpreter before the delegate it uses, then the options and the model.
        if (_interpreter != 0) TfLiteNative.InterpreterDelete(_interpreter);
        if (_options != 0) TfLiteNative.OptionsDelete(_options);
        if (_model != 0) TfLiteNative.ModelDelete(_model);
        if (_delegate != 0) EdgeTpuNative.DestroyDelegate(_delegate);
    }
}
