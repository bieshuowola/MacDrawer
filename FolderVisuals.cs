using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using Size = System.Windows.Size;

namespace MacDrawer;

/// <summary>
/// Bounded cubic Hermite trajectory modeled after LaunchNext's FolderPresentationMotion.
/// Reversals retain the current position and redirect bounded speed toward the new target.
/// </summary>
internal sealed class FolderPresentationMotion
{
    public double Start { get; }
    public double Target { get; }
    public double InitialVelocity { get; }
    public double StartTimeSeconds { get; }
    public double DurationSeconds { get; }

    public FolderPresentationMotion(double start, double target, double velocity, double startTimeSeconds, double baseDurationSeconds = 0.24)
    {
        Start = Math.Clamp(start, 0.0, 1.0);
        Target = Math.Clamp(target, 0.0, 1.0);
        StartTimeSeconds = startTimeSeconds;

        double distance = Target - Start;
        DurationSeconds = baseDurationSeconds * Math.Max(0.25, Math.Sqrt(Math.Abs(distance)));
        InitialVelocity = Math.Sign(distance) * Math.Min(Math.Abs(velocity), 3.0 * Math.Abs(distance) / DurationSeconds);
    }

    public double PositionAt(double nowSeconds)
    {
        double t = Math.Clamp((nowSeconds - StartTimeSeconds) / DurationSeconds, 0.0, 1.0);
        double pos = Start + (Target - Start) * t * t * (3.0 - 2.0 * t)
                     + InitialVelocity * DurationSeconds * t * (1.0 - t) * (1.0 - t);
        return Math.Clamp(pos, 0.0, 1.0);
    }

    public double VelocityAt(double nowSeconds)
    {
        if (nowSeconds < StartTimeSeconds || nowSeconds >= StartTimeSeconds + DurationSeconds) return 0.0;
        double t = (nowSeconds - StartTimeSeconds) / DurationSeconds;
        return (Target - Start) * 6.0 * t * (1.0 - t) / DurationSeconds
               + InitialVelocity * (1.0 - 4.0 * t + 3.0 * t * t);
    }

    public bool IsCompleted(double nowSeconds) => nowSeconds >= StartTimeSeconds + DurationSeconds;

    public double FractionAt(double nowSeconds)
    {
        if (Start != Target) return Math.Clamp((PositionAt(nowSeconds) - Start) / (Target - Start), 0.0, 1.0);
        double t = Math.Clamp((nowSeconds - StartTimeSeconds) / DurationSeconds, 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    public static Rect LerpRect(Rect from, Rect to, double t) => new(
        from.X + (to.X - from.X) * t,
        from.Y + (to.Y - from.Y) * t,
        Math.Max(1, from.Width + (to.Width - from.Width) * t),
        Math.Max(1, from.Height + (to.Height - from.Height) * t));
}

/// <summary>
/// Launchpad-style folder layout metrics synchronized with MacDrawer's responsive Layout.
/// </summary>
internal sealed record FolderLayoutMetrics(
    int Columns,
    int Rows,
    double CardWidth,
    double CardHeight,
    double CardCornerRadius,
    double TileWidth,
    double TileHeight,
    double IconSize,
    double GapX,
    double GapY,
    double PaddingX,
    double PaddingTop,
    double PaddingBottom,
    double TitleHeight,
    double TitleGap,
    double PageDotsHeight)
{
    public int ItemsPerPage => Math.Max(1, Columns * Rows);

    public static FolderLayoutMetrics Compute(Layout layout, double surfaceWidth, double surfaceHeight)
    {
        double safeW = Math.Max(320, surfaceWidth);
        double safeH = Math.Max(280, surfaceHeight);
        double u = layout.Unit;

        double iconSize = layout.DrawerIcon;
        double tileW = layout.DrawerTile;
        double tileH = layout.DrawerTileHeight;
        double gapX = Math.Clamp(layout.GapX * 1.12, 16, 32);
        double gapY = Math.Clamp((layout.RowHeight - layout.DrawerTileHeight) * 1.0, 10, 24);

        double padX = Math.Round(Math.Clamp(34 * u, 24, 44));
        double padTop = Math.Round(Math.Clamp(26 * u, 18, 34));
        double padBottom = Math.Round(Math.Clamp(20 * u, 14, 28));
        double titleHeight = Math.Round(Math.Clamp(44 * u, 36, 54));
        double titleGap = Math.Round(Math.Clamp(12 * u, 8, 18));
        double pageDotsHeight = Math.Round(Math.Clamp(22 * u, 18, 26));

        double maxCardW = Math.Max(260, safeW * 0.80);
        double maxCardH = Math.Max(200, safeH - titleHeight - titleGap - Math.Max(48, 56 * u));

        int maxColsByWidth = Math.Max(2, (int)Math.Floor((maxCardW - 2 * padX + gapX) / (tileW + gapX)));
        int targetCols = safeW >= 1280 ? 7 : 6;
        int cols = Math.Clamp(Math.Min(targetCols, maxColsByWidth), 2, 7);

        int maxRowsByHeight = Math.Max(2, (int)Math.Floor((maxCardH - padTop - padBottom - pageDotsHeight + gapY) / (tileH + gapY)));
        int targetRows = safeH >= 860 ? 4 : 3;
        int rows = Math.Clamp(Math.Min(targetRows, maxRowsByHeight), 2, 4);

        double gridW = cols * tileW + Math.Max(0, cols - 1) * gapX;
        double cardW = Math.Round(2 * padX + gridW + 4);
        double gridH = rows * tileH + (rows - 1) * gapY;
        double cardH = Math.Min(maxCardH, Math.Round(padTop + gridH + pageDotsHeight + padBottom));
        double cornerRadius = Math.Round(Math.Clamp(28 * u, 22, 34));

        return new FolderLayoutMetrics(
            cols, rows, cardW, cardH, cornerRadius,
            tileW, tileH, iconSize, gapX, gapY,
            padX, padTop, padBottom, titleHeight, titleGap, pageDotsHeight);
    }
}

/// <summary>
/// Liquid Glass 3x3 folder cover plate modeled after LaunchNext's FolderPreviewLayout and FolderGlassOverlay.
/// </summary>
internal static class FolderCoverVisual
{
    public static LinearGradientBrush CreateCoverFill(bool dark, bool highlighted = false)
    {
        if (dark)
        {
            return new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(highlighted ? (byte)76 : (byte)54, 255, 255, 255), 0),
                    new(Color.FromArgb(highlighted ? (byte)52 : (byte)34, 232, 240, 255), 0.55),
                    new(Color.FromArgb(highlighted ? (byte)44 : (byte)28, 200, 214, 240), 1)
                }
            };
        }
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(highlighted ? (byte)214 : (byte)184, 236, 241, 248), 0),
                new(Color.FromArgb(highlighted ? (byte)196 : (byte)166, 222, 229, 240), 0.55),
                new(Color.FromArgb(highlighted ? (byte)186 : (byte)154, 210, 220, 234), 1)
            }
        };
    }

    public static LinearGradientBrush CreateCoverBorder(bool dark, bool highlighted = false)
    {
        if (highlighted)
        {
            return new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(dark ? Color.FromArgb(175, 255, 255, 255) : Color.FromArgb(225, 255, 255, 255), 0),
                    new(dark ? Color.FromArgb(88, 220, 236, 255) : Color.FromArgb(110, 130, 146, 170), 1)
                }
            };
        }
        if (dark)
        {
            return new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(115, 255, 255, 255), 0),
                    new(Color.FromArgb(46, 255, 255, 255), 0.45),
                    new(Color.FromArgb(30, 255, 255, 255), 1)
                }
            };
        }
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(220, 255, 255, 255), 0),
                new(Color.FromArgb(95, 165, 182, 206), 0.5),
                new(Color.FromArgb(72, 120, 140, 168), 1)
            }
        };
    }

    public static LinearGradientBrush CreateOverlayCardFill(bool dark)
    {
        if (dark)
        {
            return new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(164, 46, 56, 76), 0),
                    new(Color.FromArgb(144, 32, 40, 56), 0.48),
                    new(Color.FromArgb(162, 22, 28, 42), 1)
                }
            };
        }
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(150, 252, 254, 255), 0),
                new(Color.FromArgb(128, 240, 246, 255), 0.50),
                new(Color.FromArgb(142, 228, 237, 250), 1)
            }
        };
    }

    public static LinearGradientBrush CreateOverlayCardSheen(bool dark) => new()
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
        GradientStops = new GradientStopCollection
        {
            new(Color.FromArgb(dark ? (byte)40 : (byte)92, 255, 255, 255), 0),
            new(Color.FromArgb(dark ? (byte)14 : (byte)34, 255, 255, 255), 0.42),
            new(Color.FromArgb(0, 255, 255, 255), 1)
        }
    };

    public static LinearGradientBrush CreateOverlayCardBorder(bool dark)
    {
        if (dark)
        {
            return new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(140, 255, 255, 255), 0),
                    new(Color.FromArgb(56, 225, 238, 255), 0.42),
                    new(Color.FromArgb(36, 200, 216, 245), 1)
                }
            };
        }
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(245, 255, 255, 255), 0),
                new(Color.FromArgb(135, 195, 210, 232), 0.48),
                new(Color.FromArgb(96, 138, 158, 186), 1)
            }
        };
    }

    public static LinearGradientBrush CreateTitleEditorFill(bool dark)
    {
        if (dark)
        {
            return new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(198, 40, 49, 66), 0),
                    new(Color.FromArgb(186, 26, 33, 46), 1)
                }
            };
        }
        return new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
            GradientStops = new GradientStopCollection
            {
                new(Color.FromArgb(218, 255, 255, 255), 0),
                new(Color.FromArgb(198, 240, 246, 254), 1)
            }
        };
    }

    public static SolidColorBrush CreateTitleEditorBorder(bool dark) =>
        new(dark ? Color.FromArgb(182, 126, 188, 255) : Color.FromArgb(188, 42, 128, 224));

    /// <summary>
    /// Computes the exact 3x3 mini-icon rect inside a square folder plate of side length `side`,
    /// mirroring LaunchNext's FolderPreviewLayout proportions.
    /// </summary>
    public static Rect MiniIconRect(int index, double side)
    {
        double outer = Math.Round(side * 0.10);
        double content = Math.Max(6, side - 2 * outer);
        double innerInset = Math.Round(content * 0.05);
        double inner = Math.Max(6, content - 2 * innerInset);
        double spacing = Math.Max(1.5, Math.Round(inner * 0.065));
        double tile = Math.Max(2, Math.Floor((inner - 2 * spacing) / 3.0));
        double extra = (inner - (3 * tile + 2 * spacing)) / 2.0;
        double origin = outer + innerInset + extra;
        int col = index % 3;
        int row = index / 3;
        return new Rect(origin + col * (tile + spacing), origin + row * (tile + spacing), tile, tile);
    }

    public static Border Create(Controller owner, string folderId, double size)
    {
        var plate = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(Math.Round(size * 0.25)),
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = false,
            ClipToBounds = true
        };
        Update(plate, owner, folderId, size, highlighted: false);
        return plate;
    }

    public static void Update(Border plate, Controller owner, string folderId, double size, bool highlighted = false)
    {
        bool dark = Theme.Dark;
        plate.Width = size;
        plate.Height = size;
        plate.CornerRadius = new CornerRadius(Math.Round(size * 0.25));
        plate.Background = CreateCoverFill(dark, highlighted);
        plate.BorderBrush = CreateCoverBorder(dark, highlighted);
        plate.BorderThickness = new Thickness(highlighted ? 1.5 : 1);
        plate.Effect = dark
            ? new DropShadowEffect { BlurRadius = Math.Max(6, size * 0.14), ShadowDepth = 1.5, Direction = 270, Opacity = 0.28, Color = Colors.Black }
            : new DropShadowEffect { BlurRadius = Math.Max(6, size * 0.14), ShadowDepth = 1.5, Direction = 270, Opacity = 0.14, Color = Color.FromRgb(25, 40, 68) };

        DetachIcons(plate);
        var canvas = new Canvas { Width = size, Height = size, IsHitTestVisible = false };

        // Subtle top-edge specular sheen inside the Liquid Glass cover
        var sheen = new Border
        {
            Width = size,
            Height = Math.Max(4, size * 0.42),
            CornerRadius = new CornerRadius(Math.Round(size * 0.24), Math.Round(size * 0.24), 0, 0),
            IsHitTestVisible = false,
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1),
                GradientStops = new GradientStopCollection
                {
                    new(Color.FromArgb(dark ? (byte)36 : (byte)82, 255, 255, 255), 0),
                    new(Color.FromArgb(0, 255, 255, 255), 1)
                }
            }
        };
        canvas.Children.Add(sheen);

        var items = owner.Store.GetFolderItems(folderId);
        int count = Math.Min(9, items.Count);
        for (int i = 0; i < count; i++)
        {
            var rect = MiniIconRect(i, size);
            var iconView = Icons.View(owner.Icon(items[i].Path, Math.Max(16, rect.Width)), rect.Width, lightGlyphShadow: false);
            iconView.Width = rect.Width;
            iconView.Height = rect.Height;
            Canvas.SetLeft(iconView, rect.X);
            Canvas.SetTop(iconView, rect.Y);
            canvas.Children.Add(iconView);
        }

        plate.Child = canvas;
    }

    public static void DetachIcons(Border plate)
    {
        if (plate.Child is not Canvas canvas) return;
        foreach (UIElement child in canvas.Children)
            if (child is IconViewHost host) host.Detach();
    }

    public static string Signature(Controller owner, string folderId, double size)
    {
        var items = owner.Store.GetFolderItems(folderId);
        return $"{folderId}|{Theme.Dark}|{size:F1}|" + string.Join(";", items.Take(9).Select(x => x.Id + ":" + x.Path));
    }
}
