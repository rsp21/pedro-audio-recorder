using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace RSPAudioRecorder;

internal sealed unsafe class WindowsSpeechBackend(string locale) : IDisposable
{
    // The Live Captions configuration is opaque. Each entry pairs the exact verified
    // x64 backend with the addresses and SDK extension layout for that binary.
    private sealed record BackendLayout(int GetSpeechConfig, int ReleaseSharedConfig, string Extension);
    private static readonly IReadOnlyDictionary<string, BackendLayout> SupportedBackends =
        new Dictionary<string, BackendLayout>
        {
            ["73A90CC1C7F5AC8035E87CE82AF250A11D1603AA36B5C35814755EEB465836BF"] =
                new(0x2E848, 0x5B10, "lu"), // 2609.28000.400.0
            ["DA7312D1E918AD10F9FBD98100BAEE870F6B8CB83406AFC2450BF56EC8553F44"] =
                new(0x342E0, 0x5BB0, "mas"), // 2610.31000.0.0
        };
    private const string ClassName = "LiveCaptionsBackend.CaptionBackend";
    private const int CaptionInterfaceOffset = 8;
    private const int EmbeddedConfigHandleOffset = 16;
    private const int ActivateInstanceSlot = 6;
    private const int IsModelAvailableSlot = 21;
    private const int SwitchModelLocaleSlot = 29;
    private const int GetModelLocaleSlot = 31;
    private const uint LoadFlags = 0x1500; // DLL directory, explicit user directories and System32.
    private const int InsufficientBuffer = 122;
    private static readonly Regex PackPath = new(
        @"MicrosoftWindows\.Speech\.([a-z]{2}-[a-z]{2})\.1_[\d.]+_x64__cw5n1h2txyewy\\sr\.ini",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly List<nint> _directories = [];
    private nint _backend, _core, _factory, _instance;
    private BackendLayout? _layout;
    private bool _initialized;
    private LogCallback? _logCallback;
    private string? _pack;

    public string? Pack => Volatile.Read(ref _pack);

    public static string ModelName(string locale) => locale switch
    {
        "en-US" => "Windows English (US) V10",
        "es-MX" => "Windows Spanish (Mexico)",
        "zh-CN" => "Windows Chinese (Simplified, Mainland China)",
        _ => throw new ArgumentException("Unsupported Windows speech language.")
    };

    public static string VerifyBackend() => GetVerifiedBackend().Path;

    private static (string Path, BackendLayout Layout) GetVerifiedBackend()
    {
        string path = Path.Combine(Environment.SystemDirectory, "..", "SystemApps",
            "MicrosoftWindows.Client.Core_cw5n1h2txyewy", "LiveCaptionsBackendDll.dll");
        path = Path.GetFullPath(path);
        if (RuntimeInformation.ProcessArchitecture != Architecture.X64 || !File.Exists(path))
            throw new InvalidOperationException("Windows Live Captions is unavailable. Use a supported x64 Windows 11 PC.");
        using var file = File.OpenRead(path);
        if (!SupportedBackends.TryGetValue(Convert.ToHexString(SHA256.HashData(file)), out var layout))
        {
            string version = FileVersionInfo.GetVersionInfo(path).FileVersion ?? "unknown";
            throw new InvalidOperationException($"This Transcriber build does not support the installed Windows Live Captions backend ({version}, OS {Environment.OSVersion.Version}).");
        }
        return (path, layout);
    }

    public void Open()
    {
        (string backendPath, _layout) = GetVerifiedBackend();
        if (locale == "en-US")
        {
            string? package = GetX64PackagePath("MicrosoftWindows.Speech.en-US.1_cw5n1h2txyewy");
            string? config = package == null ? null : Path.Combine(package, "lp.config");
            if (config == null || !File.Exists(config) || !File.ReadLines(config).Any(line =>
                Regex.IsMatch(line, @"^\s*name\s*=\s*Microsoft Speech Recognizer en-US FP Model V10\s*$",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                throw new InvalidOperationException("Install Windows English (US) V10 for this Windows user before recording.");
        }

        string vclibs = GetX64PackagePath("Microsoft.VCLibs.140.00_8wekyb3d8bbwe")
            ?? throw new InvalidOperationException("The x64 Microsoft.VCLibs.140.00 package is missing for this Windows user.");
        string runtime = Path.Combine(Path.GetDirectoryName(backendPath)!, "LiveCaptions");
        foreach (string directory in new[] { runtime, vclibs })
        {
            nint cookie = AddDllDirectory(directory);
            if (cookie == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            _directories.Add(cookie);
        }
        if (!SetDefaultDllDirectories(0x1400))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        _core = Load(Path.Combine(runtime, "Microsoft.CognitiveServices.Speech.core.dll"));
        foreach (string suffix in new[] { "onnxruntime", "embedded.sr.runtime", "embedded.sr", _layout.Extension, "audio.sys", "telemetry" })
            Load(Path.Combine(runtime, $"Microsoft.CognitiveServices.Speech.extension.{suffix}.dll"));
        _backend = Load(backendPath);

        CheckHResult(RoInitialize(1), "Initialize Windows Runtime");
        _initialized = true;
        CheckHResult(WindowsCreateString(ClassName, ClassName.Length, out nint name), "Create backend class name");
        try
        {
            var getFactory = (delegate* unmanaged<nint, nint*, int>)NativeLibrary.GetExport(_backend, "DllGetActivationFactory");
            nint factory = 0;
            int result = getFactory(name, &factory);
            _factory = factory;
            CheckHResult(result, "Load caption backend factory");
        }
        finally { WindowsDeleteString(name); }
        var activate = (delegate* unmanaged<nint, nint*, int>)Slot(_factory, ActivateInstanceSlot);
        nint instance = 0;
        int activated = activate(_factory, &instance);
        _instance = instance;
        CheckHResult(activated, "Create caption backend");

        _logCallback = ObservePack;
        CheckHResult(SetLogCallback(Marshal.GetFunctionPointerForDelegate(_logCallback)), "Observe speech pack");
        CheckHResult(WindowsCreateString(locale, locale.Length, out nint language), "Create caption language");
        try
        {
            var select = (delegate* unmanaged<nint, nint, byte, int>)Slot(_instance, SwitchModelLocaleSlot);
            CheckHResult(select(_instance, language, 1), "Select caption language");
        }
        finally { WindowsDeleteString(language); }

        nint selected = 0;
        var getLocale = (delegate* unmanaged<nint, nint*, int>)Slot(_instance, GetModelLocaleSlot);
        CheckHResult(getLocale(_instance, &selected), "Read caption language");
        try
        {
            string? current = Marshal.PtrToStringUni(WindowsGetStringRawBuffer(selected, out uint size), checked((int)size));
            if (!string.Equals(current, locale, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Windows could not select {ModelName(locale)}.");
        }
        finally { WindowsDeleteString(selected); }
        byte available = 0;
        var isAvailable = (delegate* unmanaged<nint, byte*, int>)Slot(_instance, IsModelAvailableSlot);
        CheckHResult(isAvailable(_instance, &available), "Check caption language pack");
        if (available == 0)
            throw new InvalidOperationException($"Install the {ModelName(locale)} speech pack before recording.");
    }

    internal nint GetConfig(out nint shared)
    {
        nint* config = stackalloc nint[2] { 0, 0 };
        ((delegate* unmanaged<nint, nint*, nint>)(_backend + _layout!.GetSpeechConfig))(_instance - CaptionInterfaceOffset, config);
        shared = config[1];
        if (config[0] == 0 || shared == 0)
            throw new InvalidOperationException("Windows did not create the speech configuration.");
        nint handle = Marshal.ReadIntPtr(config[0], EmbeddedConfigHandleOffset);
        if (handle == 0) throw new InvalidOperationException("Windows did not provide a recognition handle.");
        return handle;
    }

    internal void ReleaseConfig(nint shared)
    {
        if (shared != 0) ((delegate* unmanaged<nint, void>)(_backend + _layout!.ReleaseSharedConfig))(shared);
    }

    internal nint Export(string name) => NativeLibrary.GetExport(_core, name);

    private nint Load(string path)
    {
        nint module = LoadLibraryExW(path, 0, LoadFlags);
        if (module == 0) throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not load {Path.GetFileName(path)}.");
        return module;
    }

    private void ObservePack(nint line)
    {
        if (line == 0 || Pack != null) return;
        var match = PackPath.Match(Marshal.PtrToStringUTF8(line) ?? "");
        if (match.Success && string.Equals(match.Groups[1].Value, locale, StringComparison.OrdinalIgnoreCase))
            Interlocked.CompareExchange(ref _pack, match.Value, null);
    }

    public void Dispose()
    {
        if (_instance != 0) Marshal.Release(_instance);
        if (_factory != 0) Marshal.Release(_factory);
        if (_logCallback != null) SetLogCallback(0);
        if (_initialized) RoUninitialize();
        // The speech runtime owns background threads. Its DLLs stay loaded until
        // this dedicated worker process exits.
        foreach (nint cookie in _directories.AsEnumerable().Reverse()) RemoveDllDirectory(cookie);
        GC.KeepAlive(_logCallback);
    }

    private unsafe int SetLogCallback(nint callback) =>
        ((delegate* unmanaged<nint, int>)Export("diagnostics_logmessage_set_callback"))(callback);

    private static nint Slot(nint instance, int slot)
    {
        if (instance == 0) throw new InvalidOperationException("Windows returned an empty caption interface.");
        return (*(nint**)instance)[slot];
    }

    private static void CheckHResult(int code, string operation)
    {
        if (code < 0) throw new InvalidOperationException($"{operation} failed (0x{code:X8}).");
    }

    private static string? GetX64PackagePath(string family)
    {
        uint count = 0, length = 0;
        int status = GetPackagesByPackageFamily(family, ref count, null, ref length, null);
        if (status == 0 && count == 0) return null;
        if (status != InsufficientBuffer) throw new Win32Exception(status);
        var names = new nint[count];
        var storage = new char[length];
        string? best = null;
        Version? bestVersion = null;
        fixed (nint* namesPointer = names)
        fixed (char* storagePointer = storage)
        {
            status = GetPackagesByPackageFamily(family, ref count, namesPointer, ref length, storagePointer);
            if (status != 0) throw new Win32Exception(status);
            for (int i = 0; i < count; i++)
            {
                string name = new((char*)names[i]);
                string[] parts = name.Split('_');
                if (parts.Length < 5 || parts[2] != "x64" || !Version.TryParse(parts[1], out var version)) continue;
                if (bestVersion == null || version > bestVersion) (best, bestVersion) = (name, version);
            }
        }
        if (best == null) return null;
        length = 0;
        status = GetPackagePathByFullName(best, ref length, null);
        if (status != InsufficientBuffer) throw new Win32Exception(status);
        var path = new char[length];
        fixed (char* pointer = path)
        {
            status = GetPackagePathByFullName(best, ref length, pointer);
            if (status != 0) throw new Win32Exception(status);
            return new string(pointer);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void LogCallback(nint line);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoInitialize(uint type);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern void RoUninitialize();
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string source, int length, out nint value);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint value);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern nint WindowsGetStringRawBuffer(nint value, out uint length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint LoadLibraryExW(string path, nint file, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint AddDllDirectory(string directory);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool RemoveDllDirectory(nint cookie);
    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagesByPackageFamily(string family, ref uint count, nint* names, ref uint length, char* buffer);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetPackagePathByFullName(string name, ref uint length, char* path);
}
