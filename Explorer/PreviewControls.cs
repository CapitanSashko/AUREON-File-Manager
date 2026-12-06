using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Explorer
{
    // Шапка панелі перегляду: великий значок, ім'я та підзаголовок
    internal sealed class PreviewHeaderBar : Control
    {
        private Bitmap icon;
        private string title = "Перегляд";
        private string subtitle = "";
        private Font titleFont;
        private Font subFont;

        private PreviewHeaderBar previewBar;
        private PropertyList previewProps;
        private CancellationTokenSource previewCts;
        private int previewVersion;

        public PreviewHeaderBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            Height = LogicalToDeviceUnits(68);
            Font = new Font("Segoe UI", 9F);
        }

        public void Set(Bitmap iconBitmap, string newTitle, string newSubtitle)
        {
            icon = iconBitmap;
            title = newTitle ?? "";
            subtitle = newSubtitle ?? "";
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Header);

            using (var line = new Pen(p.Border))
                g.DrawLine(line, 0, Height - 1, Width, Height - 1);

            int pad = LogicalToDeviceUnits(14);
            int x = pad;

            if (icon != null)
            {
                int s = LogicalToDeviceUnits(36);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(icon, new Rectangle(pad, (Height - s) / 2, s, s));
                x += s + LogicalToDeviceUnits(12);
            }

            titleFont ??= new Font("Segoe UI Semibold", 10.5F);
            subFont ??= new Font("Segoe UI", 8.75F);

            int w = Math.Max(0, Width - x - pad);
            var flags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                        TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

            TextRenderer.DrawText(g, title, titleFont, new Rectangle(x, LogicalToDeviceUnits(10), w, Height / 2 - LogicalToDeviceUnits(8)), p.Text, flags);
            TextRenderer.DrawText(g, subtitle, subFont, new Rectangle(x, Height / 2, w, Height / 2 - LogicalToDeviceUnits(10)), p.TextMuted, flags);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                titleFont?.Dispose();
                subFont?.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    // Таблиця «властивість — значення» для файлів без попереднього перегляду
    internal sealed class PropertyList : Control
    {
        private readonly List<(string Key, string Value)> items = new();

        public PropertyList()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);

            Font = new Font("Segoe UI", 9.5F);
        }

        public void SetItems(IEnumerable<(string Key, string Value)> list)
        {
            items.Clear();
            items.AddRange(list);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var p = AppTheme.Current;
            var g = e.Graphics;
            g.Clear(p.Content);

            int pad = LogicalToDeviceUnits(14);
            int rowH = LogicalToDeviceUnits(32);
            int keyW = LogicalToDeviceUnits(96);
            int y = LogicalToDeviceUnits(6);

            using var sep = new Pen(Palette.Mix(p.Content, p.Border, 0.6));
            var baseFlags = TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                            TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;

            foreach (var (key, value) in items)
            {
                TextRenderer.DrawText(g, key, Font, new Rectangle(pad, y, keyW, rowH), p.TextMuted, baseFlags);

                var valueFlags = baseFlags | (key == "Шлях" ? TextFormatFlags.PathEllipsis : TextFormatFlags.EndEllipsis);
                TextRenderer.DrawText(g, value, Font,
                    new Rectangle(pad + keyW + LogicalToDeviceUnits(8), y, Math.Max(0, Width - pad * 2 - keyW - LogicalToDeviceUnits(8)), rowH),
                    p.Text, valueFlags);

                g.DrawLine(sep, pad, y + rowH - 1, Width - pad, y + rowH - 1);
                y += rowH;
            }
        }
    }
}