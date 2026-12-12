using System.Runtime.InteropServices;
using System.Text;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>
/// The HailoRT C API (<c>libhailort.so</c>, from Hailo's <c>hailort</c> package, which needs a
/// matching <c>hailort-pcie-driver</c>), bound by function pointer. HailoRT 4.x only:
/// <see cref="EnsureLoaded"/> refuses any other major version, since its structs change between them.
///
/// The configure-params and vstream-params structs are large and version-dependent, and LarisVMS
/// never reads their fields: they're filled by HailoRT's own <c>hailo_init_*</c>/<c>hailo_make_*</c>
/// calls and handed straight back to it. So they're kept as opaque, generously sized, zeroed native
/// buffers rather than mirrored struct by struct.
/// </summary>
internal static unsafe class HailoNative
{
    public const string LibraryName = "libhailort.so";
    public const int Success = 0;
    public const int FormatTypeUInt8 = 1, FormatTypeFloat32 = 3;
    public const int SupportedMajorVersion = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct Version { public uint Major, Minor, Revision; }

    private static nint _library;
    public static Version LibraryVersion;
    public static delegate* unmanaged[Cdecl]<Version*, int> GetLibraryVersion;
    public static delegate* unmanaged[Cdecl]<void*, nint*, int> CreateVDevice;
    public static delegate* unmanaged[Cdecl]<nint, int> ReleaseVDevice;
    public static delegate* unmanaged[Cdecl]<nint*, byte*, int> CreateHefFile;
    public static delegate* unmanaged[Cdecl]<nint, int> ReleaseHef;
    public static delegate* unmanaged[Cdecl]<nint, nint, void*, int> InitConfigureParamsByVDevice;
    public static delegate* unmanaged[Cdecl]<nint, nint, void*, nint*, nuint*, int> ConfigureVDevice;
    public static delegate* unmanaged[Cdecl]<nint, byte, int, void*, nuint*, int> MakeInputVStreamParams;
    public static delegate* unmanaged[Cdecl]<nint, byte, int, void*, nuint*, int> MakeOutputVStreamParams;
    public static delegate* unmanaged[Cdecl]<nint, void*, nuint, nint*, int> CreateInputVStreams;
    public static delegate* unmanaged[Cdecl]<nint, void*, nuint, nint*, int> CreateOutputVStreams;
    public static delegate* unmanaged[Cdecl]<nint*, nuint, int> ReleaseInputVStreams;
    public static delegate* unmanaged[Cdecl]<nint*, nuint, int> ReleaseOutputVStreams;
    public static delegate* unmanaged[Cdecl]<nint, void*, nint*, int> ActivateNetworkGroup;
    public static delegate* unmanaged[Cdecl]<nint, int> DeactivateNetworkGroup;
    public static delegate* unmanaged[Cdecl]<nint, nuint*, int> InputFrameSize;
    public static delegate* unmanaged[Cdecl]<nint, nuint*, int> OutputFrameSize;
    public static delegate* unmanaged[Cdecl]<nint, void*, nuint, int> WriteRaw;
    public static delegate* unmanaged[Cdecl]<nint, void*, nuint, int> ReadRaw;
    private static readonly Lock Gate = new();

    public static void EnsureLoaded()
    {
        lock (Gate)
        {
            if (_library != 0) return;
            var lib = NativeRuntimeLoader.Load([LibraryName, "libhailort.so.4"], null,
                "Install HailoRT 4.20 (the hailort package and hailort-pcie-driver from Hailo's developer zone), then restart the node. " +
                "In Docker, mount the host's HailoRT library and /dev/hailo0 (see Help: AI accelerator modules).");
            nint E(string symbol) => NativeRuntimeLoader.Export(lib, LibraryName, symbol);
            GetLibraryVersion = (delegate* unmanaged[Cdecl]<Version*, int>)E("hailo_get_library_version");
            Version v;
            if (GetLibraryVersion(&v) != Success || v.Major != SupportedMajorVersion)
                throw new NativeRuntimeUnavailableException(
                    $"HailoRT {v.Major}.{v.Minor}.{v.Revision} is installed; LarisVMS supports HailoRT {SupportedMajorVersion}.x (4.20 for the built-in model).");
            LibraryVersion = v;
            CreateVDevice = (delegate* unmanaged[Cdecl]<void*, nint*, int>)E("hailo_create_vdevice");
            ReleaseVDevice = (delegate* unmanaged[Cdecl]<nint, int>)E("hailo_release_vdevice");
            CreateHefFile = (delegate* unmanaged[Cdecl]<nint*, byte*, int>)E("hailo_create_hef_file");
            ReleaseHef = (delegate* unmanaged[Cdecl]<nint, int>)E("hailo_release_hef");
            InitConfigureParamsByVDevice = (delegate* unmanaged[Cdecl]<nint, nint, void*, int>)E("hailo_init_configure_params_by_vdevice");
            ConfigureVDevice = (delegate* unmanaged[Cdecl]<nint, nint, void*, nint*, nuint*, int>)E("hailo_configure_vdevice");
            MakeInputVStreamParams = (delegate* unmanaged[Cdecl]<nint, byte, int, void*, nuint*, int>)E("hailo_make_input_vstream_params");
            MakeOutputVStreamParams = (delegate* unmanaged[Cdecl]<nint, byte, int, void*, nuint*, int>)E("hailo_make_output_vstream_params");
            CreateInputVStreams = (delegate* unmanaged[Cdecl]<nint, void*, nuint, nint*, int>)E("hailo_create_input_vstreams");
            CreateOutputVStreams = (delegate* unmanaged[Cdecl]<nint, void*, nuint, nint*, int>)E("hailo_create_output_vstreams");
            ReleaseInputVStreams = (delegate* unmanaged[Cdecl]<nint*, nuint, int>)E("hailo_release_input_vstreams");
            ReleaseOutputVStreams = (delegate* unmanaged[Cdecl]<nint*, nuint, int>)E("hailo_release_output_vstreams");
            ActivateNetworkGroup = (delegate* unmanaged[Cdecl]<nint, void*, nint*, int>)E("hailo_activate_network_group");
            DeactivateNetworkGroup = (delegate* unmanaged[Cdecl]<nint, int>)E("hailo_deactivate_network_group");
            InputFrameSize = (delegate* unmanaged[Cdecl]<nint, nuint*, int>)E("hailo_get_input_vstream_frame_size");
            OutputFrameSize = (delegate* unmanaged[Cdecl]<nint, nuint*, int>)E("hailo_get_output_vstream_frame_size");
            WriteRaw = (delegate* unmanaged[Cdecl]<nint, void*, nuint, int>)E("hailo_vstream_write_raw_buffer");
            ReadRaw = (delegate* unmanaged[Cdecl]<nint, void*, nuint, int>)E("hailo_vstream_read_raw_buffer");
            _library = lib;
        }
    }

    public static void Check(int status, string what)
    {
        if (status != Success) throw new HailoException(status, what);
    }
}

public sealed class HailoException(int status, string what)
    : InvalidOperationException($"HailoRT failed to {what} (status {status}).")
{
    public int Status { get; } = status;
}

/// <summary>
/// A <c>.hef</c> network on a Hailo-8 or Hailo-8L: a virtual device, the HEF configured on it, and
/// its vstreams activated — input UINT8 NHWC at the network's size, outputs FLOAT32 (HailoRT
/// dequantizes; an NMS output arrives in HAILO_NMS_BY_CLASS form for
/// <see cref="AcceleratorDecoder.HailoNms"/>). The input size is the one passed in: HailoRT reports
/// the input vstream's frame size, which must equal W*H*3.
///
/// <paramref name="hefPaths"/> are tried in order (today always the one model from the models folder):
/// Hailo-8 and Hailo-8L each need their own compile, and configuring a HEF made for the other chip
/// fails with a clear error rather than running.
/// </summary>
public sealed unsafe class HailoRuntime : IAcceleratorRuntime
{
    private const int ParamsBufferBytes = 4 * 1024 * 1024;
    private const int MaxStreams = 16;
    private const int StreamParamsBytes = MaxStreams * 4096;

    private nint _vdevice;
    private nint _hef;
    private nint _networkGroup;
    private nint _activated;
    private readonly nint[] _inputs = new nint[MaxStreams];
    private readonly nint[] _outputs = new nint[MaxStreams];
    private nuint _inputCount, _outputCount;
    private readonly byte[] _inputBuffer;
    private readonly byte[][] _outputBuffers;

    public (int Width, int Height) InputSize { get; }
    public string ConfiguredHef { get; }

    public HailoRuntime(IReadOnlyList<string> hefPaths, int width, int height)
    {
        HailoNative.EnsureLoaded();
        InputSize = (width, height);
        try
        {
            nint vdevice;
            HailoNative.Check(HailoNative.CreateVDevice(null, &vdevice), "open the Hailo device (is hailort-pcie-driver loaded, /dev/hailo0 present?)");
            _vdevice = vdevice;

            Exception? last = null;
            string? configured = null;
            foreach (var path in hefPaths.Where(File.Exists))
            {
                try { Configure(path); configured = path; break; }
                catch (HailoException ex) { last = ex; ReleaseHefOnly(); }
            }
            ConfiguredHef = configured ?? throw new InvalidOperationException(
                "None of the HEF files could be configured on this Hailo device — a HEF must be compiled for this chip " +
                "(Hailo-8 vs Hailo-8L) and for the installed HailoRT version.", last);

            nuint inSize;
            HailoNative.Check(HailoNative.InputFrameSize(_inputs[0], &inSize), "read the input frame size");
            if ((long)inSize != (long)width * height * 3)
                throw new InvalidOperationException($"The HEF's input is {inSize} bytes, not {width}x{height}x3 — fix 'inputSize'.");
            _inputBuffer = new byte[(int)inSize];

            _outputBuffers = new byte[(int)_outputCount][];
            for (var i = 0; i < (int)_outputCount; i++)
            {
                nuint size;
                HailoNative.Check(HailoNative.OutputFrameSize(_outputs[i], &size), "read an output frame size");
                _outputBuffers[i] = new byte[(int)size];
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private void Configure(string hefPath)
    {
        nint hef;
        var pathBytes = Encoding.UTF8.GetBytes(hefPath + "\0");
        fixed (byte* p = pathBytes) HailoNative.Check(HailoNative.CreateHefFile(&hef, p), $"read {Path.GetFileName(hefPath)}");
        _hef = hef;

        var configureParams = NativeMemory.AllocZeroed(ParamsBufferBytes);
        try
        {
            HailoNative.Check(HailoNative.InitConfigureParamsByVDevice(_hef, _vdevice, configureParams), "prepare the network configuration");
            nint group;
            nuint groups = 1;
            HailoNative.Check(HailoNative.ConfigureVDevice(_vdevice, _hef, configureParams, &group, &groups), "configure the network on the device");
            _networkGroup = group;
        }
        finally
        {
            NativeMemory.Free(configureParams);
        }

        var inParams = NativeMemory.AllocZeroed(StreamParamsBytes);
        var outParams = NativeMemory.AllocZeroed(StreamParamsBytes);
        try
        {
            nuint inCount = MaxStreams, outCount = MaxStreams;
            HailoNative.Check(HailoNative.MakeInputVStreamParams(_networkGroup, 0, HailoNative.FormatTypeUInt8, inParams, &inCount), "set up the input stream");
            HailoNative.Check(HailoNative.MakeOutputVStreamParams(_networkGroup, 0, HailoNative.FormatTypeFloat32, outParams, &outCount), "set up the output streams");
            if (inCount != 1) throw new InvalidOperationException($"Expected a network with one input, found {inCount}.");
            fixed (nint* ins = _inputs) HailoNative.Check(HailoNative.CreateInputVStreams(_networkGroup, inParams, inCount, ins), "create the input stream");
            _inputCount = inCount;
            fixed (nint* outs = _outputs) HailoNative.Check(HailoNative.CreateOutputVStreams(_networkGroup, outParams, outCount, outs), "create the output streams");
            _outputCount = outCount;
        }
        finally
        {
            NativeMemory.Free(inParams);
            NativeMemory.Free(outParams);
        }

        nint activated;
        HailoNative.Check(HailoNative.ActivateNetworkGroup(_networkGroup, null, &activated), "activate the network");
        _activated = activated;
    }

    public IReadOnlyList<RawTensor> Run(byte[] bgraFrame, bool rgb)
    {
        TensorPacking.BgraToU8(bgraFrame, _inputBuffer, rgb);
        fixed (byte* p = _inputBuffer)
            HailoNative.Check(HailoNative.WriteRaw(_inputs[0], p, (nuint)_inputBuffer.Length), "send a frame");

        var results = new List<RawTensor>(_outputBuffers.Length);
        for (var i = 0; i < _outputBuffers.Length; i++)
        {
            var buffer = _outputBuffers[i];
            fixed (byte* p = buffer)
                HailoNative.Check(HailoNative.ReadRaw(_outputs[i], p, (nuint)buffer.Length), "read a result");
            var floats = MemoryMarshal.Cast<byte, float>(buffer.AsSpan()).ToArray();
            results.Add(new RawTensor($"output{i}", [floats.Length], floats));
        }
        return results;
    }

    private void ReleaseHefOnly()
    {
        if (_activated != 0) { HailoNative.DeactivateNetworkGroup(_activated); _activated = 0; }
        if (_inputCount > 0) { fixed (nint* ins = _inputs) HailoNative.ReleaseInputVStreams(ins, _inputCount); _inputCount = 0; }
        if (_outputCount > 0) { fixed (nint* outs = _outputs) HailoNative.ReleaseOutputVStreams(outs, _outputCount); _outputCount = 0; }
        _networkGroup = 0; // owned by the vdevice
        if (_hef != 0) { HailoNative.ReleaseHef(_hef); _hef = 0; }
    }

    public void Dispose()
    {
        ReleaseHefOnly();
        if (_vdevice != 0) { HailoNative.ReleaseVDevice(_vdevice); _vdevice = 0; }
    }
}
