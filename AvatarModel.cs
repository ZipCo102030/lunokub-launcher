using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.Media3D;

namespace Lunokub;

internal static class AvatarModel
{
    private static readonly Color MannequinHead = Color.FromRgb(181, 205, 207);
    private static readonly Color MannequinBody = Color.FromRgb(73, 146, 135);
    private static readonly Color MannequinLegs = Color.FromRgb(55, 74, 91);
    private static readonly PointCollection FaceCoordinates = new([new Point(0, 0), new Point(1, 0), new Point(1, 1), new Point(0, 1)]);
    private static readonly Int32Collection FaceIndices = new([0, 2, 1, 0, 3, 2]);

    public static Model3DGroup Create(PlayerAppearance look, out bool legacySkin)
    {
        BitmapSource? skin = look.Skin is null ? null : CharacterStore.Decode(look.Skin, TextureKind.Skin);
        bool modern = skin?.PixelHeight == 64;
        legacySkin = skin?.PixelHeight == 32;
        int arm = look.Slim && (modern || skin is null) ? 3 : 4;
        double armOffset = 4 + arm / 2.0;
        var model = new Model3DGroup();

        AddBox(model, new(0, 12, 0), 8, 8, 8, skin, 0, 0, MannequinHead);
        AddBox(model, new(0, 2, 0), 8, 12, 4, skin, 16, 16, MannequinBody);
        AddBox(model, new(-armOffset, 2, 0), arm, 12, 4, skin, 40, 16, MannequinHead);
        AddBox(model, new(armOffset, 2, 0), arm, 12, 4, skin, modern ? 32 : 40, modern ? 48 : 16, MannequinHead,
            mirror: !modern);
        AddBox(model, new(-2, -10, 0), 4, 12, 4, skin, 0, 16, MannequinLegs);
        AddBox(model, new(2, -10, 0), 4, 12, 4, skin, modern ? 16 : 0, modern ? 48 : 16, MannequinLegs,
            mirror: !modern);

        if (skin is not null)
        {
            AddBox(model, new(0, 12, 0), 8, 8, 8, skin, 32, 0, MannequinHead, padding: 0.45);
            if (modern)
            {
                AddBox(model, new(0, 2, 0), 8, 12, 4, skin, 16, 32, MannequinBody, padding: 0.22);
                AddBox(model, new(-armOffset, 2, 0), arm, 12, 4, skin, 40, 32, MannequinHead, padding: 0.22);
                AddBox(model, new(armOffset, 2, 0), arm, 12, 4, skin, 48, 48, MannequinHead, padding: 0.22);
                AddBox(model, new(-2, -10, 0), 4, 12, 4, skin, 0, 32, MannequinLegs, padding: 0.22);
                AddBox(model, new(2, -10, 0), 4, 12, 4, skin, 0, 48, MannequinLegs, padding: 0.22);
            }
        }

        if (look.Cape is not null)
        {
            BitmapSource cape = CharacterStore.Decode(look.Cape, TextureKind.Cape);
            var cloth = new Model3DGroup
            {
                Transform = new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(1, 0, 0), 12), 0, 8, -2.7)
            };
            AddBox(cloth, new(0, 0, -2.8), 10, 16, 1, cape, 0, 0, Colors.Teal, cape.PixelWidth / 64,
                capeExterior: true);
            model.Children.Add(cloth);
        }

        model.Freeze();
        return model;
    }

    private static void AddBox(Model3DGroup model, Point3D center, int width, int height, int depth,
        BitmapSource? texture, int u, int v, Color fallback, int scale = 1, double padding = 0,
        bool mirror = false, bool capeExterior = false)
    {
        double left = center.X - width / 2.0 - padding;
        double right = center.X + width / 2.0 + padding;
        double top = center.Y + height / 2.0 + padding;
        double bottom = center.Y - height / 2.0 - padding;
        double front = center.Z + depth / 2.0 + padding;
        double back = center.Z - depth / 2.0 - padding;
        int frontU = u + depth;
        int backU = u + 2 * depth + width;
        int leftU = u;
        int rightU = u + depth + width;
        int sideV = v + depth;
        if (capeExterior)
            (frontU, backU) = (backU, frontU);
        if (mirror)
            (leftU, rightU) = (rightU, leftU);

        void Face(Point3D a, Point3D b, Point3D c, Point3D d, int x, int y, int w, int h)
        {
            Brush brush = new SolidColorBrush(fallback);
            if (texture is not null)
            {
                BitmapSource face = new CroppedBitmap(texture, new Int32Rect(x * scale, y * scale, w * scale, h * scale));
                brush = new ImageBrush(ExpandPixels(face, mirror));
                RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.NearestNeighbor);
            }

            var mesh = new MeshGeometry3D
            {
                Positions = new Point3DCollection([a, b, c, d]),
                TriangleIndices = FaceIndices,
                TextureCoordinates = FaceCoordinates
            };
            model.Children.Add(new GeometryModel3D(mesh, new DiffuseMaterial(brush)));
        }

        Face(new(left, top, front), new(right, top, front), new(right, bottom, front), new(left, bottom, front),
            frontU, sideV, width, height);
        Face(new(right, top, back), new(left, top, back), new(left, bottom, back), new(right, bottom, back),
            backU, sideV, width, height);
        Face(new(left, top, back), new(left, top, front), new(left, bottom, front), new(left, bottom, back),
            leftU, sideV, depth, height);
        Face(new(right, top, front), new(right, top, back), new(right, bottom, back), new(right, bottom, front),
            rightU, sideV, depth, height);
        Face(new(left, top, back), new(right, top, back), new(right, top, front), new(left, top, front),
            u + depth, v, width, depth);
        Face(new(left, bottom, front), new(right, bottom, front), new(right, bottom, back), new(left, bottom, back),
            u + depth + width, v, width, depth);
    }

    private static BitmapSource ExpandPixels(BitmapSource face, bool mirror)
    {
        const int zoom = 8;
        var image = new FormatConvertedBitmap(face, PixelFormats.Pbgra32, null, 0);
        int sourceWidth = image.PixelWidth;
        int sourceHeight = image.PixelHeight;
        int width = sourceWidth * zoom;
        int height = sourceHeight * zoom;
        var original = new int[sourceWidth * sourceHeight];
        var expanded = new int[width * height];
        image.CopyPixels(original, sourceWidth * 4, 0);
        for (int y = 0; y < height; y++)
        {
            int sourceRow = y / zoom * sourceWidth;
            for (int x = 0; x < width; x++)
            {
                int column = x / zoom;
                expanded[y * width + x] = original[sourceRow + (mirror ? sourceWidth - 1 - column : column)];
            }
        }
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, expanded, width * 4);
    }
}
