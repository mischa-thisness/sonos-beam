using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace BeamWin.UI;

public enum TrayOutputKind
{
    Beam,
    Headphones,
    Speakers
}

/// <summary>
/// Dynamically renders crisp, high-DPI system tray icons matching macOS Beam.app 1:1.
/// Shared 0..32 vector specification across Windows (GDI+) and macOS (CoreGraphics):
///   - Beam mode: iconic horizontal Sonos Beam soundbar pill + 3 acoustic dots
///   - Headphones mode: over-ear headphones arc + earcups
///   - Speakers mode: speaker body + acoustic wave arcs
///   - Bottom live volume micro-bar reflecting the active output's volume
///   - Top-right emerald live-mix dot when Peer or Android/Pixel audio is active
/// </summary>
public static class TrayIconRenderer
{
    public static Bitmap RenderBitmap(
        int size,
        TrayOutputKind outputKind,
        bool online,
        bool muted,
        bool pushActive,
        bool mixActive,
        int volume)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);

        float s = size / 32f;
        g.ScaleTransform(s, s);

        bool effectiveOnline = outputKind != TrayOutputKind.Beam || online;

        Color accent = !effectiveOnline
            ? Color.FromArgb(185, 190, 200)
            : muted
                ? Color.FromArgb(255, 95, 95)
                : (outputKind == TrayOutputKind.Beam && pushActive)
                    ? Color.FromArgb(56, 217, 245)
                    : Color.FromArgb(96, 205, 255);

        Color darkFill = Color.FromArgb(effectiveOnline ? 245 : 205, 20, 25, 34);

        switch (outputKind)
        {
            case TrayOutputKind.Headphones:
                DrawHeadphonesGlyph(g, accent, darkFill, muted);
                break;

            case TrayOutputKind.Speakers:
                DrawSpeakersGlyph(g, accent, darkFill, muted);
                break;

            default:
                DrawBeamPillGlyph(g, accent, darkFill, effectiveOnline, muted);
                break;
        }

        // Live volume micro-bar underneath (mirrors active output volume 1:1 with macOS)
        if (effectiveOnline)
        {
            using var trackPen = new Pen(Color.FromArgb(105, 255, 255, 255), 2.7f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round
            };
            g.DrawLine(trackPen, 4.5f, 27.5f, 27.5f, 27.5f);
            if (!muted && volume > 0)
            {
                float fillW = Math.Clamp(volume / 100f, 0f, 1f) * 23f;
                using var fillPen = new Pen(accent, 2.7f)
                {
                    StartCap = LineCap.Round,
                    EndCap = LineCap.Round
                };
                g.DrawLine(fillPen, 4.5f, 27.5f, 4.5f + fillW, 27.5f);
            }
        }

        // Live Mix badge dot (top-right) when Peer or Android/Pixel audio is actively routed
        if (mixActive)
        {
            using var halo = new SolidBrush(Color.FromArgb(240, 16, 20, 28));
            g.FillEllipse(halo, 22.0f, 0.8f, 9.0f, 9.0f);
            using var emerald = new SolidBrush(Color.FromArgb(255, 76, 223, 122));
            g.FillEllipse(emerald, 23.4f, 2.2f, 6.2f, 6.2f);
        }

        return bmp;
    }

    private static void DrawBeamPillGlyph(Graphics g, Color accent, Color darkFill, bool online, bool muted)
    {
        using var barPath = RoundedRect(new RectangleF(1.5f, 6.5f, 29f, 14f), 7f);
        using var fillBrush = new SolidBrush(darkFill);
        using var strokePen = new Pen(accent, 2.6f);
        g.FillPath(fillBrush, barPath);
        g.DrawPath(strokePen, barPath);

        if (muted && online)
        {
            using var slashPen = new Pen(accent, 2.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(slashPen, 7f, 3.8f, 25f, 22.8f);
        }
        else
        {
            using var dotBrush = new SolidBrush(Color.White);
            float[] xs = { 9.5f, 16f, 22.5f };
            foreach (var x in xs)
            {
                g.FillEllipse(dotBrush, x - 1.9f, 13.5f - 1.9f, 3.8f, 3.8f);
            }
        }
    }

    private static void DrawHeadphonesGlyph(Graphics g, Color accent, Color darkFill, bool muted)
    {
        // Clean headband arc (top 180 deg)
        using var bandPen = new Pen(accent, 2.6f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        g.DrawArc(bandPen, 6.2f, 3.6f, 19.6f, 19.6f, 180f, 180f);

        // Left & right earcups
        using var leftCup = RoundedRect(new RectangleF(4.4f, 12.2f, 5.6f, 10.2f), 2.7f);
        using var rightCup = RoundedRect(new RectangleF(22.0f, 12.2f, 5.6f, 10.2f), 2.7f);
        using var fillBrush = new SolidBrush(darkFill);
        using var cupPen = new Pen(accent, 2.2f);
        g.FillPath(fillBrush, leftCup);
        g.DrawPath(cupPen, leftCup);
        g.FillPath(fillBrush, rightCup);
        g.DrawPath(cupPen, rightCup);

        if (muted)
        {
            using var slashPen = new Pen(accent, 2.7f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(slashPen, 6.5f, 4.0f, 25.5f, 22.8f);
        }
    }

    private static void DrawSpeakersGlyph(Graphics g, Color accent, Color darkFill, bool muted)
    {
        var pts = new[]
        {
            new PointF(4.5f, 10.5f),
            new PointF(9.5f, 10.5f),
            new PointF(15.2f, 5.8f),
            new PointF(15.2f, 21.2f),
            new PointF(9.5f, 16.5f),
            new PointF(4.5f, 16.5f)
        };
        using var fillBrush = new SolidBrush(darkFill);
        using var pen = new Pen(accent, 2.3f) { LineJoin = LineJoin.Round };
        g.FillPolygon(fillBrush, pts);
        g.DrawPolygon(pen, pts);

        if (muted)
        {
            using var xPen = new Pen(accent, 2.5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(xPen, 19.5f, 9.5f, 26.5f, 17.5f);
            g.DrawLine(xPen, 26.5f, 9.5f, 19.5f, 17.5f);
        }
        else
        {
            using var wavePen = new Pen(accent, 2.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            // Circular acoustic wave arcs matching macOS CoreGraphics 1:1
            g.DrawArc(wavePen, 14.1f, 9.0f, 9.0f, 9.0f, -50f, 100f);
            g.DrawArc(wavePen, 13.4f, 6.3f, 14.4f, 14.4f, -52f, 104f);
        }
    }

    public static IntPtr CreateTrayHicon(
        TrayOutputKind outputKind,
        bool online,
        bool muted,
        bool pushActive,
        bool mixActive,
        int volume,
        int size = 32)
    {
        using var bmp = RenderBitmap(size, outputKind, online, muted, pushActive, mixActive, volume);
        return bmp.GetHicon();
    }

    public static Icon CreateTrayIcon(bool online, bool muted, bool pushActive, int volume, int size = 32)
    {
        using var bmp = RenderBitmap(size, TrayOutputKind.Beam, online, muted, pushActive, mixActive: false, volume);
        var icoBytes = BuildMultiSizeIco(new[] { bmp });
        using var ms = new MemoryStream(icoBytes);
        return new Icon(ms);
    }

    public static void SaveAppIconFile(string path)
    {
        int[] sizes = { 16, 24, 32, 48, 64, 256 };
        var bitmaps = new List<Bitmap>(sizes.Length);
        try
        {
            foreach (var sz in sizes)
            {
                bitmaps.Add(RenderBitmap(sz, TrayOutputKind.Beam, online: true, muted: false, pushActive: false, mixActive: false, volume: 65));
            }
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllBytes(path, BuildMultiSizeIco(bitmaps));
        }
        finally
        {
            foreach (var b in bitmaps) b.Dispose();
        }
    }

    public static void SavePreviewIcons(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var samples = new (string Name, TrayOutputKind Kind, bool Online, bool Muted, bool Push, bool Mix, int Vol)[]
        {
            ("win_icon_beam.png", TrayOutputKind.Beam, true, false, false, false, 60),
            ("win_icon_headphones_mix.png", TrayOutputKind.Headphones, true, false, false, true, 40),
            ("win_icon_headphones_muted.png", TrayOutputKind.Headphones, true, true, false, true, 40),
            ("win_icon_speakers.png", TrayOutputKind.Speakers, true, false, false, false, 70),
        };
        foreach (var s in samples)
        {
            using var bmp = RenderBitmap(64, s.Kind, s.Online, s.Muted, s.Push, s.Mix, s.Vol);
            bmp.Save(Path.Combine(outDir, s.Name), ImageFormat.Png);
        }
    }

    private static byte[] BuildMultiSizeIco(IReadOnlyList<Bitmap> bitmaps)
    {
        var payloads = new List<byte[]>(bitmaps.Count);
        foreach (var bmp in bitmaps)
        {
            if (bmp.Width >= 256 || bmp.Height >= 256)
            {
                using var png = new MemoryStream();
                bmp.Save(png, ImageFormat.Png);
                payloads.Add(png.ToArray());
            }
            else
            {
                payloads.Add(EncodeDibIconImage(bmp));
            }
        }

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true))
        {
            bw.Write((ushort)0);
            bw.Write((ushort)1);
            bw.Write((ushort)bitmaps.Count);

            uint offset = (uint)(6 + 16 * bitmaps.Count);
            for (int i = 0; i < bitmaps.Count; i++)
            {
                var b = bitmaps[i];
                var p = payloads[i];
                bw.Write((byte)(b.Width >= 256 ? 0 : b.Width));
                bw.Write((byte)(b.Height >= 256 ? 0 : b.Height));
                bw.Write((byte)0);
                bw.Write((byte)0);
                bw.Write((ushort)1);
                bw.Write((ushort)32);
                bw.Write((uint)p.Length);
                bw.Write(offset);
                offset += (uint)p.Length;
            }

            foreach (var p in payloads)
            {
                bw.Write(p);
            }
        }
        return ms.ToArray();
    }

    private static byte[] EncodeDibIconImage(Bitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        int xorBytes = w * h * 4;
        int andStride = ((w + 31) / 32) * 4;
        int andBytes = andStride * h;

        var data = new byte[40 + xorBytes + andBytes];
        using (var ms = new MemoryStream(data))
        using (var bw = new BinaryWriter(ms))
        {
            bw.Write(40);
            bw.Write(w);
            bw.Write(h * 2);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write(0);
            bw.Write(xorBytes + andBytes);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
        }

        var rect = new Rectangle(0, 0, w, h);
        var bd = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var raw = new byte[Math.Abs(bd.Stride) * h];
            Marshal.Copy(bd.Scan0, raw, 0, raw.Length);

            int xorBase = 40;
            int andBase = 40 + xorBytes;

            for (int y = 0; y < h; y++)
            {
                int srcRow = (h - 1 - y) * bd.Stride;
                int dstXorRow = xorBase + y * w * 4;
                int dstAndRow = andBase + y * andStride;

                for (int x = 0; x < w; x++)
                {
                    int si = srcRow + x * 4;
                    int di = dstXorRow + x * 4;
                    data[di] = raw[si];
                    data[di + 1] = raw[si + 1];
                    data[di + 2] = raw[si + 2];
                    data[di + 3] = raw[si + 3];

                    if (raw[si + 3] == 0)
                    {
                        data[dstAndRow + (x >> 3)] |= (byte)(0x80 >> (x & 7));
                    }
                }
            }
        }
        finally
        {
            bmp.UnlockBits(bd);
        }

        return data;
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2f;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
