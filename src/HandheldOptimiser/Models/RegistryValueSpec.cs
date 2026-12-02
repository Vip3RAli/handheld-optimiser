using Microsoft.Win32;

namespace HandheldOptimiser.Models;

public enum RegistryRoot
{
    LocalMachine,
    CurrentUser,
    ClassesRoot,
    Users
}

/// <summary>
/// The known-good Windows default for a registry value, used when undoing a tweak that has no
/// recorded undo snapshot (for example, when the setting was changed outside this app).
/// </summary>
public sealed record RegistryDefault(bool ValueExisted, object? Value = null, RegistryValueKind? Kind = null)
{
    public static RegistryDefault Absent { get; } = new(false);

    public static RegistryDefault Of(object value, RegistryValueKind? kind = null) => new(true, value, kind);

    public RegistryValueSnapshot ToSnapshot(RegistryValueSpec spec)
    {
        if (!ValueExisted)
        {
            return new RegistryValueSnapshot
            {
                Root = spec.Root,
                SubKey = spec.SubKey,
                ValueName = spec.ValueName,
                KeyExisted = true,
                ValueExisted = false
            };
        }

        var kind = Kind ?? spec.Kind;
        return new RegistryValueSnapshot
        {
            Root = spec.Root,
            SubKey = spec.SubKey,
            ValueName = spec.ValueName,
            KeyExisted = true,
            ValueExisted = true,
            OriginalKind = kind,
            OriginalValue = Services.RegistryHelper.SerialiseValue(Value!, kind)
        };
    }
}

/// <summary>
/// A single registry value a tweak wants to own, expressed as "this is the value I want it to have".
/// </summary>
public sealed record RegistryValueSpec(
    RegistryRoot Root,
    string SubKey,
    string ValueName,
    object DesiredValue,
    RegistryValueKind Kind = RegistryValueKind.DWord,
    RegistryDefault? DefaultValue = null)
{
    public string DisplayPath => $"{RootShortName}\\{SubKey}\\{ValueName}";

    public string RootShortName => Root switch
    {
        RegistryRoot.LocalMachine => "HKLM",
        RegistryRoot.CurrentUser => "HKCU",
        RegistryRoot.ClassesRoot => "HKCR",
        RegistryRoot.Users => "HKU",
        _ => Root.ToString()
    };
}

/// <summary>
/// What a registry value looked like before we touched it, so the change can be undone exactly,
/// including undoing it back to "this value did not exist", which is not the same as "it was zero".
/// </summary>
public sealed class RegistryValueSnapshot
{
    public RegistryRoot Root { get; set; }
    public string SubKey { get; set; } = string.Empty;
    public string ValueName { get; set; } = string.Empty;

    public bool KeyExisted { get; set; }
    public bool ValueExisted { get; set; }

    /// <summary>Serialised form of the original value; null when the value did not exist.</summary>
    public string? OriginalValue { get; set; }
    public RegistryValueKind OriginalKind { get; set; } = RegistryValueKind.Unknown;
}
