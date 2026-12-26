using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Nexus.Runtime.Calls;

/// <summary>
/// Detects whether the current process has MSIX package identity without throwing exceptions.
/// Windows requires package identity (with the <c>phoneLineTransportManagement</c> capability)
/// to call <c>PhoneLineTransportDevice.RegisterApp()</c> for native Bluetooth HFP call audio.
/// </summary>
[SupportedOSPlatform("windows10.0.19041.0")]
public static class PackageIdentity
{
    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, StringBuilder? packageFullName);

    /// <summary>
    /// True when running inside an MSIX / Desktop Bridge package; false for plain EXE / unpackaged runs.
    /// </summary>
    public static bool HasPackageIdentity
    {
        get
        {
            uint length = 0;
            int result = GetCurrentPackageFullName(ref length, null);
            return result == ErrorInsufficientBuffer;
        }
    }

    /// <summary>
    /// Returns the package full name when packaged, or null when running unpackaged.
    /// </summary>
    public static string? CurrentPackageFullName
    {
        get
        {
            uint length = 0;
            int probe = GetCurrentPackageFullName(ref length, null);
            if (probe != ErrorInsufficientBuffer || length == 0)
            {
                return null;
            }

            var sb = new StringBuilder((int)length);
            int read = GetCurrentPackageFullName(ref length, sb);
            return read == 0 ? sb.ToString() : null;
        }
    }

    /// <summary>
    /// Returns the raw Win32 status code from <c>GetCurrentPackageFullName</c> (15700 = no package, 122 = packaged).
    /// </summary>
    public static int ProbeRawStatus()
    {
        uint length = 0;
        return GetCurrentPackageFullName(ref length, null);
    }

    public static bool IsUnpackagedError(int code) => code == AppModelErrorNoPackage;
}
