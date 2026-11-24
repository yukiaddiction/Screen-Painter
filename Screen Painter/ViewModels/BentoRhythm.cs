namespace Screen_Painter.ViewModels;

/// <summary>
/// Drives the staggered "bento" rhythm shared by the Browse collection grid and the Gallery
/// picture grid.
/// </summary>
/// <remarks>
/// <see cref="Microsoft.Maui.Controls.GridItemsLayout"/> has no per-item span, and both cells of
/// a row are forced to the height of the taller one. The rhythm is therefore keyed on the ROW
/// rather than on the item: neighbouring cards always share a height, and the stagger appears as
/// alternating tall/short rows instead of as a hole beside the shorter card.
/// </remarks>
internal static class BentoRhythm
{
    public const double Tall = 268;
    public const double Short = 196;
    public const int Columns = 2;

    public static double ForIndex(int index) => ((index / Columns) % 2 == 0) ? Tall : Short;
}
