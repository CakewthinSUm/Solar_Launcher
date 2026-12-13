using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Solar.Core.Java;

/// <summary>
/// 通过 advapi32 P/Invoke 读取 Windows 注册表中的 Java 安装目录。
/// <para>
/// <c>Solar.Core</c> 的目标框架是跨平台的 <c>net8.0</c>，不引入 <c>Microsoft.Win32.Registry</c> 包；
/// 所有调用受 <see cref="OperatingSystem.IsWindows"/> 保护。
/// </para>
/// </summary>
internal static class WindowsRegistryReader
{
    private static readonly IntPtr HKeyLocalMachine = new(unchecked((int)0x80000002));

    private const int ErrorSuccess = 0;
    private const int ErrorNoMoreItems = 259;
    private const int KeyRead = 0x20019;
    private const int KeyWow6464Key = 0x0100;
    private const int KeyWow6432Key = 0x0200;
    private const uint RegSz = 1;
    private const uint RegExpandSz = 2;

    private static readonly string[] RegistryRoots =
    [
        @"SOFTWARE\JavaSoft\Java Runtime Environment",
        @"SOFTWARE\JavaSoft\Java Development Kit",
        @"SOFTWARE\JavaSoft\JDK",
        @"SOFTWARE\JavaSoft\JRE",
        @"SOFTWARE\AdoptOpenJDK",
        @"SOFTWARE\Eclipse Adoptium",
        @"SOFTWARE\Eclipse Foundation",
        @"SOFTWARE\Microsoft\JDK",
        @"SOFTWARE\Azul Systems\Zulu",
        @"SOFTWARE\BellSoft\Liberica",
        @"SOFTWARE\Amazon\Corretto",
    ];

    private static readonly string[] ValueNames =
    [
        "JavaHome",
        "InstallationPath",
        "Path",
        "Home",
    ];

    public static IReadOnlyList<string> GetJavaExecutableCandidates()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var results = new List<string>();
        var views = new[] { KeyRead | KeyWow6464Key, KeyRead | KeyWow6432Key };

        foreach (var sam in views)
        {
            foreach (var root in RegistryRoots)
            {
                ScanKeyRecursive(HKeyLocalMachine, root, sam, depth: 0, maxDepth: 4, results);
            }
        }

        return results;
    }

    [SupportedOSPlatform("windows")]
    private static void ScanKeyRecursive(
        IntPtr parentKey,
        string subKeyPath,
        int samDesired,
        int depth,
        int maxDepth,
        List<string> results)
    {
        if (RegOpenKeyExW(parentKey, subKeyPath, 0, samDesired, out var hKey) != ErrorSuccess || hKey == IntPtr.Zero)
        {
            return;
        }

        try
        {
            foreach (var valueName in ValueNames)
            {
                var home = TryReadStringValue(hKey, valueName);
                if (!string.IsNullOrWhiteSpace(home))
                {
                    AddCandidateFromHome(home, results);
                }
            }

            if (depth >= maxDepth)
            {
                return;
            }

            foreach (var childName in EnumerateSubKeyNames(hKey))
            {
                ScanKeyRecursive(hKey, childName, samDesired, depth + 1, maxDepth, results);
            }
        }
        finally
        {
            RegCloseKey(hKey);
        }
    }

    private static void AddCandidateFromHome(string homePath, List<string> results)
    {
        var trimmed = homePath.Trim().Trim('"').TrimEnd('\\', '/');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return;
        }

        var exePath = trimmed.EndsWith(@"\bin", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(trimmed, "java.exe")
            : Path.Combine(trimmed, "bin", "java.exe");

        results.Add(exePath);
    }

    private static List<string> EnumerateSubKeyNames(IntPtr hKey)
    {
        var names = new List<string>();
        var buffer = new char[256];

        for (uint index = 0; ; index++)
        {
            var length = (uint)buffer.Length;
            var status = RegEnumKeyExW(
                hKey,
                index,
                buffer,
                ref length,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero,
                IntPtr.Zero);

            if (status == ErrorNoMoreItems)
            {
                break;
            }

            if (status == ErrorSuccess && length > 0)
            {
                names.Add(new string(buffer, 0, (int)length));
            }
            else if (status != ErrorSuccess)
            {
                break;
            }
        }

        return names;
    }

    private static string? TryReadStringValue(IntPtr hKey, string valueName)
    {
        uint size = 0;
        var status = RegQueryValueExW(hKey, valueName, IntPtr.Zero, out var type, null, ref size);
        if (status != ErrorSuccess || size == 0 || (type != RegSz && type != RegExpandSz))
        {
            return null;
        }

        var buffer = new byte[size];
        status = RegQueryValueExW(hKey, valueName, IntPtr.Zero, out type, buffer, ref size);
        if (status != ErrorSuccess || size < 2)
        {
            return null;
        }

        var raw = Encoding.Unicode.GetString(buffer, 0, (int)size).TrimEnd('\0');
        return type == RegExpandSz ? Environment.ExpandEnvironmentVariables(raw) : raw;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegOpenKeyExW(
        IntPtr hKey,
        string lpSubKey,
        uint ulOptions,
        int samDesired,
        out IntPtr phkResult);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegEnumKeyExW(
        IntPtr hKey,
        uint dwIndex,
        [Out] char[] lpName,
        ref uint lpcchName,
        IntPtr lpReserved,
        IntPtr lpClass,
        IntPtr lpcchClass,
        IntPtr lpftLastWriteTime);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegQueryValueExW(
        IntPtr hKey,
        string? lpValueName,
        IntPtr lpReserved,
        out uint lpType,
        [Out] byte[]? lpData,
        ref uint lpcbData);

    [DllImport("advapi32.dll")]
    private static extern int RegCloseKey(IntPtr hKey);
}
