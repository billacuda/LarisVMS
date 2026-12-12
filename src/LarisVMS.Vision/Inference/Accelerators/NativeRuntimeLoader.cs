using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace LarisVMS.Vision.Inference.Accelerators;

/// <summary>
/// Loads an accelerator's native library once per process: first from the Vision Service's own
/// <c>onnxruntime-backends/&lt;folder&gt;</c> (what the node package ships, e.g. the TFLite C library),
/// then by name through the system's library path (what the device's own package installs:
/// libedgetpu, HailoRT, librknnrt). Failing that, throws <see cref="NativeRuntimeUnavailableException"/>
/// with what to install — never a bare DllNotFoundException.
/// </summary>
public static class NativeRuntimeLoader
{
    private static readonly ConcurrentDictionary<string, nint> Loaded = new(StringComparer.Ordinal);

    /// <summary>The folder bundled native runtimes are staged in (next to the Vision Service).</summary>
    public static string BundledFolder(string name) =>
        Path.Combine(AppContext.BaseDirectory, "onnxruntime-backends", name);

    public static nint Load(string[] names, string? bundledFolder, string installHint)
    {
        var key = string.Join('|', names);
        if (Loaded.TryGetValue(key, out var cached)) return cached;

        var tried = new List<string>();
        foreach (var name in names)
        {
            if (bundledFolder is not null)
            {
                var bundled = Path.Combine(bundledFolder, name);
                tried.Add(bundled);
                if (File.Exists(bundled) && NativeLibrary.TryLoad(bundled, out var h1)) return Loaded[key] = h1;
            }
            tried.Add(name);
            if (NativeLibrary.TryLoad(name, out var h2)) return Loaded[key] = h2;
        }
        throw new NativeRuntimeUnavailableException(
            $"{names[0]} could not be loaded (tried {string.Join(", ", tried)}). {installHint}");
    }

    /// <summary>A required export, or a clear error naming the library and symbol (a wrong version).</summary>
    public static nint Export(nint library, string libraryName, string symbol)
    {
        if (NativeLibrary.TryGetExport(library, symbol, out var address)) return address;
        throw new NativeRuntimeUnavailableException(
            $"{libraryName} has no '{symbol}' — it is a version LarisVMS doesn't support.");
    }
}
