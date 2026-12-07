// Settings text: the dock font (Inter) drawn with GDI ClearType (TextRenderer), so it stays crisp.
// Only for opaque surfaces: GDI text writes no alpha, so layered windows draw their own text with GDI+.
using System;
using System.Drawing;
using System.Windows.Forms;

namespace MacDock
{
    static class SetText
    {
        static TextFormatFlags Fix(TextFormatFlags f)
        {
            f |= TextFormatFlags.NoPadding;
            // GDI centres or bottom-aligns a single line only.
            if ((f & TextFormatFlags.WordBreak) == 0) f |= TextFormatFlags.SingleLine;
            return f;
        }

        public static void DrawText(Graphics g, string text, Font font, Rectangle r, Color c, TextFormatFlags f)
        {
            if (string.IsNullOrEmpty(text) || r.Width <= 0 || r.Height <= 0) return;
            text = AppLanguage.Text(text);
            font = Typography.FontFor(font, text);
            // TextRenderer takes its anti-aliasing from this hint.
            var old = g.TextRenderingHint;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
            TextRenderer.DrawText(g, text, font, r, c, Fix(f) | TextFormatFlags.PreserveGraphicsClipping | TextFormatFlags.PreserveGraphicsTranslateTransform);
            g.TextRenderingHint = old;
        }
        public static void DrawText(Graphics g, string text, Font font, Rectangle r, Color c, Color back, TextFormatFlags f) { DrawText(g, text, font, r, c, f); }

        public static Size MeasureText(Graphics g, string text, Font font, Size box, TextFormatFlags f) { return MeasureText(text, font, box, f); }
        public static Size MeasureText(string text, Font font, Size box, TextFormatFlags f)
        {
            if (string.IsNullOrEmpty(text) || font == null) return Size.Empty;
            text = AppLanguage.Text(text);
            font = Typography.FontFor(font, text);
            var limit = new Size(box.Width == int.MaxValue ? 100000 : Math.Max(1, box.Width), box.Height <= 0 ? 100000 : box.Height);
            // An ellipsis flag would clamp the measured width to the box: measure the text itself.
            return TextRenderer.MeasureText(text, font, limit, Fix(f) & ~TextFormatFlags.EndEllipsis);
        }
    }
}
