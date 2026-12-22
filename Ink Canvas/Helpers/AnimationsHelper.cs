using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Ink_Canvas.Helpers
{
    internal class AnimationsHelper
    {
        /// <summary>同一元素上正在运行的显示/隐藏动画，重复打开前先取消，避免旧 Completed 把新显示的面板又收掉。</summary>
        private static readonly System.Collections.Generic.Dictionary<UIElement, Storyboard> RunningAnimations =
            new System.Collections.Generic.Dictionary<UIElement, Storyboard>();

        private static void StopRunningAnimation(UIElement element)
        {
            if (element == null) return;
            Storyboard old;
            lock (RunningAnimations)
            {
                if (!RunningAnimations.TryGetValue(element, out old)) return;
                RunningAnimations.Remove(element);
            }
            try
            {
                if (old != null)
                {
                    old.Stop(element as FrameworkElement);
                }
            }
            catch { }
        }

        private static void TrackAnimation(UIElement element, Storyboard sb)
        {
            if (element == null) return;
            lock (RunningAnimations)
            {
                RunningAnimations[element] = sb;
            }
        }

        private static void ClearAnimation(UIElement element, Storyboard sb)
        {
            if (element == null) return;
            lock (RunningAnimations)
            {
                Storyboard current;
                if (RunningAnimations.TryGetValue(element, out current) && ReferenceEquals(current, sb))
                {
                    RunningAnimations.Remove(element);
                }
            }
        }

        public static void ShowWithSlideFromBottomAndFade(UIElement element, double duration = 0.15)
        {
            try
            {
                if (element == null)
                    throw new ArgumentNullException(nameof(element));

                // 正在隐藏尚未 Collapsed 的面板再次 Show：先停掉旧动画再展开，
                // 否则旧 Completed 会在新动画后把面板重新 Collapsed（闪一下就没了）。
                bool wasVisible = element.Visibility == Visibility.Visible;
                StopRunningAnimation(element);
                if (wasVisible) return;

                // 面板被拖动后，偏移量保存在 RenderTransform 上。这里必须沿用当前偏移
                // （而不是换成 (0,0) 的新 TranslateTransform），否则展开动画会先把面板拉回初始位置。
                var current = element.RenderTransform as TranslateTransform;
                double offsetX = current?.X ?? 0;
                double offsetY = current?.Y ?? 0;
                var translate = new TranslateTransform(offsetX, offsetY);
                element.RenderTransform = translate;

                var sb = new Storyboard();

                var fadeInAnimation = new DoubleAnimation
                {
                    From = 0.5,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(fadeInAnimation, new PropertyPath(UIElement.OpacityProperty));

                // 滑动动画（在当前偏移附近滑动 10px，不改变最终位置）
                var slideAnimation = new DoubleAnimation
                {
                    From = offsetY + 10, // 滑动距离
                    To = offsetY,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(slideAnimation, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));

                sb.Children.Add(fadeInAnimation);
                sb.Children.Add(slideAnimation);

                // 动画结束后清掉动画值，让 RenderTransform 始终等于真实偏移（下次展开/收起才读得准）
                sb.Completed += (s, e) =>
                {
                    try
                    {
                        translate.BeginAnimation(TranslateTransform.YProperty, null);
                        translate.Y = offsetY;
                    }
                    catch { }
                    ClearAnimation(element, sb);
                };

                element.Visibility = Visibility.Visible;

                sb.Begin((FrameworkElement)element);
                TrackAnimation(element, sb);
            }
            catch { }
        }

        public static void ShowWithSlideFromLeftAndFade(UIElement element, double duration = 0.25)
        {
            try
            {
                if (element.Visibility == Visibility.Visible) return;

                if (element == null)
                    throw new ArgumentNullException(nameof(element));

                var sb = new Storyboard();

                var fadeInAnimation = new DoubleAnimation
                {
                    From = 0.5,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(fadeInAnimation, new PropertyPath(UIElement.OpacityProperty));

                var slideAnimation = new DoubleAnimation
                {
                    From = element.RenderTransform.Value.OffsetX - 20, // 滑动距离
                    To = 0,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(slideAnimation, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.X)"));

                sb.Children.Add(fadeInAnimation);
                sb.Children.Add(slideAnimation);

                element.Visibility = Visibility.Visible;
                element.RenderTransform = new TranslateTransform();

                sb.Begin((FrameworkElement)element);
            }
            catch { }
        }

        public static void ShowWithScaleFromLeft(UIElement element, double duration = 0.5)
        {
            try
            {
                if (element.Visibility == Visibility.Visible) return;

                if (element == null)
                    throw new ArgumentNullException(nameof(element));

                var sb = new Storyboard();

                var scaleXAnimation = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(scaleXAnimation, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleX)"));

                var scaleYAnimation = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(scaleYAnimation, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleY)"));

                sb.Children.Add(scaleXAnimation);
                sb.Children.Add(scaleYAnimation);

                element.Visibility = Visibility.Visible;
                element.RenderTransformOrigin = new Point(0, 0.5); // 左侧中心点为基准
                element.RenderTransform = new ScaleTransform(0, 0);

                sb.Begin((FrameworkElement)element);
            }
            catch { }
        }

        public static void ShowWithScaleFromRight(UIElement element, double duration = 0.5)
        {
            try
            {
                if (element.Visibility == Visibility.Visible) return;

                if (element == null)
                    throw new ArgumentNullException(nameof(element));

                var sb = new Storyboard();

                var scaleXAnimation = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(scaleXAnimation, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleX)"));

                var scaleYAnimation = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(scaleYAnimation, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleY)"));

                sb.Children.Add(scaleXAnimation);
                sb.Children.Add(scaleYAnimation);

                element.Visibility = Visibility.Visible;
                element.RenderTransformOrigin = new Point(1, 0.5); // 右侧中心点为基准
                element.RenderTransform = new ScaleTransform(0, 0);

                sb.Begin((FrameworkElement)element);
            }
            catch { }
        }

        public static void ShowWithScaleFromBottom(UIElement element, double duration = 0.5)
        {
            try
            {
                if (element.Visibility == Visibility.Visible) return;

                if (element == null)
                    throw new ArgumentNullException(nameof(element));

                var sb = new Storyboard();

                var scaleXAnimation = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(scaleXAnimation, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleX)"));

                var scaleYAnimation = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(scaleYAnimation, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleY)"));

                sb.Children.Add(scaleXAnimation);
                sb.Children.Add(scaleYAnimation);

                element.Visibility = Visibility.Visible;
                element.RenderTransformOrigin = new Point(0.5, 1); // 底部中心点为基准
                element.RenderTransform = new ScaleTransform(1, 0);

                sb.Begin((FrameworkElement)element);
            }
            catch { }
        }

        public static void HideWithSlideAndFade(UIElement element, double duration = 0.15)
        {
            try
            {
                if (element == null)
                    throw new ArgumentNullException(nameof(element));

                bool wasCollapsed = element.Visibility == Visibility.Collapsed;
                StopRunningAnimation(element);
                if (wasCollapsed) return;

                // 同 ShowWithSlideFromBottomAndFade：沿用当前拖动偏移，否则收起动画会先把面板
                // 拉回初始位置再淡出（表现为“隐藏时先回到原位闪现一下”）。
                var current = element.RenderTransform as TranslateTransform;
                double offsetX = current?.X ?? 0;
                double offsetY = current?.Y ?? 0;
                var translate = new TranslateTransform(offsetX, offsetY);
                element.RenderTransform = translate;

                var sb = new Storyboard();

                var fadeOutAnimation = new DoubleAnimation
                {
                    From = 1,
                    To = 0,
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(fadeOutAnimation, new PropertyPath(UIElement.OpacityProperty));

                // 滑动动画（从当前偏移向下滑 10px）
                var slideAnimation = new DoubleAnimation
                {
                    From = offsetY,
                    To = offsetY + 10, // 滑动距离
                    Duration = TimeSpan.FromSeconds(duration)
                };
                Storyboard.SetTargetProperty(slideAnimation, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.Y)"));

                sb.Children.Add(fadeOutAnimation);
                sb.Children.Add(slideAnimation);

                sb.Completed += (s, e) =>
                {
                    try
                    {
                        // 还原成真实偏移，避免动画残留的 +10 污染“当前位置”
                        translate.BeginAnimation(TranslateTransform.YProperty, null);
                        translate.Y = offsetY;
                    }
                    catch { }
                    element.Visibility = Visibility.Collapsed;
                    ClearAnimation(element, sb);
                };

                sb.Begin((FrameworkElement)element);
                TrackAnimation(element, sb);
            }
            catch { }
        }

    }
}
