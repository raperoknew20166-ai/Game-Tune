using System.Text.Json.Serialization;

namespace GameTune.Storage;

public sealed record WindowLayout(string Display, int X, int Y, int Width, int Height, int Dpi, bool Maximized = false)
{
    [JsonIgnore]
    public bool IsValid => Display is { Length: > 11 and <= 18 } &&
        Display.StartsWith(@"\\.\DISPLAY", StringComparison.OrdinalIgnoreCase) &&
        Display.AsSpan(11).IndexOfAnyExceptInRange('0', '9') < 0 &&
        X is >= -50_000 and <= 50_000 && Y is >= -50_000 and <= 50_000 &&
        Width is >= 1 and <= 50_000 && Height is >= 1 and <= 50_000 && Dpi is >= 72 and <= 768;
}

public readonly record struct DisplayWorkArea(string Id, int Left, int Top, int Width, int Height, bool Primary);
public readonly record struct WindowPixelBounds(int Left, int Top, int Width, int Height);

public static class WindowLayoutPolicy
{
    public static DisplayWorkArea? Select(IReadOnlyList<DisplayWorkArea> displays, WindowLayout? saved, bool secondaryOnly = false)
    {
        DisplayWorkArea? primary = null, first = null;
        foreach (var display in displays)
        {
            if (display.Width <= 0 || display.Height <= 0 || secondaryOnly && display.Primary)
                continue;
            first ??= display;
            if (display.Primary) primary ??= display;
            if (saved is { IsValid: true } && StringComparer.OrdinalIgnoreCase.Equals(display.Id, saved.Display))
                return display;
        }
        return primary ?? first;
    }

    public static WindowPixelBounds Fit(DisplayWorkArea display, WindowLayout? saved, int dpi)
    {
        if (display.Width <= 0 || display.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(display));
        dpi = dpi is >= 72 and <= 768 ? dpi : 96;
        var reuse = saved is { IsValid: true } && StringComparer.OrdinalIgnoreCase.Equals(display.Id, saved.Display);
        var minimumWidth = Math.Min(display.Width, Scale(680, 96));
        var minimumHeight = Math.Min(display.Height, Scale(430, 96));
        var width = Math.Clamp(reuse ? Scale(saved!.Width, saved.Dpi) : Scale(1100, 96), minimumWidth, display.Width);
        var height = Math.Clamp(reuse ? Scale(saved!.Height, saved.Dpi) : Scale(720, 96), minimumHeight, display.Height);
        var offsetX = reuse ? Math.Clamp(Scale(saved!.X, saved.Dpi), 0, display.Width - width) : (display.Width - width) / 2;
        var offsetY = reuse ? Math.Clamp(Scale(saved!.Y, saved.Dpi), 0, display.Height - height) : (display.Height - height) / 2;
        return new(display.Left + offsetX, display.Top + offsetY, width, height);

        int Scale(int value, int from) => (int)Math.Round(value * (dpi / (double)from));
    }
}
