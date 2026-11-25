using Microsoft.Win32;
using iNKORE.UI.WPF.Modern;
using System;
using System.Windows;
using System.Windows.Media;
using Application = System.Windows.Application;
using System.Windows.Controls;
using System.Linq;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        public string GetMainWindowTheme()
        {
            if (currentMode != 0)
            {
                return Settings.Canvas.UsingWhiteboard ? "Light" : "Dark";
            }
            else
            {
                return (ThemeManager.GetRequestedTheme(window).ToString() == "Light") ? "Light" : "Dark";
            }
        }

        void RemoveResourceDictionary(Uri uri)
        {
            Helpers.ResourceDictionaryHelper.Remove(uri);
        }

        private void ComboBoxTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            // 固定浅色：不再提供深色/跟随系统选项
            Settings.Appearance.Theme = 0;
            SystemEvents_UserPreferenceChanged(null, null);
            SaveSettingsToFile();
        }

        private void SetBoardTheme()
        {
            var lightBoardUri = new Uri("Resources/Styles/Light-Board.xaml", UriKind.Relative);
            var darkBoardUri = new Uri("Resources/Styles/Dark-Board.xaml", UriKind.Relative);
            bool wantLight = Settings.Canvas.UsingWhiteboard;
            var wantedUri = wantLight ? lightBoardUri : darkBoardUri;
            var staleUri = wantLight ? darkBoardUri : lightBoardUri;

            // 顺序很关键：必须先移除「当前应生效」的旧字典，再重新合并。
            //
            // 原实现是「先 MergeOnce(目标) 再 Remove(另一个)」：当目标字典仍留在
            // MergedDictionaries 里（例如深→浅→深 的往返切换），MergeOnce 只会把它挪到末尾、
            // 不会重新加载内容，于是该字典中通过 DynamicResource 绑定的白板栏按钮图标颜色
            // 保持切换前的旧值 —— 表现为「切完主题后底部有几个按钮颜色没刷新，点一下才恢复」。
            //
            // 改为「先 Remove 目标（强制失效现有引用）→ 再 MergeOnce 重新加载」，
            // 让所有 DynamicResource 引用都重新解析一次，无需用户点击触发。
            Helpers.ResourceDictionaryHelper.Remove(wantedUri);
            Helpers.ResourceDictionaryHelper.MergeOnce(wantedUri);

            // 另一个主题字典必须清掉，避免两份同时存在时后者覆盖前者造成串色
            Helpers.ResourceDictionaryHelper.Remove(staleUri);

            // 资源字典换过之后，白板栏已实例化的按钮不会自动重绘 DynamicResource 取值，
            // 主动让其失效一次，保证切换后立刻显示正确配色。
            InvalidateBoardBarResourceBindings();
        }

        /// <summary>
        /// 主题字典替换后，强制白板栏与浮动栏中依赖主题资源的元素重新解析 DynamicResource。
        /// 仅做失效标记 + 局部重绘，不重建视觉树。
        /// </summary>
        private void InvalidateBoardBarResourceBindings()
        {
            try
            {
                // 重新求值根窗口的资源查找结果
                InvalidateVisual();

                // 注意：BorderFloatingBarMainControls / GridBackgroundCover 是 MW_XamlForwarders 里的
                // dynamic 转发器（FindXamlPart 动态查找），不能直接放进 FrameworkElement[] 强类型数组，
                // 这里统一按 object 接收后再做类型判断，避免运行期绑定异常。
                InvalidateIfElement(BorderFloatingBarMoveControls);
                InvalidateIfElement(BorderDrawShape);
                InvalidateIfElement(BorderFloatingBarMainControls);
                InvalidateIfElement(GridBackgroundCover);

                // 白板工具栏按钮逐一失效：图标/文字颜色都以 DynamicResource 绑定在按钮及其子元素上。
                // BoardToolsPanel 位于 MW_Board.xaml，需经 MWBoardHost 转发访问（不是本类字段）。
                Panel boardPanel = null;
                try { boardPanel = MWBoardHost?.BoardToolsPanel as Panel; } catch { }
                if (boardPanel != null)
                {
                    InvalidateTree(boardPanel);
                }
            }
            catch (Exception ex)
            {
                Helpers.LogHelper.WriteLogToFile($"刷新白板栏主题绑定失败: {ex.Message}", Helpers.LogHelper.LogType.Trace);
            }
        }

        /// <summary>对单个元素做失效重绘（兼容 dynamic 转发器传入的任何对象）。</summary>
        private static void InvalidateIfElement(object candidate)
        {
            var fe = candidate as FrameworkElement;
            if (fe == null) return;
            fe.InvalidateVisual();
            fe.InvalidateMeasure();
        }

        /// <summary>递归让元素树重新求值资源引用并重绘。</summary>
        private static void InvalidateTree(DependencyObject node)
        {
            if (node == null) return;
            int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < count; i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(node, i);
                var fe = child as FrameworkElement;
                if (fe != null)
                {
                    fe.InvalidateVisual();
                    // 弹一次资源引用变更，促使 DynamicResource 重新查找
                    fe.InvalidateProperty(FrameworkElement.StyleProperty);
                }
                InvalidateTree(child);
            }
        }

        private void SetTheme()
        {
            var lightUri = new Uri("Resources/Styles/Light.xaml", UriKind.Relative);
            var darkUri = new Uri("Resources/Styles/Dark.xaml", UriKind.Relative);

            // 软件不提供全局暗色模式：窗口、设置页、弹窗永远浅色。
            // 白板深色只由画布底色决定（下方 SetBoardTheme 合并 Dark-Board 字典）。
            ThemeManager.SetRequestedTheme(window, ElementTheme.Light);
            ThemeManager.Current.ApplicationTheme = ApplicationTheme.Light;
            Helpers.ResourceDictionaryHelper.MergeOnce(lightUri);
            RemoveResourceDictionary(darkUri);

            SetBoardTheme(); // 白板栏/白板内控件按画布底色亮暗切换

            Helpers.ResourceDictionaryHelper.ApplyPopupWindowTheme(true);
            SyncOpenWindowTheme(true);

            if (!Settings.Appearance.IsColorfulViewboxFloatingBar) // 还原浮动工具栏背景色
            {
                EnableTwoFingerGestureBorder.Background = BorderDrawShape.Background;
                BorderFloatingBarMainControls.Background = BorderDrawShape.Background;
                BorderFloatingBarMoveControls.Background = BorderDrawShape.Background;
                BtnPPTSlideShowEnd.Background = BorderDrawShape.Background;
            }
        }

        /// <summary>把新主题同步到所有已打开的附属窗口（截图选区窗口为固定深色浮层，跳过）。</summary>
        private void SyncOpenWindowTheme(bool isLight)
        {
            var windows = Application.Current?.Windows;
            if (windows == null) return;

            var elementTheme = isLight ? ElementTheme.Light : ElementTheme.Dark;
            foreach (Window w in windows)
            {
                if (w == null || ReferenceEquals(w, window) || w is ScreenshotSelectorWindow) continue;
                try { ThemeManager.SetRequestedTheme(w, elementTheme); } catch { }
            }
        }

        private void SystemEvents_UserPreferenceChanged(object sender, Microsoft.Win32.UserPreferenceChangedEventArgs e)
        {
            // 固定浅色：不再读取 Settings.Appearance.Theme / 系统主题（用户不需要全局暗色模式）。
            // 画布改色时同样走这里，由 SetBoardTheme 按底色亮暗切换白板栏。
            SetTheme();
        }
    }
}