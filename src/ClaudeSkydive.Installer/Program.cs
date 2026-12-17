using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace ClaudeSkydive.Installer;

/// <summary>
/// claude-skydive-install install &lt;path\to\ClaudeSkydiveVhf.inf&gt;
/// claude-skydive-install uninstall
/// claude-skydive-install status
/// claude-skydive-install set-count &lt;1-16&gt;
/// The same steps devcon performs for a root-enumerated device, without needing devcon.
/// </summary>
internal static class Program
{
    private const string HardwareId = @"Root\ClaudeSkydiveVhf";

    private static int Main(string[] args)
    {
        try
        {
            switch (args.FirstOrDefault()?.ToLowerInvariant())
            {
                case "install" when args.Length == 2: return Install(Path.GetFullPath(args[1]));
                case "uninstall": return Uninstall();
                case "status": return Status();
                case "set-count" when args.Length == 2 && int.TryParse(args[1], out var n) && n is >= 1 and <= 16: return SetCount(n);
                default:
                    Console.Error.WriteLine("usage: claude-skydive-install install <ClaudeSkydiveVhf.inf> | uninstall | status | set-count <1-16>");
                    return 64;
            }
        }
        catch (Win32Exception ex)
        {
            Console.Error.WriteLine($"Failed: {ex.Message} (0x{ex.NativeErrorCode:X8})");
            if (ex.NativeErrorCode == unchecked((int)0xE0000242))
                Console.Error.WriteLine("Windows refused the driver signature. Turn on test signing (bcdedit /set testsigning on, then reboot) and trust the test certificate (scripts\\install-driver.ps1 does both).");
            return 1;
        }
    }

    private static int Install(string inf)
    {
        if (!File.Exists(inf)) { Console.Error.WriteLine($"No INF at {inf}."); return 2; }
        if (FindDevices().Count == 0)
        {
            var className = new StringBuilder(64);
            if (!Native.SetupDiGetINFClass(inf, out var classGuid, className, className.Capacity, out _)) throw new Win32Exception();
            var set = Native.SetupDiCreateDeviceInfoList(ref classGuid, IntPtr.Zero);
            if (set == Native.Invalid) throw new Win32Exception();
            try
            {
                var dev = Native.NewDevInfo();
                if (!Native.SetupDiCreateDeviceInfo(set, className.ToString(), ref classGuid, null, IntPtr.Zero, Native.DICD_GENERATE_ID, ref dev))
                    throw new Win32Exception();
                var ids = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
                if (!Native.SetupDiSetDeviceRegistryProperty(set, ref dev, Native.SPDRP_HARDWAREID, ids, ids.Length)) throw new Win32Exception();
                if (!Native.SetupDiCallClassInstaller(Native.DIF_REGISTERDEVICE, set, ref dev)) throw new Win32Exception();
                Console.WriteLine("Created the root device.");
            }
            finally { Native.SetupDiDestroyDeviceInfoList(set); }
        }
        else Console.WriteLine("The root device already exists; updating its driver.");

        if (!Native.UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, inf, Native.INSTALLFLAG_FORCE, out var reboot))
            throw new Win32Exception();
        Console.WriteLine(reboot ? "Installed. Windows asks for a restart before the driver loads." : "Installed and started.");
        return 0;
    }

    private static int Uninstall()
    {
        var removed = 0;
        WithDevices((set, dev) =>
        {
            if (!Native.SetupDiCallClassInstaller(Native.DIF_REMOVE, set, ref dev)) throw new Win32Exception();
            removed++;
        });
        Console.WriteLine(removed == 0 ? "No claude-skydive device was installed." :
            $"Removed {removed} device(s). To remove the driver package too: pnputil /enum-drivers, then pnputil /delete-driver oemNN.inf for ClaudeSkydiveVhf.inf.");
        return 0;
    }

    private static int Status()
    {
        var found = FindDevices();
        if (found.Count == 0) { Console.WriteLine("Not installed."); return 3; }
        foreach (var (_, count) in found)
            Console.WriteLine($"Installed. CursorCount = {(count?.ToString() ?? "default (4)")}. Start skydived.exe; its tray menu shows which backend is in use.");
        return 0;
    }

    private static int SetCount(int n)
    {
        var done = 0;
        WithDevices((set, dev) =>
        {
            var key = Native.SetupDiOpenDevRegKey(set, ref dev, Native.DICS_FLAG_GLOBAL, 0, Native.DIREG_DEV, Native.KEY_SET_VALUE | Native.KEY_QUERY_VALUE);
            if (key == Native.Invalid) throw new Win32Exception();
            try
            {
                var value = BitConverter.GetBytes(n);
                var rc = Native.RegSetValueEx(key, "CursorCount", 0, Native.REG_DWORD, value, value.Length);
                if (rc != 0) throw new Win32Exception(rc);
            }
            finally { Native.RegCloseKey(key); }

            // Restart the device so the driver creates the new number of virtual mice.
            var change = new Native.SP_PROPCHANGE_PARAMS
            {
                ClassInstallHeader = new Native.SP_CLASSINSTALL_HEADER { cbSize = (uint)Marshal.SizeOf<Native.SP_CLASSINSTALL_HEADER>(), InstallFunction = Native.DIF_PROPERTYCHANGE },
                StateChange = Native.DICS_PROPCHANGE, Scope = Native.DICS_FLAG_GLOBAL, HwProfile = 0,
            };
            if (!Native.SetupDiSetClassInstallParams(set, ref dev, ref change, Marshal.SizeOf<Native.SP_PROPCHANGE_PARAMS>())) throw new Win32Exception();
            if (!Native.SetupDiCallClassInstaller(Native.DIF_PROPERTYCHANGE, set, ref dev)) throw new Win32Exception();
            done++;
        });
        Console.WriteLine(done == 0 ? "Not installed." : $"CursorCount set to {n} and the device restarted. Restart skydived.exe to pick it up.");
        return done == 0 ? 3 : 0;
    }

    private static List<(uint DevInst, int? Count)> FindDevices()
    {
        var list = new List<(uint, int?)>();
        WithDevices((set, dev) =>
        {
            int? count = null;
            var key = Native.SetupDiOpenDevRegKey(set, ref dev, Native.DICS_FLAG_GLOBAL, 0, Native.DIREG_DEV, Native.KEY_QUERY_VALUE);
            if (key != Native.Invalid)
            {
                var buffer = new byte[4];
                var size = 4;
                if (Native.RegQueryValueEx(key, "CursorCount", IntPtr.Zero, out _, buffer, ref size) == 0) count = BitConverter.ToInt32(buffer);
                Native.RegCloseKey(key);
            }
            list.Add((dev.DevInst, count));
        });
        return list;
    }

    /// <summary>Calls <paramref name="action"/> for every device (present or not) with our hardware id.</summary>
    private static void WithDevices(Action<IntPtr, Native.SP_DEVINFO_DATA> action)
    {
        var set = Native.SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, Native.DIGCF_ALLCLASSES);
        if (set == Native.Invalid) throw new Win32Exception();
        try
        {
            for (uint i = 0; ; i++)
            {
                var dev = Native.NewDevInfo();
                if (!Native.SetupDiEnumDeviceInfo(set, i, ref dev)) break;
                var buffer = new byte[2048];
                if (!Native.SetupDiGetDeviceRegistryProperty(set, ref dev, Native.SPDRP_HARDWAREID, out _, buffer, buffer.Length, out var used)) continue;
                var ids = Encoding.Unicode.GetString(buffer, 0, Math.Max(0, used)).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (ids.Any(id => id.Equals(HardwareId, StringComparison.OrdinalIgnoreCase))) action(set, dev);
            }
        }
        finally { Native.SetupDiDestroyDeviceInfoList(set); }
    }
}

internal static class Native
{
    public static readonly IntPtr Invalid = new(-1);
    public const uint DICD_GENERATE_ID = 0x1, DIGCF_ALLCLASSES = 0x4;
    public const uint SPDRP_HARDWAREID = 0x1;
    public const uint DIF_REMOVE = 0x5, DIF_PROPERTYCHANGE = 0x12, DIF_REGISTERDEVICE = 0x19;
    public const uint DICS_PROPCHANGE = 0x3, DICS_FLAG_GLOBAL = 0x1, DIREG_DEV = 0x1;
    public const uint INSTALLFLAG_FORCE = 0x1;
    public const uint KEY_QUERY_VALUE = 0x1, KEY_SET_VALUE = 0x2, REG_DWORD = 4;

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_DEVINFO_DATA { public uint cbSize; public Guid ClassGuid; public uint DevInst; public IntPtr Reserved; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_CLASSINSTALL_HEADER { public uint cbSize; public uint InstallFunction; }

    [StructLayout(LayoutKind.Sequential)]
    public struct SP_PROPCHANGE_PARAMS { public SP_CLASSINSTALL_HEADER ClassInstallHeader; public uint StateChange; public uint Scope; public uint HwProfile; }

    public static SP_DEVINFO_DATA NewDevInfo() => new() { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiGetINFClass(string inf, out Guid classGuid, StringBuilder className, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr parent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiCreateDeviceInfo(IntPtr set, string name, ref Guid classGuid, string? description, IntPtr parent, uint flags, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiSetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property, byte[] buffer, int size);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA data, uint property, out uint type, byte[] buffer, int size, out int required);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiCallClassInstaller(uint function, IntPtr set, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiSetClassInstallParams(IntPtr set, ref SP_DEVINFO_DATA data, ref SP_PROPCHANGE_PARAMS parameters, int size);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string? enumerator, IntPtr parent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern IntPtr SetupDiOpenDevRegKey(IntPtr set, ref SP_DEVINFO_DATA data, uint scope, uint profile, uint keyType, uint access);

    [DllImport("setupapi.dll", SetLastError = true)]
    public static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool UpdateDriverForPlugAndPlayDevices(IntPtr parent, string hardwareId, string inf, uint flags, out bool reboot);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegSetValueEx(IntPtr key, string name, int reserved, uint type, byte[] data, int size);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    public static extern int RegQueryValueEx(IntPtr key, string name, IntPtr reserved, out uint type, byte[] data, ref int size);

    [DllImport("advapi32.dll")]
    public static extern int RegCloseKey(IntPtr key);
}
