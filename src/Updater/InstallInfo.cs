using FeeSyncer.Shared;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace FeeSyncer.Updater;

/// <summary>
/// What the FeeSyncer installer records under <c>HKLM\SOFTWARE\Munywele\FeeSyncer</c>. The Updater is a
/// separate product, so this registry key is the only contract between the two installers.
/// </summary>
internal sealed record InstallInfo(string AppRoot, string? InstalledVersion, UpdateInstallerFlavor Flavor, int LayoutVersion, string MachineId)
{
    public const string KeyPath = @"SOFTWARE\Munywele\FeeSyncer";
    public const int SupportedLayoutVersion = 1;

    [SupportedOSPlatform("windows")]
    public static InstallInfo? Read(string? appRootOverride)
    {
        using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
        var appRoot = appRootOverride ?? key?.GetValue("InstallPath") as string;
        if (string.IsNullOrWhiteSpace(appRoot))
            return null;

        var flavor = string.Equals(key?.GetValue("Flavor") as string, "Framework", StringComparison.OrdinalIgnoreCase)
            ? UpdateInstallerFlavor.Framework
            : UpdateInstallerFlavor.SelfContained;
        var layout = key?.GetValue("LayoutVersion") is int value ? value : 0;
        return new InstallInfo(appRoot, key?.GetValue("InstalledVersion") as string, flavor, layout, ReadMachineId());
    }

    [SupportedOSPlatform("windows")]
    private static string ReadMachineId()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
        return key?.GetValue("MachineGuid") as string ?? Environment.MachineName;
    }
}
