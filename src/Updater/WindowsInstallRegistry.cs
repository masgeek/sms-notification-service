using System.Runtime.Versioning;
using FeeSyncer.Shared;
using Microsoft.Win32;

namespace FeeSyncer.Updater;

[SupportedOSPlatform("windows")]
internal sealed class WindowsInstallRegistry : IInstallRegistry
{
    public bool KeyExists(string subKey, RegistryViewKind view)
    {
        using var key = Open(subKey, view, writable: false);
        return key is not null;
    }

    public string? GetString(string subKey, string name, RegistryViewKind view)
    {
        using var key = Open(subKey, view, writable: false);
        return key?.GetValue(name) as string;
    }

    public void SetString(string subKey, string name, string value, RegistryViewKind view)
    {
        using var key = Open(subKey, view, writable: true)
            ?? throw new InvalidOperationException($"Registry key HKLM\\{subKey} does not exist.");
        key.SetValue(name, value, RegistryValueKind.String);
    }

    private static RegistryKey? Open(string subKey, RegistryViewKind view, bool writable)
    {
        using var hive = RegistryKey.OpenBaseKey(
            RegistryHive.LocalMachine,
            view == RegistryViewKind.Registry64 ? RegistryView.Registry64 : RegistryView.Registry32);
        return hive.OpenSubKey(subKey, writable);
    }
}
