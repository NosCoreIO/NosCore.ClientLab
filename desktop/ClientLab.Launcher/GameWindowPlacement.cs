using System.Text.Json.Nodes;

namespace NosCore.ClientLab.Launcher;

/// <summary>What the game window remembers between sessions: the resolution the game last reported and, once the
/// player has had the window open, where it was and how large (screen pixels for the position, window units for the size).</summary>
public sealed record GameWindowPlacement(int Width, int Height, int? X = null, int? Y = null, double? WindowWidth = null, double? WindowHeight = null, bool Maximized = false)
{
    public bool HasResolution => Width >= 320 && Height >= 240;
    public bool HasBounds => X is not null && Y is not null && WindowWidth >= 320 && WindowHeight >= 240;

    public static GameWindowPlacement? Read(JsonObject? saved)
    {
        if (saved is null) return null;
        try
        {
            int? Int(string key) => saved[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;
            double? Real(string key) => saved[key] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;
            return new(Int("width") ?? 0, Int("height") ?? 0, Int("x"), Int("y"), Real("window_width"), Real("window_height"),
                saved["maximized"] is JsonValue maximized && maximized.TryGetValue<bool>(out var flag) && flag);
        }
        catch (Exception) { return null; }
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["width"] = Width, ["height"] = Height };
        if (HasBounds) { json["x"] = X; json["y"] = Y; json["window_width"] = WindowWidth; json["window_height"] = WindowHeight; }
        if (Maximized) json["maximized"] = true;
        return json;
    }

    /// <summary>Whether the remembered title bar is still on one of the screens (a monitor may have been unplugged or
    /// rearranged since), so the window does not open where the player cannot reach it.</summary>
    public bool IsOnScreen(IEnumerable<(int X, int Y, int Width, int Height)> workingAreas, double scaling)
    {
        if (!HasBounds) return false;
        var left = X!.Value; var top = Y!.Value;
        var right = left + (int)(WindowWidth!.Value * scaling);
        return workingAreas.Any(area =>
            top >= area.Y && top + 24 <= area.Y + area.Height &&
            Math.Min(right, area.X + area.Width) - Math.Max(left, area.X) >= 120);
    }
}
