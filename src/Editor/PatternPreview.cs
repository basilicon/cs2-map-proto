using System;
using System.Collections.Generic;
using Godot;
using Cs2MapProto.Geometry;
using Cs2MapProto.Model;

namespace Cs2MapProto.Editor;

/// <summary>Draws a WallPattern over a stretch of wall (WallWidth x WallHeight Hammer units), laid out exactly as the
/// builder lays it on a wall face, each piece with its CS2 texture tiled at its texture scale (or a stand-in colour
/// until the texture is decoded). A ruler marks every 128u. The highlighted layer's pieces are outlined.</summary>
public partial class PatternPreview : Control
{
    public WallPattern Pattern { get; private set; }
    [Export] public float WallWidth { get; set; } = 768f;
    [Export] public float WallHeight { get; set; } = 512f;
    /// <summary>Layer whose pieces get an outline (the one being edited), or -1.</summary>
    public int Highlight { get; set; } = -1;

    readonly Dictionary<string, MaterialPreviews.Result> _textures = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> _requested = new(StringComparer.OrdinalIgnoreCase);
    const int TextureSize = 256;

    public override void _Ready()
    {
        TextureRepeat = TextureRepeatEnum.Enabled;
        ClipContents = true;
        Resized += QueueRedraw;
    }

    public void SetPattern(WallPattern pattern, int highlight = -1)
    {
        Pattern = pattern;
        Highlight = highlight;
        QueueRedraw();
    }

    MaterialPreviews.Result TextureOf(string material)
    {
        if (string.IsNullOrWhiteSpace(material)) return null;
        if (_textures.TryGetValue(material, out var r)) return r;
        if (_requested.Add(material))
            MaterialPreviews.Instance?.Request(material, TextureSize, res => { _textures[material] = res; QueueRedraw(); });
        return null;
    }

    public override void _Draw()
    {
        var size = Size;
        DrawRect(new Rect2(Vector2.Zero, size), new Color(0.07f, 0.08f, 0.09f));
        if (Pattern == null)
        {
            DrawString(GetThemeDefaultFont(), new Vector2(16, size.Y * 0.5f), "No pattern", HorizontalAlignment.Left, -1, 14, new Color(1, 1, 1, 0.5f));
            return;
        }
        const float margin = 28f;
        float ppu = MathF.Min((size.X - margin * 2) / WallWidth, (size.Y - margin * 2) / WallHeight);
        if (ppu <= 0) return;
        var origin = new Vector2((size.X - WallWidth * ppu) * 0.5f, (size.Y + WallHeight * ppu) * 0.5f); // bottom-left
        Vector2 ToScreen(float x, float y) => origin + new Vector2(x * ppu, -y * ppu);

        var rects = PatternFaces.Rects(Pattern, WallWidth, 0, WallHeight);
        if (rects == null)
        {
            DrawString(GetThemeDefaultFont(), new Vector2(16, size.Y * 0.5f), "Pattern too fine to show", HorizontalAlignment.Left, -1, 14, new Color(1, 0.6f, 0.4f));
            return;
        }
        foreach (var (x0, x1, y0, y1, mat, depth) in rects)
        {
            var a = ToScreen(x0, y1); var b = ToScreen(x1, y0);
            var dst = new Rect2(a, b - a);
            var tex = TextureOf(mat.Name);
            if (tex?.Texture is Texture2D t && tex.FullWidth > 0 && tex.FullHeight > 0)
            {
                // Texels over this piece: Hammer units / scale (units per texel) at full size, then down to the
                // decoded size. Measured from the wall's origin, so pieces line up like world-aligned textures.
                float sx = t.GetWidth() / (float)tex.FullWidth / mat.Scale, sy = t.GetHeight() / (float)tex.FullHeight / mat.Scale;
                var src = new Rect2(x0 * sx, (WallHeight - y1) * sy, (x1 - x0) * sx, (y1 - y0) * sy);
                DrawTextureRectRegion(t, dst, src);
            }
            else DrawRect(dst, MaterialPreviews.FallbackColor(mat.Name));
            // A recessed piece: the frame's shadow along its top and left inside edges, as deep as the recess.
            if (depth >= PatternFaces.MinDepth)
            {
                float sh = MathF.Max(2f, MathF.Min(depth * ppu, MathF.Min(dst.Size.X, dst.Size.Y) * 0.3f));
                var shade = new Color(0, 0, 0, 0.45f);
                DrawRect(new Rect2(dst.Position, new Vector2(dst.Size.X, sh)), shade);
                DrawRect(new Rect2(dst.Position + new Vector2(0, sh), new Vector2(sh, dst.Size.Y - sh)), shade with { A = 0.3f });
            }
        }

        // The edited layer: outline its pieces.
        if (Highlight >= 0 && Highlight < Pattern.Layers.Count)
        {
            var layer = Pattern.Layers[Highlight];
            foreach (var (x0, x1, y0, y1, _, _) in rects)
                if (PatternFaces.Covers(layer, (x0 + x1) * 0.5f, (y0 + y1) * 0.5f) && IsTop(Highlight, (x0 + x1) * 0.5f, (y0 + y1) * 0.5f))
                {
                    var a = ToScreen(x0, y1); var b = ToScreen(x1, y0);
                    DrawRect(new Rect2(a, b - a), new Color(1f, 0.85f, 0.2f, 0.9f), false, 1.5f);
                }
        }

        // Frame and a ruler every 128u (labels every 256u).
        var font = GetThemeDefaultFont();
        var muted = new Color(1, 1, 1, 0.45f);
        DrawRect(new Rect2(ToScreen(0, WallHeight), new Vector2(WallWidth, WallHeight) * ppu), new Color(1, 1, 1, 0.35f), false, 1f);
        for (float x = 0; x <= WallWidth + 0.1f; x += 128)
        {
            var p = ToScreen(x, 0);
            DrawLine(p, p + new Vector2(0, 6), muted, 1f);
            if ((int)x % 256 == 0) DrawString(font, p + new Vector2(-12, 20), $"{x:0}", HorizontalAlignment.Left, -1, 11, muted);
        }
        for (float y = 0; y <= WallHeight + 0.1f; y += 128)
        {
            var p = ToScreen(0, y);
            DrawLine(p, p - new Vector2(6, 0), muted, 1f);
            if ((int)y % 256 == 0) DrawString(font, p + new Vector2(-26, 4), $"{y:0}", HorizontalAlignment.Left, -1, 11, muted);
        }
    }

    /// <summary>Whether layer i is the one showing at (x, y) (no later layer covers it).</summary>
    bool IsTop(int i, float x, float y)
    {
        for (int k = Pattern.Layers.Count - 1; k > i; k--)
            if (PatternFaces.Covers(Pattern.Layers[k], x, y)) return false;
        return true;
    }
}
