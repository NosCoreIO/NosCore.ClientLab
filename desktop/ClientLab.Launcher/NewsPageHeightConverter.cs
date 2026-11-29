using System.Globalization;
using Avalonia.Data.Converters;

namespace NosCore.ClientLab.Launcher;

/// <summary>Sizes the news carousel to its width (two rows of 444x250 pictures with titles), but never taller than the
/// column leaves once the hero title has its room: on a short window the pictures crop instead.</summary>
public sealed class NewsPageHeightConverter : IMultiValueConverter
{
    public const double HeroRoom = 190, Minimum = 150;

    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture) =>
        Height(values.Count > 0 ? values[0] as double? : null, values.Count > 1 ? values[1] as double? : null);

    public static double Height(double? width, double? available)
    {
        var height = width is { } w && double.IsFinite(w) ? Math.Max(0, w / 2 - 10) * 250 / 444 * 2 + Minimum : Minimum;
        if (available is { } room && double.IsFinite(room) && room > 0) height = Math.Min(height, Math.Max(Minimum, room - HeroRoom));
        return height;
    }
}
