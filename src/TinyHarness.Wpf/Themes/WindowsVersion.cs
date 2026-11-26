namespace TinyHarness.Wpf.Theming;

internal static class WindowsVersion
{
    // Windows 10 和 11 的主版本均为 10.0，按首个正式版本的构建号区分。
    public static bool IsWindows11OrLater { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
    public static bool IsWindows10 { get; } = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240)
        && !IsWindows11OrLater;
}
