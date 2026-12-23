using System;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 只用于文档瓦片页的快照复用键。克隆快照器实际写入的是冻结 URI 的源、
    /// 位置/尺寸、拉伸、名称、Tag 与 RenderTransform；指纹记录这些会进入 XAML 的值。
    /// 非瓦片控件、非 URI 格式或未冻结的源退出缓存。
    /// 指纹用于本地守恒判定，不承担跨设备对抗防伪。
    /// </summary>
    internal static class DocumentElementsFingerprint
    {
        internal static bool TryCompute(InkCanvas canvas, out string fingerprint)
        {
            fingerprint = null;
            if (canvas == null) return false;
            var children = canvas.Children;
            if (children == null) return false;
            // 普通空页没有复制大树的成本；文档空页也不值得为几十个控件增加状态。
            if (canvas.Strokes != null && canvas.Strokes.Count == 0) return false;
            // 允许半冻结的 Image 宿主；只为共享源要求 BitmapImage 已冻结、使用绝对 URI。
            bool hasTile = false;
            var text = new StringBuilder(256); text.Append("document-v1|");
            foreach (UIElement item in children)
            {
                var image = item as Image;
                if (image == null) return false;
                var source = image.Source as System.Windows.Media.Imaging.BitmapImage;
                if (source == null || source.UriSource == null || !source.UriSource.IsAbsoluteUri || !source.IsFrozen) return false;
                // 不要求原照片此刻仍能解码：已有缓存瓦片本就用于页面恢复，XAML 只写 URI。
                string fullTag = image.Tag as string;
                if (string.IsNullOrWhiteSpace(fullTag)) return false;
                string path = fullTag;
                int split = fullTag.IndexOf('#');
                if (split > 0) path = fullTag.Substring(0, split);
                if (path.IndexOfAny(System.IO.Path.GetInvalidPathChars()) >= 0) return false;
                string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
                if (ext != ".pdf" && ext != ".docx" && ext != ".xls" && ext != ".xlsx") return false;
                // 下面会确实进入克隆快照的状态不得遗漏；有内嵌效果/裁剪/动画/绑定时候选键不安全。
                if (image.Clip != null || image.Effect != null
                    || image.LayoutTransform != null && !image.LayoutTransform.Value.IsIdentity
                    || image.Style != null && !image.Style.IsSealed || image.Resources.Count != 0
                    || image.HasAnimatedProperties || source.HasAnimatedProperties) return false;
                hasTile = true;
                Append(text, image.Name); Append(text, source.UriSource.OriginalString); Append(text, fullTag);
                AppendDouble(text, InkCanvas.GetLeft(image)); AppendDouble(text, InkCanvas.GetTop(image));
                AppendDouble(text, InkCanvas.GetRight(image)); AppendDouble(text, InkCanvas.GetBottom(image));
                AppendDouble(text, image.Width); AppendDouble(text, image.Height);
                if (image.RenderTransform != null)
                {
                    Matrix m = image.RenderTransform.Value;
                    if (double.IsNaN(m.M11) || double.IsNaN(m.M12) || double.IsNaN(m.M21) || double.IsNaN(m.M22)
                        || double.IsNaN(m.OffsetX) || double.IsNaN(m.OffsetY)) return false;
                    AppendDouble(text, m.M11); AppendDouble(text, m.M12); AppendDouble(text, m.M21); AppendDouble(text, m.M22);
                    AppendDouble(text, m.OffsetX); AppendDouble(text, m.OffsetY);
                }
                Append(text, ((int)image.Stretch).ToString());
                text.Append('\n');
                if (text.Length > 262144) return false;
            }
            if (!hasTile) return false;
            fingerprint = text.ToString();
            return true;
        }

        private static void Append(StringBuilder b, string value)
        {
            // length prefix means paths/names containing the separators cannot collide.
            if (value == null) { b.Append("-1:"); return; }
            b.Append(value.Length).Append(':').Append(value).Append(';');
        }
        private static void AppendDouble(StringBuilder b, double value)
        {
            b.Append(value.ToString("R", CultureInfo.InvariantCulture)).Append(';');
        }
    }
}
