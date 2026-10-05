using p3ppc.assist.Configuration;
using Reloaded.Memory.SigScan.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace p3ppc.assist;

internal static class Utils
{
    private const string Prefix = "[Battle Assist]";
    private const uint MemCommit = 0x1000;
    private const uint PageNoAccess = 0x01;
    private const uint PageReadWrite = 0x04;
    private const uint PageWriteCopy = 0x08;
    private const uint PageGuard = 0x100;
    private const uint PageExecuteReadWrite = 0x40;
    private const uint PageExecuteWriteCopy = 0x80;

    private static ILogger _logger = null!;
    private static Config _config = null!;
    private static IStartupScanner _startupScanner = null!;
    internal static nint BaseAddress { get; private set; }

    internal static void Initialise(ILogger logger, Config config, IStartupScanner startupScanner)
    {
        _logger = logger;
        _config = config;
        _startupScanner = startupScanner;
        using var process = Process.GetCurrentProcess();
        BaseAddress = process.MainModule!.BaseAddress;
    }

    internal static void UpdateConfiguration(Config config) => _config = config;

    internal static void LogDebug(string message)
    {
        if (_config.DebugEnabled)
        {
            _logger.WriteLine($"{Prefix} {message}");
        }
    }

    internal static void LogWarning(string message) => _logger.WriteLine($"{Prefix} WARNING: {message}");
    internal static void LogError(string message) => _logger.WriteLine($"{Prefix} ERROR: {message}", System.Drawing.Color.Red);
    internal static void LogError(string message, Exception exception) => _logger.WriteLine($"{Prefix} ERROR: {message}: {exception.Message}", System.Drawing.Color.Red);
    internal static void LogException(string stage, Exception exception) => LogError(stage, exception);

    internal static void SigScan(string pattern, string name, Action<nint> action)
    {
        _startupScanner.AddMainModuleScan(pattern, result =>
        {
            if (!result.Found)
            {
                LogError($"Could not find {name}.");
                return;
            }

            nint address = result.Offset + BaseAddress;
            LogDebug($"Resolved {name}.");
            try
            {
                action(address);
            }
            catch (Exception exception)
            {
                LogError($"Failed to set up {name}.", exception);
            }
        });
    }

    internal static unsafe nuint GetGlobalAddress(nint ptrAddress) => (nuint)(*(int*)ptrAddress + ptrAddress + 4);

    internal static unsafe bool TryRead<T>(nint address, out T value)
        where T : unmanaged
    {
        value = default;
        if (!IsReadable(address, (nuint)sizeof(T)))
        {
            return false;
        }

        value = *(T*)address;
        return true;
    }

    internal static unsafe bool TryWrite<T>(nint address, T value)
        where T : unmanaged
    {
        if (!IsWritable(address, (nuint)sizeof(T)))
        {
            return false;
        }

        *(T*)address = value;
        return true;
    }

    internal static bool IsReadable(nint address, nuint size = 1) => ValidateRange(address, size, requireWritable: false);

    internal static bool IsWritable(nint address, nuint size = 1) => ValidateRange(address, size, requireWritable: true);

    private static bool ValidateRange(nint address, nuint size, bool requireWritable)
    {
        if (address == 0 || size == 0)
        {
            return false;
        }

        ulong current = (ulong)(nuint)address;
        ulong remaining = (ulong)size;

        if (current < 0x10000)
        {
            return false;
        }

        while (remaining > 0)
        {
            if (VirtualQuery((nint)(nuint)current, out MemoryBasicInformation info, (nuint)Marshal.SizeOf<MemoryBasicInformation>()) == 0)
            {
                return false;
            }

            if (info.State != MemCommit || (info.Protect & PageGuard) != 0 || (info.Protect & PageNoAccess) != 0)
            {
                return false;
            }

            if (requireWritable)
            {
                uint protection = info.Protect & 0xFF;
                if (protection != PageReadWrite && protection != PageWriteCopy && protection != PageExecuteReadWrite && protection != PageExecuteWriteCopy)
                {
                    return false;
                }
            }

            ulong baseAddress = (ulong)(nuint)info.BaseAddress;
            ulong regionSize = (ulong)info.RegionSize;
            if (regionSize == 0 || current < baseAddress)
            {
                return false;
            }

            ulong regionEnd;
            try
            {
                regionEnd = checked(baseAddress + regionSize);
            }
            catch
            {
                return false;
            }

            if (current >= regionEnd)
            {
                return false;
            }

            ulong available = regionEnd - current;
            if (available >= remaining)
            {
                return true;
            }

            remaining -= available;
            current = regionEnd;
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public nint BaseAddress;
        public nint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint VirtualQuery(nint lpAddress, out MemoryBasicInformation lpBuffer, nuint dwLength);

}
