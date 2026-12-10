#:package SkiaSharp@4.154.0
#:property PublishAot=false

// JupiterVPN 应用图标生成器: 蓝色圆角底板 + 平涂的木星 (云带, 大红斑) + 一圈带卫星的轨道.
// 用法 (在仓库根目录): dotnet run Scripts/icon/GenerateIcon.cs
// 输出: EleCho.JupiterVpn.Client/Assets/logo.ico, Scripts/macos/JupiterVpn.icns, Scripts/icon/logo-1024.png (另在临时目录输出各尺寸预览图)
// 图形全部按 1024 的设计网格画, 每个尺寸单独矢量绘制; 32 及以下行星和轨道放大加粗

#pragma warning disable CS0618 // SKPath 的旧绘制接口, 生成器里够用

using SkiaSharp;

var root = Directory.GetCurrentDirectory();
var iconDir = Path.Combine(root, "Scripts", "icon");
Directory.CreateDirectory(iconDir);

// Windows ico: 16~128 用 32 位 BMP, 256 用 PNG
int[] icoSizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256];
WriteIco(Path.Combine(root, "EleCho.JupiterVpn.Client", "Assets", "logo.ico"),
    icoSizes.Select(s => (s, Render(s, Layout.Windows))).ToArray());

// macOS icns: 按 Apple 网格 (824 主体 + 阴影)
(string Type, int Size)[] icnsEntries =
[
    ("icp4", 16), ("icp5", 32), ("icp6", 64), ("ic07", 128), ("ic08", 256), ("ic09", 512), ("ic10", 1024),
    ("ic11", 32), ("ic12", 64), ("ic13", 256), ("ic14", 512),
];
WriteIcns(Path.Combine(root, "Scripts", "macos", "JupiterVpn.icns"),
    icnsEntries.Select(e => (e.Type, Encode(Render(e.Size, Layout.Mac)))).ToArray());

File.WriteAllBytes(Path.Combine(iconDir, "logo-1024.png"), Encode(Render(1024, Layout.Windows)));
var previewPath = Path.Combine(Path.GetTempPath(), "JupiterVpn-icon-preview.png");
File.WriteAllBytes(previewPath, Encode(Preview()));
Console.WriteLine($"preview: {previewPath}");
Console.WriteLine("done");

static SKBitmap Render(int size, Layout layout)
{
    var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Premul));
    using var canvas = new SKCanvas(bitmap);
    canvas.Clear(SKColors.Transparent);
    canvas.Scale(size / 1024f);
    Draw(canvas, layout, simple: size <= 32);
    return bitmap;
}

static void Draw(SKCanvas canvas, Layout layout, bool simple)
{
    // ---- 底板 ----
    var (inset, shadow) = layout switch
    {
        Layout.Mac => (100f, true),
        _ => (simple ? 0f : 40f, false),
    };
    using var plate = Squircle(512, 512, 512 - inset, 5.2);

    if (shadow)
    {
        using var shadowPaint = new SKPaint
        {
            IsAntialias = true,
            Color = new SKColor(0, 0, 0, 80),
            ImageFilter = SKImageFilter.CreateBlur(14, 14),
        };
        canvas.Save();
        canvas.Translate(0, 12);
        canvas.DrawPath(plate, shadowPaint);
        canvas.Restore();
    }

    using (var bg = new SKPaint
    {
        IsAntialias = true,
        Shader = SKShader.CreateLinearGradient(
            new SKPoint(256, 64), new SKPoint(768, 960),
            [new SKColor(0x52, 0x94, 0xFF), new SKColor(0x30, 0x4E, 0xD8)],
            SKShaderTileMode.Clamp),
    })
    {
        canvas.DrawPath(plate, bg);
    }

    canvas.Save();
    canvas.ClipPath(plate, antialias: true);
    // macOS 底板小一圈, 内容跟着缩小
    if (layout == Layout.Mac)
        canvas.Scale(0.88f, 0.88f, 512, 512);

    // ---- 行星, 轨道和卫星 ----
    // 小尺寸下行星和轨道放大加粗, 仍能看出轨道
    float planetR = simple ? 282 : 250;
    float orbitRx = simple ? 452 : 410;
    float orbitRy = simple ? 140 : 120;
    float orbitStroke = simple ? 60 : 34;
    float gap = simple ? 24 : 18;
    float moonR = simple ? 74 : 46;
    const float tilt = -22;
    var orbitRect = new SKRect(-orbitRx, -orbitRy, orbitRx, orbitRy);

    canvas.Translate(512, 512);
    canvas.RotateDegrees(tilt);

    using var white = new SKPaint { IsAntialias = true, Color = SKColors.White };
    using var orbitPaint = new SKPaint
    {
        IsAntialias = true,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = orbitStroke,
        Color = SKColors.White,
    };

    // 轨道后半圈 (被行星挡住)
    canvas.Save();
    canvas.ClipRect(new SKRect(-600, -600, 600, 0));
    canvas.DrawOval(orbitRect, orbitPaint);
    canvas.Restore();

    // 行星画在单独图层里, 再沿前半圈轨道挖出一道缝, 露出底板
    canvas.SaveLayer();
    DrawPlanet(canvas, planetR, simple);
    canvas.Save();
    canvas.ClipRect(new SKRect(-600, 0, 600, 600));
    using (var cut = new SKPaint
    {
        IsAntialias = true,
        Style = SKPaintStyle.Stroke,
        StrokeWidth = orbitStroke + 2 * gap,
        BlendMode = SKBlendMode.Clear,
    })
    {
        canvas.DrawOval(orbitRect, cut);
    }
    canvas.Restore();
    canvas.Restore();

    // 轨道前半圈和卫星
    canvas.Save();
    canvas.ClipRect(new SKRect(-600, 0, 600, 600));
    canvas.DrawOval(orbitRect, orbitPaint);
    canvas.Restore();
    var t = 152 * MathF.PI / 180;
    canvas.DrawCircle(orbitRx * MathF.Cos(t), orbitRy * MathF.Sin(t), moonR, white);

    canvas.Restore(); // 底板裁剪
}

// 平涂的木星: 三条云带和大红斑. 坐标已转到行星中心, 云带方向和轨道一致
static void DrawPlanet(SKCanvas canvas, float r, bool simple)
{
    using var planet = new SKPath();
    planet.AddCircle(0, 0, r);
    canvas.Save();
    canvas.ClipPath(planet, antialias: true);

    using var paint = new SKPaint { IsAntialias = true, Color = new SKColor(0xFC, 0xE6, 0xC6) };
    canvas.DrawRect(-r, -r, 2 * r, 2 * r, paint);

    (float Top, float Bottom, SKColor Color)[] bands =
    [
        (-1.00f, -0.52f, new SKColor(0xF3, 0xB0, 0x78)),
        (-0.24f, 0.08f, new SKColor(0xE2, 0x76, 0x44)),
        (0.50f, 1.00f, new SKColor(0xEC, 0x9A, 0x60)),
    ];
    foreach (var (top, bottom, color) in bands)
    {
        paint.Color = color;
        canvas.DrawRect(-r, top * r, 2 * r, (bottom - top) * r, paint);
    }

    // 大红斑, 压在中间云带的下沿
    paint.Color = new SKColor(0xC9, 0x47, 0x2E);
    canvas.DrawOval(simple
        ? new SKRect(0.08f * r, -0.02f * r, 0.58f * r, 0.24f * r)
        : new SKRect(0.14f * r, 0.00f * r, 0.52f * r, 0.20f * r), paint);

    canvas.Restore();
}

static SKPath Squircle(float cx, float cy, float a, double n)
{
    var path = new SKPath();
    const int steps = 720;
    for (var i = 0; i < steps; i++)
    {
        double t = 2 * Math.PI * i / steps;
        double c = Math.Cos(t), s = Math.Sin(t);
        float x = cx + (float)(a * Math.Sign(c) * Math.Pow(Math.Abs(c), 2 / n));
        float y = cy + (float)(a * Math.Sign(s) * Math.Pow(Math.Abs(s), 2 / n));
        if (i == 0) path.MoveTo(x, y); else path.LineTo(x, y);
    }
    path.Close();
    return path;
}

static SKBitmap Preview()
{
    int[] sizes = [256, 128, 64, 48, 32, 24, 16];
    const int pad = 32, rowH = 256 + 2 * pad;
    int width = pad + sizes.Sum(s => s + pad) + 256 + pad;
    var bitmap = new SKBitmap(width, rowH * 2);
    using var canvas = new SKCanvas(bitmap);
    SKColor[] backgrounds = [new SKColor(0xF3, 0xF3, 0xF3), new SKColor(0x20, 0x20, 0x20)];
    for (var row = 0; row < 2; row++)
    {
        using var bg = new SKPaint { Color = backgrounds[row] };
        canvas.DrawRect(0, row * rowH, width, rowH, bg);
        int x = pad;
        foreach (var size in sizes)
        {
            using var icon = Render(size, Layout.Windows);
            canvas.DrawBitmap(icon, x, row * rowH + pad + (256 - size) / 2f);
            x += size + pad;
        }
        using var mac = Render(256, Layout.Mac);
        canvas.DrawBitmap(mac, x, row * rowH + pad);
    }
    return bitmap;
}

static byte[] Encode(SKBitmap bitmap)
{
    using var image = SKImage.FromBitmap(bitmap);
    using var data = image.Encode(SKEncodedImageFormat.Png, 100);
    return data.ToArray();
}

static void WriteIco(string path, (int Size, SKBitmap Bitmap)[] images)
{
    var payloads = images.Select(i => i.Size >= 256 ? Encode(i.Bitmap) : IcoBmp(i.Bitmap)).ToArray();
    using var stream = File.Create(path);
    using var w = new BinaryWriter(stream);
    w.Write((ushort)0);
    w.Write((ushort)1);
    w.Write((ushort)images.Length);
    var offset = 6 + 16 * images.Length;
    for (var i = 0; i < images.Length; i++)
    {
        var size = images[i].Size;
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)(size >= 256 ? 0 : size));
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((ushort)1);
        w.Write((ushort)32);
        w.Write(payloads[i].Length);
        w.Write(offset);
        offset += payloads[i].Length;
    }
    foreach (var payload in payloads) w.Write(payload);
}

// 32 位 BMP 图标项: BITMAPINFOHEADER + 自下而上的 BGRA (非预乘) + AND 掩码
static byte[] IcoBmp(SKBitmap bitmap)
{
    int size = bitmap.Width;
    var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Unpremul);
    var pixels = new byte[info.BytesSize];
    var handle = System.Runtime.InteropServices.GCHandle.Alloc(pixels, System.Runtime.InteropServices.GCHandleType.Pinned);
    try
    {
        using var pixmap = bitmap.PeekPixels();
        pixmap.ReadPixels(info, handle.AddrOfPinnedObject(), info.RowBytes);
    }
    finally
    {
        handle.Free();
    }

    int maskStride = (size + 31) / 32 * 4;
    using var ms = new MemoryStream();
    using var w = new BinaryWriter(ms);
    w.Write(40);
    w.Write(size);
    w.Write(size * 2);
    w.Write((ushort)1);
    w.Write((ushort)32);
    w.Write(0);
    w.Write(size * size * 4 + maskStride * size);
    w.Write(0); w.Write(0); w.Write(0); w.Write(0);
    for (var y = size - 1; y >= 0; y--)
        w.Write(pixels, y * size * 4, size * 4);
    for (var y = size - 1; y >= 0; y--)
    {
        var row = new byte[maskStride];
        for (var x = 0; x < size; x++)
            if (pixels[(y * size + x) * 4 + 3] == 0)
                row[x / 8] |= (byte)(0x80 >> (x % 8));
        w.Write(row);
    }
    return ms.ToArray();
}

static void WriteIcns(string path, (string Type, byte[] Png)[] entries)
{
    using var stream = File.Create(path);
    void WriteBE(int value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }
    stream.Write("icns"u8);
    WriteBE(8 + entries.Sum(e => 8 + e.Png.Length));
    foreach (var (type, png) in entries)
    {
        stream.Write(System.Text.Encoding.ASCII.GetBytes(type));
        WriteBE(8 + png.Length);
        stream.Write(png);
    }
}

enum Layout { Windows, Mac }
