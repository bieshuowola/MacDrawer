namespace MacDrawer;

internal sealed class ShortcutBinding : IEquatable<ShortcutBinding>
{
    internal const int MaxKeys = 4;
    readonly int[] keys;

    ShortcutBinding(int[] keys) => this.keys = keys;

    internal int Count => keys.Length;
    internal bool IsSingle => keys.Length == 1;
    internal IReadOnlyList<int> Keys => keys;
    internal int[] ToArray() => (int[])keys.Clone();
    internal string Display => string.Join(" + ", keys.Select(Native.KeyName));
    internal bool NeedsMenuMask => keys.Contains(0x12) || keys.Contains(0x5B);

    internal static bool IsModifier(int key) => key is 0x10 or 0x11 or 0x12 or 0x5B;

    internal static int Normalize(int key) => key switch
    {
        0xA0 or 0xA1 => 0x10, // Shift
        0xA2 or 0xA3 => 0x11, // Ctrl
        0xA4 or 0xA5 => 0x12, // Alt
        0x5C => 0x5B,         // Win
        _ => key
    };

    internal static bool CanRecord(int key) => IsModifier(key) || Native.IsShortcutBindingKey(key);

    internal static ShortcutBinding? Create(IEnumerable<int>? input)
    {
        if (input == null) return null;
        int[] normalized = input.Select(Normalize).Distinct().Take(MaxKeys + 1).ToArray();
        if (normalized.Length is 0 or > MaxKeys) return null;
        if (normalized.Any(key => !CanRecord(key))) return null;
        // Must contain at least one non-modifier key so bare modifier taps don't misfire.
        if (normalized.All(IsModifier)) return null;
        Array.Sort(normalized, (a, b) => SortOrder(a).CompareTo(SortOrder(b)));
        return new ShortcutBinding(normalized);
    }

    static int SortOrder(int key) => key switch
    {
        0x11 => 0, // Ctrl
        0x12 => 1, // Alt
        0x10 => 2, // Shift
        0x5B => 3, // Win
        _ => key + 4
    };

    // Two bindings conflict if identical OR if one is a subset of the other
    // (pressing the superset would pass through and fire the subset first).
    internal bool ConflictsWith(ShortcutBinding? other)
    {
        if (other == null) return false;
        if (Equals(other)) return true;
        return IsSubsetOf(other) || other.IsSubsetOf(this);
    }

    bool IsSubsetOf(ShortcutBinding other)
    {
        if (keys.Length > other.keys.Length) return false;
        foreach (int k in keys)
            if (!other.keys.Contains(k)) return false;
        return true;
    }

    internal bool MatchesExact(HashSet<int> normalizedDown)
    {
        if (normalizedDown.Count != keys.Length) return false;
        foreach (int member in keys)
            if (!normalizedDown.Contains(member)) return false;
        return true;
    }

    public bool Equals(ShortcutBinding? other) =>
        other != null && keys.Length == other.keys.Length && keys.SequenceEqual(other.keys);

    public override bool Equals(object? obj) => obj is ShortcutBinding other && Equals(other);

    public override int GetHashCode()
    {
        var hc = new HashCode();
        foreach (int k in keys) hc.Add(k);
        return hc.ToHashCode();
    }
}

internal enum ShortcutAction
{
    None,
    ToggleDrawer,
    TogglePin
}

internal readonly record struct ShortcutDecision(ShortcutAction Action, bool Consume = false, bool MaskMenu = false);

// Runs exclusively on the PointerHook STA thread.
internal sealed class ShortcutStateMachine
{
    // Swallowed presses may never appear in GetAsyncKeyState. Keep them through
    // repeats and bound stale ownership when no repeat or release is observed.
    internal const long ConsumedKeyIdleMs = 5000;
    static readonly int[] Modifiers = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5, 0x5B, 0x5C];
    readonly HashSet<int> physicalDown = new();
    readonly HashSet<int> normalizedScratch = new();
    readonly Dictionary<int, (ShortcutBinding Binding, long LastDown)> consumedDown = new();

    internal bool HasConsumedKeys => consumedDown.Count != 0;

    internal void Reset()
    {
        physicalDown.Clear();
        consumedDown.Clear();
    }

    internal ShortcutDecision FeedKeyDown(int rawVk, ShortcutBinding? toggle, ShortcutBinding? pin,
        long now, Func<int, bool> isKeyDown, Func<ShortcutBinding, bool> canConsume)
    {
        // Async state is the state *before* the current hook event.
        physicalDown.RemoveWhere(key =>
        {
            if (!consumedDown.TryGetValue(key, out var press)) return !isKeyDown(key);
            if (now - press.LastDown < ConsumedKeyIdleMs) return false;
            consumedDown.Remove(key);
            return true;
        });

        if (consumedDown.TryGetValue(rawVk, out var owned))
        {
            if (!canConsume(owned.Binding))
            {
                // The foreground can become fullscreen during a held shortcut.
                Reset();
                return default;
            }
            consumedDown[rawVk] = (owned.Binding, now);
            return new(ShortcutAction.None, Consume: true);
        }

        // A completing edge must be a fresh non-modifier press. An already
        // down key can also be a repeat observed after installing the hook.
        if (isKeyDown(rawVk) || !physicalDown.Add(rawVk) || ShortcutBinding.IsModifier(ShortcutBinding.Normalize(rawVk)))
            return default;
        if (toggle == null && pin == null) return default;

        // Recover a modifier pressed before hook installation or desktop return.
        foreach (int modifier in Modifiers)
            if (isKeyDown(modifier)) physicalDown.Add(modifier);
        normalizedScratch.Clear();
        foreach (int key in physicalDown)
            normalizedScratch.Add(ShortcutBinding.Normalize(key));

        bool matchesToggle = toggle?.MatchesExact(normalizedScratch) == true;
        var binding = matchesToggle ? toggle : pin?.MatchesExact(normalizedScratch) == true ? pin : null;
        if (binding == null) return default;
        if (!canConsume(binding))
        {
            Reset();
            return default;
        }

        consumedDown.Add(rawVk, (binding, now));
        return new(matchesToggle ? ShortcutAction.ToggleDrawer : ShortcutAction.TogglePin,
            Consume: true, MaskMenu: binding.NeedsMenuMask);
    }

    internal bool FeedKeyUp(int rawVk, Func<ShortcutBinding, bool> canConsume)
    {
        physicalDown.Remove(rawVk);
        if (!consumedDown.Remove(rawVk, out var press)) return false;
        if (canConsume(press.Binding)) return true;
        Reset();
        return false;
    }
}
