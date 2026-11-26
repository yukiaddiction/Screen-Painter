namespace Screen_Painter.ViewModels;

/// <summary>
/// Staggered "bento" card heights for the Browse and Gallery grids. GridItemsLayout forces both
/// cells of a row to the taller height, so the stagger is keyed per row, not per item.
/// </summary>
internal static class BentoRhythm
{
    public const double Tall = 268;
    public const double Short = 196;
    public const int Columns = 2;

    /// <summary>Row number is index / Columns; even rows are tall, odd rows short.</summary>
    public static double ForIndex(int index) => ((index / Columns) % 2 == 0) ? Tall : Short;
}
