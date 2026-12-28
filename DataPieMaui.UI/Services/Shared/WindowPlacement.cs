using System.Globalization;

namespace DataPieMaui.Services.Shared;

/// <summary>Where the window was when it closed, in screen pixels. A maximized window keeps the place it returns to.</summary>
public readonly record struct WindowPlacement(int X, int Y, int Width, int Height, bool Maximized = false)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{X},{Y},{Width},{Height},{(Maximized ? 1 : 0)}");

    /// <summary>Reads a saved place, or returns null when there is none that can be used.</summary>
    public static WindowPlacement? Parse(string? saved)
    {
        var parts = (saved ?? "").Split(',').Select(part => int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : (int?)null).ToArray();
        return parts is [{ } x, { } y, { } width and > 0, { } height and > 0, { } maximized] ? new(x, y, width, height, maximized == 1) : null;
    }

    /// <summary>Moves and shrinks the window so that all of it is inside the screen beside the taskbar.</summary>
    public WindowPlacement Fit(int left, int top, int width, int height, int minimumWidth = 0, int minimumHeight = 0)
    {
        int fittedWidth = Math.Min(Math.Max(Width, minimumWidth), width), fittedHeight = Math.Min(Math.Max(Height, minimumHeight), height);
        return this with { X = Math.Clamp(X, left, left + width - fittedWidth), Y = Math.Clamp(Y, top, top + height - fittedHeight), Width = fittedWidth, Height = fittedHeight };
    }
}
