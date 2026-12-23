using System.Runtime.InteropServices;
using System.Text;

namespace FluentDL.Helpers;

public class RuntimeHelper
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder? packageFullName);

    public const string DevelopmentPackageName = "DerekYang2.FluentDL.Dev";

    public static bool IsMSIX
    {
        get
        {
            var length = 0;

            return GetCurrentPackageFullName(ref length, null) != 15700L;
        }
    }

    public static bool IsDevPackage { get; } = DetectDevPackage();

    public static string AppDisplayName => IsDevPackage ? "FluentDL (Dev)" : "AppDisplayName".GetLocalized();

    private static bool DetectDevPackage()
    {
        try
        {
            return IsMSIX && Windows.ApplicationModel.Package.Current.Id.Name == DevelopmentPackageName;
        }
        catch
        {
            return false;
        }
    }
}
