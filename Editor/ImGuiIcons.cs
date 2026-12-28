using System.Globalization;
using System.Numerics;
using System.Xml.Linq;
using System.Reflection;
using ImGuiNET;
using SkiaSharp;

namespace Editor;

public sealed class ImGuiIcons
{
    private const int Size = 14;

    private readonly ImFontAtlasPtr _atlas;
    private readonly Dictionary<ushort, (string Resource, List<int> Rects)> _icons = [];
    private static readonly Assembly _assembly = typeof(ImGuiIcons).Assembly;

    public ImGuiIcons(ImFontAtlasPtr atlas)
    {
        _atlas = atlas;
        var prefix = $"{_assembly.GetName().Name}.Resources.Icons.";
        foreach (var name in _assembly.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                continue;

            // Icon file name needs to be for example "E000.Groom.svg", where E000 is the Unicode code point and must be in the Private Use Area (PUA) of Unicode, which is U+E000 to U+F8FF. Groom is the name of the icon
            var file = name.AsSpan(prefix.Length);
            if (file.Length < 10 || file[4] != '.' || !ushort.TryParse(file[..4], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var glyph) || glyph is < 0xE000 or > 0xF8FF)
                throw new InvalidDataException($"Invalid glyph in icon resource '{name}'.");

            if (!_icons.TryAdd(glyph, (name, [])))
                throw new InvalidDataException($"Icon resource '{name}' reuses U+{glyph:X4}.");
        }
    }

    // So we don't conflict with Font Awesome
    public void ValidateFont(byte[] bytes, string name)
    {
        if (_icons.Count == 0)
            return;

        using var fontData = SKData.CreateCopy(bytes);
        using var typeface = SKTypeface.FromData(fontData, 0) ?? throw new InvalidDataException($"Unable to read bundled font '{name}'.");
        using var font = new SKFont(typeface);
        foreach (var (glyph, (resourceName, _)) in _icons)
        {
            if (font.GetGlyph(glyph) != 0)
                throw new InvalidDataException($"Icon resource '{resourceName}' uses U+{glyph:X4}, already present in '{name}'.");
        }
    }

    public void Register(ImFontPtr font)
    {
        foreach (var (glyph, (_, rects)) in _icons)
        {
            rects.Add(_atlas.AddCustomRectFontGlyph(font, glyph, Size, Size, Size + 2f, Vector2.One));
        }
    }

    public unsafe void Build()
    {
        if (!_atlas.Build())
            throw new InvalidOperationException("Unable to build the ImGui font atlas.");

        _atlas.GetTexDataAsAlpha8(out byte* pixels, out var width, out var height);
        var atlas = new Span<byte>(pixels, width * height);

        using var bitmap = new SKBitmap(Size, Size, SKColorType.Alpha8, SKAlphaType.Premul);
        using var canvas = new SKCanvas(bitmap);
        using var paint = new SKPaint { Color = SKColors.White, IsAntialias = true };
        var alpha = bitmap.GetPixelSpan();
        foreach (var (resourceName, rects) in _icons.Values)
        {
            using var resource = _assembly.GetManifestResourceStream(resourceName) ?? throw new FileNotFoundException($"Embedded icon '{resourceName}' not found.");
            var root = XDocument.Load(resource).Root;
            var pathData = (string?) root?.Element(root.Name.Namespace + "path")?.Attribute("d");
            using var path = pathData is null ? null : SKPath.ParseSvgPathData(pathData);
            if (path is null || path.IsEmpty)
                throw new InvalidDataException($"Embedded icon '{resourceName}' has no path.");

            var bounds = path.TightBounds;
            var scale = (Size - 2f) / Math.Max(bounds.Width, bounds.Height);
            canvas.Clear(SKColors.Transparent);
            canvas.SetMatrix(SKMatrix.CreateScaleTranslation(scale, scale, Size * 0.5f - bounds.MidX * scale, Size * 0.5f - bounds.MidY * scale));
            canvas.DrawPath(path, paint);

            foreach (var index in rects)
            {
                var rect = _atlas.GetCustomRectByIndex(index);
                var offset = rect.Y * width + rect.X;
                for (var y = 0; y < rect.Height; y++)
                {
                    alpha.Slice(y * bitmap.RowBytes, rect.Width).CopyTo(atlas.Slice(offset + y * width, rect.Width));
                }
            }
        }
    }
}
