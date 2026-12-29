using System.Runtime.InteropServices;

namespace Sillshot.ScrollCapture;

internal static class ScrollDisplay
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? device, int index, ref DisplayDevice info, uint flags);

    // Streaming adapters present the captured desktop, not the local DWM surface.
    // Match only the adapter driving the selected monitor, not every installed adapter.
    internal static bool IsStreamed(string deviceName)
    {
        for (int i = 0; ; i++)
        {
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevices(null, i, ref device, 0)) return false;
            if (!string.Equals(device.Name, deviceName, StringComparison.OrdinalIgnoreCase)) continue;
            return IsStreamedAdapter(device.Description, device.Id);
        }
    }

    internal static bool IsStreamedAdapter(string? description, string? deviceId)
    {
        static bool Match(string? value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            return value.Contains("Virtual Display", StringComparison.OrdinalIgnoreCase)
                || value.Contains("GameViewer", StringComparison.OrdinalIgnoreCase)
                || value.Contains("Indirect Display", StringComparison.OrdinalIgnoreCase)
                || value.Contains("Parsec", StringComparison.OrdinalIgnoreCase)
                || value.Contains("Spacedesk", StringComparison.OrdinalIgnoreCase)
                || value.Contains("IddDriver", StringComparison.OrdinalIgnoreCase)
                || value.Contains("IddSample", StringComparison.OrdinalIgnoreCase)
                || value.Contains("Sunshine", StringComparison.OrdinalIgnoreCase);
        }

        return Match(description) || Match(deviceId);
    }
}
