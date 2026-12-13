namespace S2F.RaceDayCheckout.Core.Services;

/// <summary>
/// EU Display finish-clock frames, matched to the S2F Clock phone app.
/// Header is 48 4B. Start is A0. The sheet's 50 is brightness.
/// The clock notifies 04 after a key lands.
/// </summary>
public static class FinishClockProtocol
{
    public static readonly Guid ServiceId = Guid.Parse("0000fff0-0000-1000-8000-00805f9b34fb");
    public static readonly Guid CharacteristicId = Guid.Parse("0000fff1-0000-1000-8000-00805f9b34fb");

    public const byte Power = 0x28;
    public const byte Up = 0x4A;
    public const byte Edit = 0x62;
    public const byte Enter = 0x02;
    public const byte Down = 0x80;
    public const byte Start = 0xA0;
    public const byte Stop = 0x60;
    public const byte Brightness = 0x50;

    /// <summary>Digit keys 0–9. These are not ASCII.</summary>
    private static readonly byte[] DigitKeys =
    [
        0xAA, 0xB8, 0xF8, 0xB0, 0xD8, 0x88, 0xA8, 0x48, 0x9A, 0x10
    ];

    public readonly record struct Step(byte Key, int PauseMs);

    public static byte[] Frame(byte key) => [0x48, 0x4B, key, 0x04];

    /// <summary>Empty is 0. Hours for a display time go to 99. Minutes and seconds go to 59.</summary>
    public static bool TryParsePart(string? raw, int max, out int value, out string? error)
    {
        value = 0;
        error = null;
        var text = (raw ?? string.Empty).Trim();
        if (text.Length == 0)
            return true;
        if (text.Length > 2 || !IsDigits(text) || !int.TryParse(text, out value))
        {
            error = "Use one or two digits.";
            value = 0;
            return false;
        }

        if (value <= max)
            return true;

        error = max switch
        {
            99 => "Hours only go to 99.",
            23 => "Hours only go to 23.",
            _ => "Minutes and seconds only go to 59."
        };
        value = 0;
        return false;
    }

    /// <summary>Up, edit, six digits, enter. Does not press Start.</summary>
    public static Step[] CountUp(int hours, int minutes, int seconds) =>
        CountUpKeys(DigitKeysFor(hours, minutes, seconds));

    /// <summary>
    /// Forces up-mode to 00:00:00, then programs the countdown. Does not press Start.
    /// </summary>
    public static Step[] CountDown(int hours, int minutes, int seconds)
    {
        var cleared = CountUp(0, 0, 0);
        var remain = DigitKeysFor(hours, minutes, seconds);
        var steps = new Step[cleared.Length + 2 + remain.Length + 1];
        cleared.CopyTo(steps, 0);
        var n = cleared.Length;
        steps[n++] = new Step(Down, 600);
        steps[n++] = new Step(Edit, 600);
        for (var i = 0; i < remain.Length; i++)
            steps[n++] = new Step(remain[i], 350);
        steps[n] = new Step(Enter, 0);
        return steps;
    }

    private static Step[] CountUpKeys(byte[] digits)
    {
        var steps = new Step[2 + digits.Length + 1];
        steps[0] = new Step(Up, 600);
        steps[1] = new Step(Edit, 600);
        for (var i = 0; i < digits.Length; i++)
            steps[2 + i] = new Step(digits[i], 350);
        steps[^1] = new Step(Enter, 600);
        return steps;
    }

    private static byte[] DigitKeysFor(int hours, int minutes, int seconds)
    {
        var text = $"{hours:00}{minutes:00}{seconds:00}";
        var keys = new byte[6];
        for (var i = 0; i < 6; i++)
            keys[i] = DigitKeys[text[i] - '0'];
        return keys;
    }

    public static bool IsAck(ReadOnlySpan<byte> value) =>
        value.Length > 0 && value[0] == 0x04;

    public static string CleanName(string? name)
    {
        if (string.IsNullOrEmpty(name))
            return string.Empty;
        var kept = new char[name.Length];
        var n = 0;
        foreach (var ch in name)
        {
            if (ch < ' ')
                continue;
            kept[n++] = ch;
        }

        return new string(kept, 0, n).Trim();
    }

    /// <summary>Advertised name is 4 hex characters, sometimes prefixed with Race.</summary>
    public static bool IsClockName(string? name)
    {
        var cleaned = CleanName(name);
        if (cleaned.Length == 4 && IsHex(cleaned))
            return true;
        return cleaned.Length == 8
            && cleaned.StartsWith("Race", StringComparison.OrdinalIgnoreCase)
            && IsHex(cleaned.AsSpan(4));
    }

    public static string FormatBluetoothAddress(ulong address)
    {
        var raw = BitConverter.GetBytes(address);
        return string.Join(':', Enumerable.Range(0, 6).Select(i => raw[5 - i].ToString("X2")));
    }

    private static bool IsDigits(string text)
    {
        foreach (var ch in text)
        {
            if (ch < '0' || ch > '9')
                return false;
        }

        return true;
    }

    private static bool IsHex(ReadOnlySpan<char> text)
    {
        foreach (var ch in text)
        {
            var hex = (ch >= '0' && ch <= '9')
                || (ch >= 'A' && ch <= 'F')
                || (ch >= 'a' && ch <= 'f');
            if (!hex)
                return false;
        }

        return text.Length > 0;
    }
}
