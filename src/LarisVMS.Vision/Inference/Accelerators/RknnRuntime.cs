using System.Runtime.InteropServices;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>
/// Rockchip's RKNN runtime (<c>librknnrt.so</c>, from rknn-toolkit2's runtime package), bound by
/// function pointer. EXPERIMENTAL: Rockchip NPUs only exist on ARM64 boards (RK3588 and similar) and
/// LarisVMS has no ARM64 build yet, so this has never run — it is written against the documented
/// rknn_api.h (1.x/2.x) so that build can pick it up.
/// </summary>
internal static unsafe class RknnNative
{
    public const string LibraryName = "librknnrt.so";
    public const int Success = 0;
    public const int QueryInOutNum = 0, QueryInputAttr = 1, QueryOutputAttr = 2;
    public const int TensorUInt8 = 3;
    public const int FormatNchw = 0, FormatNhwc = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct InputOutputNum { public uint Inputs, Outputs; }

    /// <summary>rknn_tensor_attr.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct TensorAttr
    {
        public uint Index;
        public uint NumDims;
        public fixed uint Dims[16];
        public fixed byte Name[256];
        public uint NumElements;
        public uint Size;
        public int Format;
        public int Type;
        public int QuantType;
        public sbyte Fl;
        public int ZeroPoint;
        public float Scale;
        public uint WStride;
        public uint SizeWithStride;
        public byte PassThrough;
        public uint HStride;
    }

    /// <summary>rknn_input.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Input
    {
        public uint Index;
        public void* Buffer;
        public uint Size;
        public byte PassThrough;
        public int Type;
        public int Format;
    }

    /// <summary>rknn_output.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Output
    {
        public byte WantFloat;
        public byte IsPrealloc;
        public uint Index;
        public void* Buffer;
        public uint Size;
    }

    private static nint _library;
    public static delegate* unmanaged[Cdecl]<ulong*, void*, uint, uint, void*, int> Init;
    public static delegate* unmanaged[Cdecl]<ulong, int> Destroy;
    public static delegate* unmanaged[Cdecl]<ulong, int, void*, uint, int> Query;
    public static delegate* unmanaged[Cdecl]<ulong, uint, Input*, int> InputsSet;
    public static delegate* unmanaged[Cdecl]<ulong, void*, int> RunModel;
    public static delegate* unmanaged[Cdecl]<ulong, uint, Output*, void*, int> OutputsGet;
    public static delegate* unmanaged[Cdecl]<ulong, uint, Output*, int> OutputsRelease;
    private static readonly Lock Gate = new();

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_library != 0) return;
            var lib = NativeRuntimeLoader.Load([LibraryName], null,
                "Install Rockchip's RKNN runtime (librknnrt.so from rknn-toolkit2) on the board. Note: Rockchip NPU support is experimental " +
                "and needs an ARM64 build of the node, which isn't available yet.");
            nint E(string symbol) => NativeRuntimeLoader.Export(lib, LibraryName, symbol);
            Init = (delegate* unmanaged[Cdecl]<ulong*, void*, uint, uint, void*, int>)E("rknn_init");
            Destroy = (delegate* unmanaged[Cdecl]<ulong, int>)E("rknn_destroy");
            Query = (delegate* unmanaged[Cdecl]<ulong, int, void*, uint, int>)E("rknn_query");
            InputsSet = (delegate* unmanaged[Cdecl]<ulong, uint, Input*, int>)E("rknn_inputs_set");
            RunModel = (delegate* unmanaged[Cdecl]<ulong, void*, int>)E("rknn_run");
            OutputsGet = (delegate* unmanaged[Cdecl]<ulong, uint, Output*, void*, int>)E("rknn_outputs_get");
            OutputsRelease = (delegate* unmanaged[Cdecl]<ulong, uint, Output*, int>)E("rknn_outputs_release");
            _library = lib;
        }
    }

    public static void Check(int status, string what)
    {
        if (status != Success) throw new InvalidOperationException($"RKNN failed to {what} (status {status}).");
    }
}

/// <summary>An <c>.rknn</c> model on a Rockchip NPU: uint8 NHWC in, outputs as float (want_float).
/// EXPERIMENTAL and untested — see <see cref="RknnNative"/>.</summary>
public sealed unsafe class RknnRuntime : IAcceleratorRuntime
{
    private ulong _context;
    private readonly uint _outputCount;
    private readonly int[][] _outputDims;
    private readonly byte[] _inputBuffer;

    public (int Width, int Height) InputSize { get; }

    public RknnRuntime(string modelPath)
    {
        RknnNative.EnsureLoaded();
        var model = File.ReadAllBytes(modelPath);
        try
        {
            ulong context;
            fixed (byte* m = model) RknnNative.Check(RknnNative.Init(&context, m, (uint)model.Length, 0, null), "load the model");
            _context = context;

            RknnNative.InputOutputNum io;
            RknnNative.Check(RknnNative.Query(_context, RknnNative.QueryInOutNum, &io, (uint)sizeof(RknnNative.InputOutputNum)), "read the model's inputs and outputs");
            if (io.Inputs != 1) throw new InvalidOperationException($"Expected one input, found {io.Inputs}.");

            RknnNative.TensorAttr input = default;
            input.Index = 0;
            RknnNative.Check(RknnNative.Query(_context, RknnNative.QueryInputAttr, &input, (uint)sizeof(RknnNative.TensorAttr)), "read the input");
            // NHWC [1,H,W,3] or NCHW [1,3,H,W].
            var (h, w) = input.Format == RknnNative.FormatNhwc ? ((int)input.Dims[1], (int)input.Dims[2]) : ((int)input.Dims[2], (int)input.Dims[3]);
            InputSize = (w, h);
            _inputBuffer = new byte[w * h * 3];

            _outputCount = io.Outputs;
            _outputDims = new int[io.Outputs][];
            for (uint i = 0; i < io.Outputs; i++)
            {
                RknnNative.TensorAttr attr = default;
                attr.Index = i;
                RknnNative.Check(RknnNative.Query(_context, RknnNative.QueryOutputAttr, &attr, (uint)sizeof(RknnNative.TensorAttr)), "read an output");
                var dims = new int[attr.NumDims];
                for (var d = 0; d < attr.NumDims; d++) dims[d] = (int)attr.Dims[d];
                _outputDims[i] = dims;
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public IReadOnlyList<RawTensor> Run(byte[] bgraFrame, bool rgb)
    {
        TensorPacking.BgraToU8(bgraFrame, _inputBuffer, rgb);
        fixed (byte* p = _inputBuffer)
        {
            var input = new RknnNative.Input
            {
                Index = 0, Buffer = p, Size = (uint)_inputBuffer.Length,
                Type = RknnNative.TensorUInt8, Format = RknnNative.FormatNhwc,
            };
            RknnNative.Check(RknnNative.InputsSet(_context, 1, &input), "set the input");
        }
        RknnNative.Check(RknnNative.RunModel(_context, null), "run the model");

        var outputs = new RknnNative.Output[_outputCount];
        for (var i = 0; i < outputs.Length; i++) { outputs[i].WantFloat = 1; outputs[i].Index = (uint)i; }
        var results = new List<RawTensor>((int)_outputCount);
        fixed (RknnNative.Output* o = outputs)
        {
            RknnNative.Check(RknnNative.OutputsGet(_context, _outputCount, o, null), "read the results");
            try
            {
                for (var i = 0; i < outputs.Length; i++)
                {
                    var data = new ReadOnlySpan<float>(o[i].Buffer, (int)(o[i].Size / sizeof(float))).ToArray();
                    results.Add(new RawTensor($"output{i}", _outputDims[i], data));
                }
            }
            finally
            {
                RknnNative.OutputsRelease(_context, _outputCount, o);
            }
        }
        return results;
    }

    public void Dispose()
    {
        if (_context != 0) { RknnNative.Destroy(_context); _context = 0; }
    }
}
