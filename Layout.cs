namespace MacDrawer;

// All dimensions below are DIPs. Win32 placement is converted to physical pixels only at the boundary.
internal sealed record Layout(double WorkWidth, double WorkHeight, int Rows = 0, int RequestedColumns = 0, double DesktopIconDip = 48, int RequestedIconSizeDip = 0, double ScreenWidthDip = 0, double ScreenHeightDip = 0)
{
    public const int MinIconSizeDip = 32;
    public const int MaxIconSizeDip = 96;
    public const int IconSizeStepDip = 4;
    const int ReferenceIconDip = 60;
    const double ReferenceGridUnit = .92 * 1.18;

    public static int NormalizeIconSizeDip(int value)
    {
        if (value <= 0) return 0;
        int clamped = Math.Clamp(value, MinIconSizeDip, MaxIconSizeDip);
        int snapped = MinIconSizeDip + (int)Math.Round((clamped - MinIconSizeDip) / (double)IconSizeStepDip, MidpointRounding.AwayFromZero) * IconSizeStepDip;
        return Math.Clamp(snapped, MinIconSizeDip, MaxIconSizeDip);
    }

    public double Preference => Math.Clamp(Math.Sqrt(Math.Clamp(DesktopIconDip, 16, 256) / 48), .92, 1.10);
    public double DensityUnit => Math.Clamp(Math.Min(WorkWidth / 1920, WorkHeight / 1080), .84, 1.18) * Preference;
    public double Unit => .92 * DensityUnit;

    // Clean spacing above the Windows taskbar (no Dock bar underneath).
    public double DrawerBottomGap => 16 * DensityUnit;

    public int DefaultIconSizeDip => Math.Clamp((int)Math.Round(ReferenceIconDip *
        Math.Min((ScreenWidthDip > 0 ? ScreenWidthDip : WorkWidth) / 2560,
                 (ScreenHeightDip > 0 ? ScreenHeightDip : WorkHeight) / 1440),
        MidpointRounding.AwayFromZero), MinIconSizeDip, MaxIconSizeDip);
    public bool UsesCustomIconSize => RequestedIconSizeDip > 0;
    public double DrawerIcon => UsesCustomIconSize ? NormalizeIconSizeDip(RequestedIconSizeDip) : DefaultIconSizeDip;
    double DefaultGridUnit => ReferenceGridUnit * DrawerIcon / ReferenceIconDip;
    double IconScale => DrawerIcon / (ReferenceIconDip * Unit);
    double GridWidthBudget => WorkWidth - Math.Max(40 * Unit, 2 * SoftContour.Pad) - 2 * Chrome - ScrollReserve;
    double GridHeightBudget => Math.Max(1, WorkHeight - DrawerBottomGap - SoftContour.Pad - Header - Footer);
    double RowBudget => GridHeightBudget / EffectiveRows;
    double DefaultTileContentHeight => DrawerIcon + DrawerLabelGap + 2 * DrawerLabelLine;

    public double DrawerLabelGap => UsesCustomIconSize
        ? Math.Clamp(11 * Unit * (0.65 + 0.35 * IconScale), 6, 16)
        : Math.Clamp(RowBudget - DrawerIcon - 2 * DrawerLabelLine - 2, 2, Math.Clamp(11 * DefaultGridUnit, 5, 16));
    public double DrawerLabelLine => UsesCustomIconSize ? Math.Clamp(17 * Unit * (0.85 + 0.15 * IconScale), 15, 21) : Math.Clamp(17 * DefaultGridUnit, 15, 21);
    public double DrawerLabelFontSize => UsesCustomIconSize ? Math.Clamp(13 * Unit * (0.88 + 0.12 * IconScale), 11.5, 15.5) : Math.Clamp(13 * DefaultGridUnit, 11.5, 15.5);
    public double DrawerTile => UsesCustomIconSize
        ? Math.Max(DrawerIcon + 24 * Unit, 102 * Unit * (0.35 + 0.65 * IconScale))
        : Math.Max(DrawerIcon + 8, Math.Min(102 * DefaultGridUnit, (GridWidthBudget - (EffectiveColumns - 1) * GapX) / EffectiveColumns));
    public double DrawerTileHeight => UsesCustomIconSize
        ? DrawerIcon + DrawerLabelGap + 2 * DrawerLabelLine + Math.Max(10 * Unit, 116 * Unit - (60 * Unit + 11 * Unit + 2 * Math.Max(16, 17 * Unit)))
        : Math.Max(DefaultTileContentHeight + 2, Math.Min(Math.Max(116 * DefaultGridUnit, DefaultTileContentHeight + 4), RowBudget));
    public double RowHeight => UsesCustomIconSize
        ? DrawerTileHeight + Math.Clamp(18 * Unit * (0.7 + 0.3 * IconScale), 10, 26)
        : Math.Max(DrawerTileHeight, Math.Min(134 * DefaultGridUnit, RowBudget));
    public double GapX => UsesCustomIconSize
        ? Math.Clamp(24 * Unit * (0.7 + 0.3 * IconScale), 12, 32)
        : Math.Clamp((GridWidthBudget - EffectiveColumns * (DrawerIcon + 8)) / Math.Max(1, EffectiveColumns - 1),
            4, Math.Clamp(24 * DefaultGridUnit, 4, 32));
    public double ListIcon => UsesCustomIconSize ? Math.Clamp(Math.Round(DrawerIcon * 0.64 / 2.0) * 2.0, 24, 64) : 36;
    public double ListRowHeight => UsesCustomIconSize ? Math.Max(38, ListIcon + 18 * Unit) : 54 * Unit;
    public double Chrome => 30 * Unit;
    public double ScrollReserve => 6;
    public double DrawerPadTop => 16 * Unit;
    public double DrawerPadBottom => 14 * Unit;
    public double ToolbarHeight => Math.Max(34, 34 * Unit);
    public double SearchHeight => Math.Max(32, 34 * Unit);
    public double FooterHeight => Math.Max(30, 34 * Unit);
    public double Header => DrawerPadTop + ToolbarHeight + 16 * Unit;
    public double Footer => 10 * Unit + FooterHeight + DrawerPadBottom;

    public const int AutoColumns = 10;
    public const int AutoRows = 6;
    public int EffectiveColumns => RequestedColumns > 0 ? RequestedColumns : AutoColumns;
    public int EffectiveRows => Rows > 0 ? Rows : AutoRows;
    public double DrawerWidth => 2 * Chrome + ScrollReserve +
        Math.Min(GridWidthBudget, EffectiveColumns * DrawerTile + (EffectiveColumns - 1) * GapX);
    public int Columns => Math.Max(1, (int)Math.Floor((DrawerWidth - Chrome * 2 - ScrollReserve + GapX) / (DrawerTile + GapX) + 1e-8));
    public int VisibleRows => Math.Max(1, Math.Min(EffectiveRows, (int)Math.Floor(GridHeightBudget / RowHeight + 1e-8)));
    public double GridHeight => Math.Min(VisibleRows * RowHeight, GridHeightBudget);
    public double DrawerHeight => Header + GridHeight + Footer;
}
