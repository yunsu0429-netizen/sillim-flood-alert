using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;
using Drawing = System.Drawing;
using D2 = System.Drawing.Drawing2D;

namespace SillimFlood;

/// <summary>리본 버튼 아이콘: 이미지 파일 없이 코드로 그린다. 32×32 좌표로 그리고 2배 해상도(192 DPI)로 만들어 200% 화면에서도 선명하게.</summary>
static class Icons
{
    static readonly Drawing.Color Navy = Drawing.Color.FromArgb(32, 56, 100), Blue = Drawing.Color.FromArgb(41, 105, 230),
        Water = Drawing.Color.FromArgb(58, 136, 228), Wall = Drawing.Color.FromArgb(150, 158, 170), Earth = Drawing.Color.FromArgb(196, 170, 130),
        Orange = Drawing.Color.FromArgb(240, 140, 30), Green = Drawing.Color.FromArgb(28, 150, 96), Red = Drawing.Color.FromArgb(212, 64, 64),
        Yellow = Drawing.Color.FromArgb(240, 190, 40), Purple = Drawing.Color.FromArgb(124, 77, 220);

    /// <summary>버튼에 큰(32)·작은(16) 아이콘을 붙인다.</summary>
    public static T With<T>(this T b, Action<Drawing.Graphics> draw) where T : ButtonData
    {
        b.LargeImage = Render(draw, 64);
        b.Image = Render(draw, 32);
        return b;
    }

    static BitmapSource Render(Action<Drawing.Graphics> draw, int px)
    {
        using var bmp = new Drawing.Bitmap(px, px);
        bmp.SetResolution(192, 192);                                   // 2배 해상도 → 32 DIP / 16 DIP
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = D2.SmoothingMode.AntiAlias;
            g.TextRenderingHint = Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Drawing.Color.Transparent);
            g.ScaleTransform(px / 32f, px / 32f);
            draw(g);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, Drawing.Imaging.ImageFormat.Png);
        ms.Position = 0;
        return BitmapFrame.Create(ms, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
    }

    // ---------- 그리기 도구 ----------
    static Drawing.Pen P(Drawing.Color c, float w = 2.2f) => new(c, w) { StartCap = D2.LineCap.Round, EndCap = D2.LineCap.Round, LineJoin = D2.LineJoin.Round };
    static Drawing.SolidBrush Br(Drawing.Color c, int a = 255) => new(Drawing.Color.FromArgb(a, c));

    static void House(Drawing.Graphics g, float x, float y, float w, float h, Drawing.Color c)
    {
        using var p = P(c);
        using var f = Br(c, 40);
        var pts = new Drawing.PointF[] { new(x, y + h * 0.42f), new(x + w / 2, y), new(x + w, y + h * 0.42f), new(x + w, y + h), new(x, y + h) };
        g.FillPolygon(f, pts);
        g.DrawPolygon(p, pts);
    }

    static void Arrow(Drawing.Graphics g, float x, float y1, float y2, Drawing.Color c)
    {
        using var p = P(c, 2.8f);
        p.CustomEndCap = new D2.AdjustableArrowCap(2.6f, 2.6f, true);
        g.DrawLine(p, x, y1, x, y2);
    }

    static void Waves(Drawing.Graphics g, float x, float y, float w, Drawing.Color c, float wd = 2.2f)
    {
        using var p = P(c, wd);
        var pts = new List<Drawing.PointF>();
        for (float t = 0; t <= w; t += 1f) pts.Add(new(x + t, y + (float)Math.Sin(t / w * Math.PI * 3) * 1.6f));
        g.DrawLines(p, pts.ToArray());
    }

    // ---------- 버튼별 아이콘 ----------
    public static void Import(Drawing.Graphics g)                     // 웹(지구) → 건물
    {
        using (var p = P(Blue, 1.8f)) { g.DrawEllipse(p, 17, 2, 13, 13); g.DrawLine(p, 17, 8.5f, 30, 8.5f); g.DrawEllipse(p, 20.5f, 2, 6, 13); }
        House(g, 2, 13, 17, 17, Navy);
        Arrow(g, 10.5f, 2, 11.5f, Green);
    }

    public static void Export(Drawing.Graphics g)                     // 건물 → 웹(지구)
    {
        using (var p = P(Blue, 1.8f)) { g.DrawEllipse(p, 17, 2, 13, 13); g.DrawLine(p, 17, 8.5f, 30, 8.5f); g.DrawEllipse(p, 20.5f, 2, 6, 13); }
        House(g, 2, 13, 17, 17, Navy);
        Arrow(g, 10.5f, 11.5f, 2, Orange);
    }

    public static void PlaceOpening(Drawing.Graphics g)               // 벽에 창·문
    {
        using (var b = Br(Wall)) g.FillRectangle(b, 2, 4, 28, 26);
        using (var b = Br(Drawing.Color.FromArgb(205, 228, 250))) g.FillRectangle(b, 5, 8, 10, 9);
        using (var p = P(Navy, 1.6f)) { g.DrawRectangle(p, 5, 8, 10, 9); g.DrawLine(p, 10, 8, 10, 17); g.DrawLine(p, 5, 12.5f, 15, 12.5f); }
        using (var b = Br(Drawing.Color.FromArgb(180, 120, 70))) g.FillRectangle(b, 19, 12, 8, 18);
        using (var b = Br(Yellow)) g.FillEllipse(b, 24.5f, 20, 2, 2);
        using (var p = P(Green, 2.4f)) { g.DrawLine(p, 26, 2, 26, 8); g.DrawLine(p, 23, 5, 29, 5); }
    }

    public static void Site(Drawing.Graphics g)                       // 지형 등고선 + 건물 매스
    {
        using (var b = Br(Earth, 90)) g.FillEllipse(b, 1, 6, 30, 22);
        using (var p = P(Drawing.Color.FromArgb(150, 115, 70), 1.5f)) { g.DrawEllipse(p, 1, 6, 30, 22); g.DrawEllipse(p, 6, 10, 20, 14); g.DrawEllipse(p, 11, 14, 10, 6); }
        using var m = Br(Navy);
        g.FillRectangle(m, 7, 4, 5, 9); g.FillRectangle(m, 20, 2, 5, 11); g.FillRectangle(m, 14, 19, 5, 8);
    }

    public static void Restyle(Drawing.Graphics g)                    // 팔레트
    {
        using (var b = Br(Drawing.Color.FromArgb(245, 240, 230))) g.FillEllipse(b, 2, 4, 28, 24);
        using (var p = P(Navy, 1.6f)) g.DrawEllipse(p, 2, 4, 28, 24);
        using (var b = Br(Drawing.Color.White)) g.FillEllipse(b, 18, 18, 6, 6);
        foreach (var (c, x, y) in new[] { (Red, 6f, 10f), (Yellow, 12f, 6.5f), (Green, 19f, 7.5f), (Blue, 7f, 17f) })
            using (var b = Br(c)) g.FillEllipse(b, x, y, 6, 6);
    }

    public static void Refresh(Drawing.Graphics g)                    // 등급 신호등 + 갱신 화살표
    {
        using (var p = P(Blue, 2.6f)) { p.CustomEndCap = new D2.AdjustableArrowCap(2.4f, 2.4f, true); g.DrawArc(p, 3, 3, 26, 26, 200, 290); }
        using (var b = Br(Navy)) g.FillRectangle(b, 12, 8, 8, 17);
        foreach (var (c, y) in new[] { (Red, 9.5f), (Yellow, 14.5f), (Green, 19.5f) })
            using (var b = Br(c)) g.FillEllipse(b, 13.5f, y, 5, 4.5f);
    }

    public static void Generate(Drawing.Graphics g)                   // 반지하 단면 + 별(자동)
    {
        using (var b = Br(Earth, 120)) g.FillRectangle(b, 1, 16, 30, 15);
        using (var p = P(Drawing.Color.FromArgb(120, 95, 60), 1.6f)) g.DrawLine(p, 1, 16, 31, 16);
        using (var p = P(Navy, 2f)) { g.DrawRectangle(p, 6, 6, 18, 21); g.DrawLine(p, 6, 19, 24, 19); }
        using (var b = Br(Drawing.Color.FromArgb(205, 228, 250))) g.FillRectangle(b, 9, 21, 12, 4);
        Star(g, 26, 6, 5.5f, Yellow);
    }

    static void Star(Drawing.Graphics g, float cx, float cy, float r, Drawing.Color c)
    {
        var pts = new Drawing.PointF[8];
        for (int i = 0; i < 8; i++)
        {
            double a = Math.PI / 4 * i - Math.PI / 2, rr = i % 2 == 0 ? r : r * 0.35;
            pts[i] = new((float)(cx + rr * Math.Cos(a)), (float)(cy + rr * Math.Sin(a)));
        }
        using var b = Br(c); g.FillPolygon(b, pts);
        using var p = P(Orange, 0.8f); g.DrawPolygon(p, pts);
    }

    public static void Analyze(Drawing.Graphics g)                    // AI
    {
        using (var path = Rounded(2, 3, 28, 26, 6)) { using var b = Br(Purple); g.FillPath(b, path); }
        using var f = new Drawing.Font("Segoe UI", 13f, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
        using var w = Br(Drawing.Color.White);
        var sf = new Drawing.StringFormat { Alignment = Drawing.StringAlignment.Center, LineAlignment = Drawing.StringAlignment.Center };
        g.DrawString("AI", f, w, new Drawing.RectangleF(2, 4, 28, 24), sf);
        Star(g, 26.5f, 5.5f, 4.5f, Yellow);
    }

    public static void Dashboard(Drawing.Graphics g)                  // 화면 + 막대·선 그래프
    {
        using (var b = Br(Drawing.Color.White)) g.FillRectangle(b, 2, 3, 28, 22);
        using (var b = Br(Navy)) g.FillRectangle(b, 2, 3, 28, 5);
        using (var p = P(Navy, 1.6f)) { g.DrawRectangle(p, 2, 3, 28, 22); g.DrawLine(p, 11, 29, 21, 29); g.DrawLine(p, 16, 25, 16, 29); }
        foreach (var (x, h, c) in new[] { (6f, 6f, Water), (11f, 10f, Water), (16f, 8f, Orange) })
            using (var b = Br(c)) g.FillRectangle(b, x, 23 - h, 3.5f, h);
        using (var p = P(Red, 1.8f)) g.DrawLines(p, new Drawing.PointF[] { new(21, 20), new(24, 14), new(28, 11) });
    }

    public static void Barrier(Drawing.Graphics g)                    // 물 + 차수판
    {
        using (var b = Br(Water, 150)) g.FillRectangle(b, 1, 15, 14, 16);
        Waves(g, 1, 15, 14, Blue);
        using (var b = Br(Wall)) g.FillRectangle(b, 22, 4, 9, 27);
        using (var b = Br(Orange)) g.FillRectangle(b, 15.5f, 9, 5, 22);
        using (var p = P(Drawing.Color.FromArgb(170, 90, 0), 1.4f)) g.DrawRectangle(p, 15.5f, 9, 5, 22);
        using (var p = P(Navy, 1.4f)) { p.DashStyle = D2.DashStyle.Dash; g.DrawLine(p, 1, 9, 21, 9); }
    }

    public static void DeleteGenerated(Drawing.Graphics g)            // 휴지통
    {
        using var p = P(Red, 2.2f);
        using (var b = Br(Red, 35)) g.FillPolygon(b, new Drawing.PointF[] { new(8, 10), new(24, 10), new(22, 29), new(10, 29) });
        g.DrawPolygon(p, new Drawing.PointF[] { new(8, 10), new(24, 10), new(22, 29), new(10, 29) });
        g.DrawLine(p, 5, 7, 27, 7);
        g.DrawLine(p, 13, 7, 14, 3); g.DrawLine(p, 14, 3, 18, 3); g.DrawLine(p, 18, 3, 19, 7);
        g.DrawLine(p, 13.5f, 14, 14, 25); g.DrawLine(p, 18.5f, 14, 18, 25);
    }

    static D2.GraphicsPath Rounded(float x, float y, float w, float h, float r)
    {
        var p = new D2.GraphicsPath();
        p.AddArc(x, y, r * 2, r * 2, 180, 90); p.AddArc(x + w - r * 2, y, r * 2, r * 2, 270, 90);
        p.AddArc(x + w - r * 2, y + h - r * 2, r * 2, r * 2, 0, 90); p.AddArc(x, y + h - r * 2, r * 2, r * 2, 90, 90);
        p.CloseFigure();
        return p;
    }
}
