using System.Windows.Input;

namespace XXB.Desktop.Session;

internal readonly record struct ModuleHotkey(Key Key, ModifierKeys Modifiers)
{
    public static ModuleHotkey StopAllDefault { get; } = new(Key.K, ModifierKeys.Alt);

    public bool IsSupported()
    {
        const ModifierKeys supported = ModifierKeys.Control | ModifierKeys.Alt | ModifierKeys.Shift;
        if ((Modifiers & ~supported) != 0 || Key == Key.F12 || (Key == Key.F4 && Modifiers == ModifierKeys.Alt))
            return false;

        return Key is (>= Key.F1 and <= Key.F24) or (>= Key.A and <= Key.Z) or (>= Key.D0 and <= Key.D9);
    }

    internal string KeyLabel => Key is >= Key.D0 and <= Key.D9 ? $"{Key - Key.D0}" : Key.ToString();

    internal string ModifierLabel
    {
        get
        {
            var ctrl = Modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "";
            var alt = Modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "";
            var shift = Modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "";
            return (ctrl + alt + shift).TrimEnd('+');
        }
    }

    public override string ToString() => Modifiers == ModifierKeys.None ? KeyLabel : $"{ModifierLabel}+{KeyLabel}";
}
