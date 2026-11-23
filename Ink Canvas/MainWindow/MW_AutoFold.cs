using Ink_Canvas.Helpers;
using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        bool isFloatingBarFolded = false, isFloatingBarChangingHideMode = false;
        int _floatingBarHideModeChangeTick = 0; // 记录置位时刻，供定时器超时自愈

        // 自动隐藏状态记忆：希沃白板等触发软件前台时自动收起浮动栏并切到鼠标模式；
        // 触发软件退出后，除展开浮动栏外，还需恢复折叠前的批注工具
        //（用户需求：退出软件以后重新显示 Ink Canvas Ultra 的批注功能）
        private bool _autoFoldedByTriggerApp;
        private DesktopFloatBarMode _modeBeforeAutoFold = DesktopFloatBarMode.Cursor;

        /// <summary>把当前桌面浮动栏工具状态归类为 DesktopFloatBarMode（与进白板快照同一套判定）。</summary>
        private DesktopFloatBarMode CaptureCurrentDesktopFloatBarMode()
        {
            try
            {
                if (IsInkCanvasHiddenByBackground()) return DesktopFloatBarMode.Cursor;
                if (EraserByStrokes_Icon?.Background != null) return DesktopFloatBarMode.EraserByStrokes;
                if (Eraser_Icon?.Background != null) return DesktopFloatBarMode.Eraser;
                if (SymbolIconSelect?.Background != null) return DesktopFloatBarMode.Select;
                return DesktopFloatBarMode.Pen;
            }
            catch
            {
                return DesktopFloatBarMode.Cursor;
            }
        }

        /// <summary>
        /// 自动隐藏解除后按折叠前快照恢复工具：即"触发软件退出后重新显示 Ink Canvas Ultra"。
        /// 与 RestoreDesktopFloatBarModeAfterBoard 相互独立（后者依赖进白板快照，生命周期不同）。
        /// </summary>
        private void RestoreDesktopFloatBarModeAfterAutoFold()
        {
            try
            {
                LogHelper.WriteLogToFile($"自动隐藏解除：恢复折叠前工具 {_modeBeforeAutoFold}", LogHelper.LogType.Info);
                switch (_modeBeforeAutoFold)
                {
                    case DesktopFloatBarMode.Eraser:
                        if (IsInkCanvasHiddenByBackground()) BtnHideInkCanvas_Click(null, null);
                        EraserIcon_Click(null, null);
                        break;
                    case DesktopFloatBarMode.EraserByStrokes:
                        if (IsInkCanvasHiddenByBackground()) BtnHideInkCanvas_Click(null, null);
                        EraserIconByStrokes_Click(null, null);
                        break;
                    case DesktopFloatBarMode.Select:
                        if (IsInkCanvasHiddenByBackground()) BtnHideInkCanvas_Click(null, null);
                        SymbolIconSelect_Click(null, null);
                        break;
                    case DesktopFloatBarMode.Pen:
                        RestorePenModeWithoutTogglingPalette();
                        break;
                    default: // Cursor
                        if (!IsInkCanvasHiddenByBackground()) CursorIcon_Click(null, null);
                        break;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("自动隐藏解除：恢复折叠前工具失败 | " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        private void SetFloatingBarHideModeBusy()
        {
            isFloatingBarChangingHideMode = true;
            _floatingBarHideModeChangeTick = Environment.TickCount;
        }

        private async void FoldFloatingBar_Click(object sender, RoutedEventArgs e)
        {
            if (sender == null)
            {
                foldFloatingBarByUser = false;
            }
            else
            {
                foldFloatingBarByUser = true;
            }
            unfoldFloatingBarByUser = false;

            if (isFloatingBarChangingHideMode) return;

            try
            {
                // 用 finally 保证锁一定复位，即便中间抛异常也不会卡死自动展开
                await Dispatcher.InvokeAsync(() =>
                {
                    HideSubPanelsImmediately();
                    SetFloatingBarHideModeBusy();
                    isFloatingBarFolded = true;
                    if (currentMode != 0) ImageBlackboard_Click(null, null);
                    if (StackPanelCanvasControls.Visibility == Visibility.Visible)
                    {
                        if (foldFloatingBarByUser && inkCanvas.Strokes.Count > 2)
                        {
                            ShowNotificationAsync("正在清空墨迹并收纳至侧边栏，可进入批注模式后通过【撤销】功能来恢复原先墨迹。");
                        }
                    }
                    CursorWithDelIcon_Click(null, null);
                });

                await SidePannelMarginAnimation(-16);

                await Task.Delay(500);

                await Dispatcher.InvokeAsync(() =>
                {
                    PPTNavigationBottomLeft.Visibility = Visibility.Collapsed;
                    PPTNavigationBottomRight.Visibility = Visibility.Collapsed;
                    PPTNavigationSidesLeft.Visibility = Visibility.Collapsed;
                    PPTNavigationSidesRight.Visibility = Visibility.Collapsed;
                    ViewboxFloatingBarMarginAnimation();
                    HideSubPanels("cursor");
                });

                await SidePannelMarginAnimation(-16);
            }
            finally
            {
                isFloatingBarChangingHideMode = false;
            }
        }

        private async void UnFoldFloatingBar_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (sender == null || BtnPPTSlideShowEnd.Visibility == Visibility.Visible)
            {
                unfoldFloatingBarByUser = false;
            }
            else
            {
                unfoldFloatingBarByUser = true;
            }
            foldFloatingBarByUser = false;

            if (isFloatingBarChangingHideMode) return;

            try
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    SetFloatingBarHideModeBusy();
                    isFloatingBarFolded = false;
                });

                await Task.Delay(500);

                await Dispatcher.InvokeAsync(() =>
                {
                    if (BtnPPTSlideShowEnd.Visibility == Visibility.Visible)
                    {
                        if (Settings.PowerPointSettings.IsShowBottomPPTNavigationPanel)
                        {
                            AnimationsHelper.ShowWithScaleFromBottom(PPTNavigationBottomLeft);
                            AnimationsHelper.ShowWithScaleFromBottom(PPTNavigationBottomRight);
                        }
                        if (Settings.PowerPointSettings.IsShowSidePPTNavigationPanel)
                        {
                            AnimationsHelper.ShowWithScaleFromLeft(PPTNavigationSidesLeft);
                            AnimationsHelper.ShowWithScaleFromRight(PPTNavigationSidesRight);
                        }
                    }
                    ViewboxFloatingBarMarginAnimation();
                });

                await SidePannelMarginAnimation(-40);
            }
            finally
            {
                isFloatingBarChangingHideMode = false;
            }
        }

        private async Task SidePannelMarginAnimation(int MarginFromEdge) // Possible value: -40, -16
        {
            await Dispatcher.InvokeAsync(() =>
            {
                if (MarginFromEdge == -16) LeftSidePanel.Visibility = Visibility.Visible;

                ThicknessAnimation LeftSidePanelmarginAnimation = new ThicknessAnimation
                {
                    Duration = TimeSpan.FromSeconds(0.3),
                    From = LeftSidePanel.Margin,
                    To = new Thickness(MarginFromEdge, 0, 0, -150)
                };
                ThicknessAnimation RightSidePanelmarginAnimation = new ThicknessAnimation
                {
                    Duration = TimeSpan.FromSeconds(0.3),
                    From = RightSidePanel.Margin,
                    To = new Thickness(0, 0, MarginFromEdge, -150)
                };

                LeftSidePanel.BeginAnimation(FrameworkElement.MarginProperty, LeftSidePanelmarginAnimation);
                RightSidePanel.BeginAnimation(FrameworkElement.MarginProperty, RightSidePanelmarginAnimation);
            });

            await Task.Delay(600);

            await Dispatcher.InvokeAsync(() =>
            {
                LeftSidePanel.Margin = new Thickness(MarginFromEdge, 0, 0, -150);
                RightSidePanel.Margin = new Thickness(0, 0, MarginFromEdge, -150);

                if (MarginFromEdge == -40) LeftSidePanel.Visibility = Visibility.Collapsed;
            });
        }
    }
}