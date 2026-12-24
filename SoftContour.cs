using System.Windows;
using System.Windows.Media;

namespace MacDrawer;

// Soft rounded contour shadow hosted inside the same WPF visual tree as the drawer surface
// so Scale & Fade transforms scale panel, border, content, and shadow atomically in one frame.
internal sealed class SoftContour : FrameworkElement
{
    internal const double Pad = 28;
    const int ArcSteps = 24;
    static readonly (double Cos, double Sin)[] UnitArc = CreateUnitArc();

    static (double Cos, double Sin)[] CreateUnitArc()
    {
        var table = new (double, double)[(ArcSteps + 1) * 4];
        int k = 0;
        for (int i = 0; i <= ArcSteps; i++) { double a = Math.PI + i * (Math.PI / 2) / ArcSteps; table[k++] = (Math.Cos(a), Math.Sin(a)); }
        for (int i = 0; i <= ArcSteps; i++) { double a = -Math.PI / 2 + i * (Math.PI / 2) / ArcSteps; table[k++] = (Math.Cos(a), Math.Sin(a)); }
        for (int i = 0; i <= ArcSteps; i++) { double a = i * (Math.PI / 2) / ArcSteps; table[k++] = (Math.Cos(a), Math.Sin(a)); }
        for (int i = 0; i <= ArcSteps; i++) { double a = Math.PI / 2 + i * (Math.PI / 2) / ArcSteps; table[k++] = (Math.Cos(a), Math.Sin(a)); }
        return table;
    }

    readonly System.Windows.Media.Media3D.MeshGeometry3D mesh = new();
    readonly System.Windows.Controls.Viewport3D viewport = new() { IsHitTestVisible = false, ClipToBounds = false };
    readonly ImageBrush profile;
    readonly System.Windows.Media.Media3D.OrthographicCamera camera = new();
    double panelWidth, panelHeight, curve;
    int topologyCount;

    internal SoftContour()
    {
        IsHitTestVisible = false;
        Focusable = false;
        double Cdf(double x)
        {
            double sign = x < 0 ? -1 : 1;
            x = Math.Abs(x) / Math.Sqrt(2);
            double t = 1 / (1 + .3275911 * x);
            double erf = 1 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - .284496736) * t + .254829592) * t * Math.Exp(-x * x);
            return .5 * (1 + sign * erf);
        }
        var pixels = new byte[2048 * 4];
        for (int i = 0; i < 2048; i++)
        {
            double d = (i / 2047.0 * 2 - 1) * 20;
            pixels[i * 4 + 3] = (byte)Math.Round(255 * (Cdf((d + 6) / (14.0 / 3)) - Cdf((d - 6) / (14.0 / 3))));
        }
        pixels[3] = pixels[^1] = 0;
        var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(2048, 1, 96, 96, PixelFormats.Pbgra32, null, pixels, 2048 * 4);
        bitmap.Freeze();
        profile = new ImageBrush(bitmap) { Stretch = Stretch.Fill, Opacity = .24 };
        var material = new System.Windows.Media.Media3D.DiffuseMaterial(profile);
        viewport.Children.Add(new System.Windows.Media.Media3D.ModelVisual3D { Content = new System.Windows.Media.Media3D.AmbientLight(Colors.White) });
        viewport.Children.Add(new System.Windows.Media.Media3D.ModelVisual3D { Content = new System.Windows.Media.Media3D.GeometryModel3D(mesh, material) { BackMaterial = material } });
        viewport.Camera = camera;
        AddVisualChild(viewport);
        AddLogicalChild(viewport);
    }

    protected override int VisualChildrenCount => 1;
    protected override Visual GetVisualChild(int index) => index == 0 ? viewport : throw new ArgumentOutOfRangeException(nameof(index));
    protected override Size MeasureOverride(Size available) { var s = new Size(Width, Height); viewport.Measure(s); return s; }
    protected override Size ArrangeOverride(Size final) { viewport.Arrange(new Rect(final)); return final; }

    internal void Shape(double width, double height, double radius, double alpha = 1.0)
    {
        profile.Opacity = .24 * Math.Clamp(alpha, 0, 1);
        if (Math.Abs(width - panelWidth) < 0.1 && Math.Abs(height - panelHeight) < 0.1 && Math.Abs(radius - curve) < 0.1) return;
        panelWidth = width; panelHeight = height; curve = radius;
        Width = width + 2 * Pad;
        Height = height + 2 * Pad;
        if (camera.Width != Width || camera.Position.Y != Height / 2)
        {
            camera.Position = new System.Windows.Media.Media3D.Point3D(Width / 2, Height / 2, 10);
            camera.LookDirection = new System.Windows.Media.Media3D.Vector3D(0, 0, -1);
            camera.UpDirection = new System.Windows.Media.Media3D.Vector3D(0, 1, 0);
            camera.Width = Width;
        }
        var r = new Rect(Pad, Pad, width, height);
        double rx = Math.Clamp(radius, 0, Math.Min(r.Width, r.Height) / 2);
        var points = new List<Point>(128);
        if (rx <= 0.01)
        {
            points.Add(new Point(r.Left, r.Top)); points.Add(new Point(r.Right, r.Top));
            points.Add(new Point(r.Right, r.Bottom)); points.Add(new Point(r.Left, r.Bottom));
        }
        else
        {
            double cx0 = r.Left + rx, cy0 = r.Top + rx, cx1 = r.Right - rx, cy1 = r.Bottom - rx;
            int stride = ArcSteps + 1, k = 0;
            for (int i = 0; i < stride; i++, k++) points.Add(new Point(cx0 + rx * UnitArc[k].Cos, cy0 + rx * UnitArc[k].Sin));
            for (int i = 0; i < stride; i++, k++) points.Add(new Point(cx1 + rx * UnitArc[k].Cos, cy0 + rx * UnitArc[k].Sin));
            for (int i = 0; i < stride; i++, k++) points.Add(new Point(cx1 + rx * UnitArc[k].Cos, cy1 + rx * UnitArc[k].Sin));
            for (int i = 0; i < stride; i++, k++) points.Add(new Point(cx0 + rx * UnitArc[k].Cos, cy1 + rx * UnitArc[k].Sin));
        }
        for (int i = points.Count - 1; i > 0; i--) if ((points[i] - points[i - 1]).Length < .001) points.RemoveAt(i);
        if (points.Count > 2 && (points[0] - points[^1]).Length < .001) points.RemoveAt(points.Count - 1);
        if (points.Count < 3) return;
        bool topologyChanged = topologyCount != points.Count;
        var positions = new System.Windows.Media.Media3D.Point3DCollection(points.Count * 2);
        var uv = topologyChanged ? new PointCollection(points.Count * 2) : null;
        var indices = topologyChanged ? new Int32Collection(points.Count * 6) : null;
        for (int i = 0; i < points.Count; i++)
        {
            var before = points[i] - points[(i + points.Count - 1) % points.Count];
            var after = points[(i + 1) % points.Count] - points[i];
            before.Normalize(); after.Normalize();
            var n1 = new Vector(-before.Y, before.X);
            var n2 = new Vector(-after.Y, after.X);
            var normal = n1 + n2;
            if (normal.Length < .001) normal = n2;
            normal.Normalize();
            double length = 20 / Math.Max(.5, Vector.Multiply(normal, n2));
            for (int side = 0; side < 2; side++)
            {
                var p = points[i] + normal * (side == 0 ? -length : length);
                positions.Add(new System.Windows.Media.Media3D.Point3D(p.X, Height - p.Y, 0));
                if (uv != null) uv.Add(new Point(side, (double)i / (points.Count - 1)));
            }
            if (indices != null)
            {
                int a = i * 2, b = ((i + 1) % points.Count) * 2;
                indices.Add(a); indices.Add(b); indices.Add(a + 1);
                indices.Add(a + 1); indices.Add(b); indices.Add(b + 1);
            }
        }
        positions.Freeze();
        mesh.Positions = positions;
        if (topologyChanged)
        {
            topologyCount = points.Count;
            uv!.Freeze();
            indices!.Freeze();
            mesh.TextureCoordinates = uv;
            mesh.TriangleIndices = indices;
        }
    }
}
