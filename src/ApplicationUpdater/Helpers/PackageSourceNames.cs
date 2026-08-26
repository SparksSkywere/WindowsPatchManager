using ApplicationUpdater.Models;

namespace ApplicationUpdater.Helpers;

/// <summary>Canonical Source-column labels for package managers and native updaters.</summary>
public static class PackageSourceNames
{
    public static string For(PackageSource source) => source switch
    {
        PackageSource.Winget => "winget",
        PackageSource.Chocolatey => "chocolatey",
        PackageSource.Registry => "Windows",
        PackageSource.GitHub => "GitHub",
        PackageSource.WindowsUpdate => "Windows Update",
        PackageSource.Driver => "Driver",
        PackageSource.MicrosoftStore => "Microsoft Store",
        PackageSource.Wsl => "WSL",
        PackageSource.Office => "Microsoft Office",
        PackageSource.Appx => "Appx",
        PackageSource.VsCode => "VS Code",
        PackageSource.Scoop => "Scoop",
        PackageSource.VisualStudio => "Visual Studio",
        PackageSource.DotNetTool => ".NET tool",
        PackageSource.PowerShellGallery => "PowerShell Gallery",
        _ => "Windows"
    };

    /// <summary>
    /// Dedicated updaters that must not be overwritten by winget/Chocolatey matching.
    /// </summary>
    public static bool IsDedicatedUpdater(PackageSource source) => source is
        PackageSource.Wsl or
        PackageSource.Office or
        PackageSource.VsCode or
        PackageSource.Appx or
        PackageSource.Scoop or
        PackageSource.VisualStudio or
        PackageSource.DotNetTool or
        PackageSource.PowerShellGallery or
        PackageSource.GitHub or
        PackageSource.WindowsUpdate or
        PackageSource.Driver;

    /// <summary>AvailableVersion is a label (Latest, Channel latest) rather than semver.</summary>
    public static bool UsesNonSemverAvailableLabel(PackageSource source) => source is
        PackageSource.Wsl or
        PackageSource.Office;

    public static int DedupPriority(PackageSource source) => source switch
    {
        PackageSource.VsCode => 0,
        PackageSource.VisualStudio => 0,
        PackageSource.Appx => 1,
        PackageSource.MicrosoftStore => 1,
        PackageSource.Wsl => 1,
        PackageSource.Office => 1,
        PackageSource.GitHub => 1,
        PackageSource.Scoop => 2,
        PackageSource.DotNetTool => 2,
        PackageSource.PowerShellGallery => 2,
        PackageSource.Winget => 2,
        PackageSource.Chocolatey => 3,
        PackageSource.Registry => 4,
        _ => 5
    };
}
