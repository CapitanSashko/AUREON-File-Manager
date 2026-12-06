using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Windows.Forms;

namespace Explorer
{
    // Власне малювання списків файлів і дерева: виділення кольором акценту замість системного синього
    internal static class ThemedViews
    {
        private sealed class HotState { public int Index = -1; }
        private static readonly ConditionalWeakTable<ListView, HotState> hotStates = new();

        // ---------- Список файлів ----------

        public static void Attach(ListView lv)
        {
            lv.OwnerDraw = true;
            lv.DrawColumnHeader += DrawHeader;
            lv.DrawItem += (s, e) => { };        // у режимі Details усе малюється в DrawSubItem
            lv.DrawSubItem += DrawSubItem;

            lv.MouseMove += (s, e) =>
            {
                var l = (ListView)s;
                SetHot(l, l.GetItemAt(e.X, e.Y)?.Index ?? -1);
            };
            lv.MouseLeave += (s, e) => SetHot((ListView)s, -1);
            lv.GotFocus += (s, e) => ((ListView)s).Invalidate();    // колір виділення залежить від фокуса
            lv.LostFocus += (s, e) => ((ListView)s).Invalidate();
        }

        private static void SetHot(ListView lv, int index)
        {
            var st = hotStates.GetOrCreateValue(lv);
            if (st.Index == index) return;

            int old = st.Index;
            st.Index = index;

            try
            {
                if (old >= 0 && old < lv.Items.Count) lv.RedrawItems(old, old, false);
                if (index >= 0 && index < lv.Items.Count) lv.RedrawItems(index, index, false);
            }
            catch { }
        }

        private static void DrawHeader(object sender, DrawListViewColumnHeaderEventArgs e)
        {
            var lv = (ListView)sender;
            var p = AppTheme.Current;
            var g = e.Graphics;

            using (var b = new SolidBrush(p.Header))
                g.FillRectangle(b, e.Bounds);

            using (var pen = new Pen(p.Border))
            {
                g.DrawLine(pen, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
                g.DrawLine(pen, e.Bounds.Right - 1, e.Bounds.Top + 4, e.Bounds.Right - 1, e.Bounds.Bottom - 5);
            }

            var align = e.Header.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left;
            var r = Rectangle.Inflate(e.Bounds, -8, 0);
            TextRenderer.DrawText(g, e.Header.Text, lv.Font, r, p.TextMuted,
                align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        private static void DrawSubItem(object sender, DrawListViewSubItemEventArgs e)
        {
            var lv = (ListView)sender;
            var p = AppTheme.Current;
            var g = e.Graphics;

            // Заголовок секції по даті (передається через Tag елемента)
            if (e.Item.Tag is FileEntry headerEntry && headerEntry.IsGroupHeader)
            {
                if (e.ColumnIndex != 0) return;

                var row = e.Item.GetBounds(ItemBoundsPortion.Entire);
                bool selected = e.Item.Selected;
                bool hot = hotStates.TryGetValue(lv, out var hst) && hst.Index == e.ItemIndex;

                Color bg = selected
                    ? Palette.Mix(p.Content, p.Accent, p.IsDark ? 0.24 : 0.16)
                    : hot
                        ? Palette.Mix(p.Content, p.Accent, 0.08)
                        : Palette.Mix(p.Content, p.Header, 0.55);

                using (var br = new SolidBrush(bg))
                    g.FillRectangle(br, row);

                // Лівий акцентний маркер секції
                using (var ab = new SolidBrush(p.Accent))
                    g.FillRectangle(ab, row.Left, row.Top + 3, 3, row.Height - 6);

                string chevron = headerEntry.IsCollapsed ? "▸" : "▾";
                string title = $"{chevron}  {headerEntry.Name}";
                string badge = $"{headerEntry.GroupCount}";

                using var boldFont = new Font(lv.Font, FontStyle.Bold);
                var titleSize = TextRenderer.MeasureText(g, title, boldFont, Size.Empty, TextFormatFlags.NoPadding);
                var badgeSize = TextRenderer.MeasureText(g, badge, lv.Font, Size.Empty, TextFormatFlags.NoPadding);

                var titleRect = new Rectangle(row.Left + 10, row.Top, titleSize.Width + 6, row.Height);
                TextRenderer.DrawText(g, title, boldFont, titleRect, p.Accent,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

                var badgeRect = new Rectangle(row.Right - badgeSize.Width - 12, row.Top, badgeSize.Width + 4, row.Height);
                TextRenderer.DrawText(g, badge, lv.Font, badgeRect, p.TextMuted,
                    TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);

                int lineStart = titleRect.Right + 8;
                int lineEnd = badgeRect.Left - 10;
                if (lineEnd > lineStart)
                {
                    using var pen = new Pen(Palette.Mix(p.Border, p.Accent, 0.25));
                    int y = row.Top + row.Height / 2;
                    g.DrawLine(pen, lineStart, y, lineEnd, y);
                }

                return;
            }

            // Клітинка: для першої колонки беремо ширину колонки від початку рядка (e.Bounds у ній ненадійний)
            Rectangle cell = e.Bounds;
            if (e.ColumnIndex == 0)
            {
                var row = e.Item.GetBounds(ItemBoundsPortion.Entire);
                cell = new Rectangle(row.Left, row.Top, lv.Columns[0].Width, row.Height);
            }

            bool isSelected = e.Item.Selected;
            bool isHot = hotStates.TryGetValue(lv, out var st) && st.Index == e.ItemIndex;

            Color back = e.Item.BackColor;   // фон активної панелі або колір позначення
            if (isSelected)
                back = lv.Focused
                    ? Palette.Mix(p.Content, p.Accent, p.IsDark ? 0.30 : 0.22)
                    : Palette.Mix(p.Content, p.TextMuted, 0.20);
            else if (isHot)
                back = Palette.Mix(back, p.Accent, 0.09);

            using (var br = new SolidBrush(back))
                g.FillRectangle(br, cell);

            // акцентна смужка зліва в активного виділеного рядка
            if (e.ColumnIndex == 0 && isSelected && lv.Focused)
            {
                using var ab = new SolidBrush(p.Accent);
                g.FillRectangle(ab, cell.Left, cell.Top, 2, cell.Height);
            }

            int textLeft = cell.Left + 6;
            var il = lv.SmallImageList;
            if (e.ColumnIndex == 0 && il != null)
            {
                int idx = il.Images.IndexOfKey(e.Item.ImageKey);
                if (idx >= 0)
                    il.Draw(g, cell.Left + 4, cell.Top + (cell.Height - il.ImageSize.Height) / 2, idx);
                textLeft = cell.Left + 4 + il.ImageSize.Width + 6;
            }

            var textRect = new Rectangle(textLeft, cell.Top, Math.Max(0, cell.Right - textLeft - 4), cell.Height);
            var align = e.Header.TextAlign == HorizontalAlignment.Right ? TextFormatFlags.Right : TextFormatFlags.Left;

            Color textColor = e.ColumnIndex == 0 ? p.Text : p.TextMuted;

            // Підсвічування свіжості в колонці "Змінено" (індекс 3)
            if (e.ColumnIndex == 3 && e.Item.Tag is FileEntry fileEntry && !fileEntry.IsParent)
            {
                var (_, freshness) = DateGrouping.FormatRelative(fileEntry.Modified);
                if (freshness > 0)
                    textColor = Palette.Mix(p.TextMuted, p.Accent, freshness * 0.85);
            }

            TextRenderer.DrawText(g, e.SubItem.Text, lv.Font, textRect, textColor,
                align | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
                TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
        }

        // ---------- Дерево ----------

        public static void AttachTree(TreeView tv)
        {
            if (tv is ThemedTreeView) return;
            tv.DrawMode = TreeViewDrawMode.OwnerDrawText;
            tv.DrawNode += (s, e) =>
            {
                if (e.Node == null || e.Bounds.IsEmpty)
                {
                    e.DrawDefault = true;
                    return;
                }

                var p = AppTheme.Current;
                bool selected = (e.State & TreeNodeStates.Selected) != 0;

                Color back = tv.BackColor;
                if (selected)
                    back = tv.Focused
                        ? Palette.Mix(p.Surface, p.Accent, p.IsDark ? 0.30 : 0.22)
                        : Palette.Mix(p.Surface, p.TextMuted, 0.20);

                var r = Rectangle.Inflate(e.Bounds, 2, 0);
                using (var b = new SolidBrush(back))
                    e.Graphics.FillRectangle(b, r);

                TextRenderer.DrawText(e.Graphics, e.Node.Text, e.Node.NodeFont ?? tv.Font, r, p.Text,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter |
                    TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            };

            tv.GotFocus += (s, e) => tv.Invalidate();
            tv.LostFocus += (s, e) => tv.Invalidate();
        }
    }
}
