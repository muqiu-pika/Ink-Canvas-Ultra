using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    /// <summary>
    /// 为设置界面的 Slider 提供触摸屏/触控笔拖动支持（参考 community 同名实现）。
    /// 触摸按住时捕获触摸并按触点位置实时更新 Value，抬手时释放 Thumb/Slider 上残留的
    /// 触摸/笔/鼠标捕获——否则触摸拖完滑块后，下一次点击其它控件会被残留捕获吞掉。
    /// </summary>
    public static class SliderTouchHelper
    {
        private static readonly DependencyProperty TouchSupportInitializedProperty =
            DependencyProperty.RegisterAttached(
                "TouchSupportInitialized",
                typeof(bool),
                typeof(SliderTouchHelper),
                new PropertyMetadata(false));

        private static bool GetTouchSupportInitialized(DependencyObject obj)
        {
            return (bool)obj.GetValue(TouchSupportInitializedProperty);
        }

        private static void SetTouchSupportInitialized(DependencyObject obj, bool value)
        {
            obj.SetValue(TouchSupportInitializedProperty, value);
        }

        public static void AddTouchSupport(Slider slider)
        {
            if (slider == null) return;
            if (GetTouchSupportInitialized(slider)) return;
            SetTouchSupportInitialized(slider, true);

            slider.IsManipulationEnabled = true;
            slider.IsMoveToPointEnabled = true;

            slider.TouchDown += (s, e) => HandleSliderTouch(s, e, slider);
            slider.TouchMove += (s, e) => HandleSliderTouch(s, e, slider);
            slider.TouchUp += (s, e) => HandleSliderTouchEnd(s, e, slider);

            slider.StylusDown += (s, e) => HandleSliderStylus(s, e, slider);
            slider.StylusMove += (s, e) => HandleSliderStylus(s, e, slider);
            slider.StylusUp += (s, e) => HandleSliderStylusEnd(s, e, slider);
        }

        /// <summary>为逻辑/视觉子树中的所有 Slider 添加触摸支持（可重复调用，不会重复挂事件）。</summary>
        public static void AddTouchSupportToAllSliders(DependencyObject root)
        {
            if (root == null) return;
            var visited = new HashSet<DependencyObject>();
            var queue = new Queue<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                if (current == null || !visited.Add(current)) continue;
                if (current is Slider slider && !GetTouchSupportInitialized(slider))
                {
                    AddTouchSupport(slider);
                }
                if (current is Visual)
                {
                    int childCount = VisualTreeHelper.GetChildrenCount(current);
                    for (int i = 0; i < childCount; i++) queue.Enqueue(VisualTreeHelper.GetChild(current, i));
                }
                foreach (var child in LogicalTreeHelper.GetChildren(current))
                {
                    if (child is DependencyObject childDep) queue.Enqueue(childDep);
                }
            }
        }

        private static void HandleSliderTouch(object sender, TouchEventArgs e, Slider slider)
        {
            if (slider == null) return;
            if (e.RoutedEvent == UIElement.TouchDownEvent)
            {
                try { slider.CaptureTouch(e.TouchDevice); } catch { }
            }
            var tp = e.GetTouchPoint(slider);
            UpdateSliderValueFromPosition(slider, tp.Position);
            e.Handled = true;
        }

        private static void HandleSliderTouchEnd(object sender, TouchEventArgs e, Slider slider)
        {
            if (slider == null) return;
            try { slider.ReleaseTouchCapture(e.TouchDevice); } catch { }
            ReleaseResidualPointerCaptures(slider);
            // 不标记 Handled：让 WPF 触摸栈完整复位，否则下一次触摸要点两下。
        }

        private static void HandleSliderStylus(object sender, StylusEventArgs e, Slider slider)
        {
            if (slider == null) return;
            if (e.RoutedEvent == UIElement.StylusDownEvent)
            {
                try { slider.CaptureStylus(); } catch { }
            }
            var pts = e.GetStylusPoints(slider);
            if (pts.Count > 0) UpdateSliderValueFromPosition(slider, pts[0].ToPoint());
            e.Handled = true;
        }

        private static void HandleSliderStylusEnd(object sender, StylusEventArgs e, Slider slider)
        {
            if (slider == null) return;
            try { slider.ReleaseStylusCapture(); } catch { }
            ReleaseResidualPointerCaptures(slider);
        }

        private static void ReleaseResidualPointerCaptures(Slider slider)
        {
            try
            {
                ReleaseCapturesInSubtree(slider);
                if (Mouse.Captured is DependencyObject captured && IsWithinSliderTree(captured, slider))
                {
                    Mouse.Capture(null);
                }
            }
            catch { }
        }

        private static void ReleaseCapturesInSubtree(DependencyObject root)
        {
            if (root == null) return;
            if (root is UIElement element)
            {
                try { if (element.AreAnyTouchesCaptured) element.ReleaseAllTouchCaptures(); } catch { }
                try { if (element.IsStylusCaptured) element.ReleaseStylusCapture(); } catch { }
                try { if (element.IsMouseCaptured) element.ReleaseMouseCapture(); } catch { }
            }
            int childCount = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < childCount; i++) ReleaseCapturesInSubtree(VisualTreeHelper.GetChild(root, i));
        }

        private static bool IsWithinSliderTree(DependencyObject element, Slider slider)
        {
            int guard = 0;
            while (element != null && guard++ < 64)
            {
                if (ReferenceEquals(element, slider)) return true;
                element = VisualTreeHelper.GetParent(element);
            }
            return false;
        }

        private static void UpdateSliderValueFromPosition(Slider slider, Point position)
        {
            if (slider == null) return;
            try
            {
                var track = slider.Template?.FindName("PART_Track", slider) as Track;
                if (track != null)
                {
                    var trackBounds = track.TransformToAncestor(slider).TransformBounds(
                        new Rect(0, 0, track.ActualWidth, track.ActualHeight));
                    double relativePosition = 0;
                    if (slider.Orientation == Orientation.Horizontal)
                    {
                        if (trackBounds.Width > 0)
                            relativePosition = Math.Max(0, Math.Min(1, (position.X - trackBounds.X) / trackBounds.Width));
                    }
                    else
                    {
                        if (trackBounds.Height > 0)
                            relativePosition = Math.Max(0, Math.Min(1, (position.Y - trackBounds.Y) / trackBounds.Height));
                    }
                    SetValueFromRelative(slider, relativePosition);
                }
                else
                {
                    UpdateSliderValueFromPositionFallback(slider, position);
                }
            }
            catch
            {
                UpdateSliderValueFromPositionFallback(slider, position);
            }
        }

        private static void UpdateSliderValueFromPositionFallback(Slider slider, Point position)
        {
            if (slider == null) return;
            try
            {
                double relativePosition = 0;
                if (slider.Orientation == Orientation.Horizontal)
                {
                    double w = slider.ActualWidth;
                    if (w > 20) relativePosition = Math.Max(0, Math.Min(1, (position.X - 10) / (w - 20)));
                }
                else
                {
                    double h = slider.ActualHeight;
                    if (h > 20) relativePosition = Math.Max(0, Math.Min(1, (position.Y - 10) / (h - 20)));
                }
                SetValueFromRelative(slider, relativePosition);
            }
            catch { }
        }

        private static void SetValueFromRelative(Slider slider, double relativePosition)
        {
            double newValue = slider.Minimum + relativePosition * (slider.Maximum - slider.Minimum);
            if (slider.IsSnapToTickEnabled && slider.TickFrequency > 0)
            {
                var tickCount = (int)Math.Round((slider.Maximum - slider.Minimum) / slider.TickFrequency);
                var tickIndex = (int)Math.Round(relativePosition * tickCount);
                newValue = slider.Minimum + tickIndex * slider.TickFrequency;
            }
            slider.Value = Math.Max(slider.Minimum, Math.Min(slider.Maximum, newValue));
        }
    }
}
