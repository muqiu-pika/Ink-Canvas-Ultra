using Ink_Canvas.Helpers;
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Media;
using System.Threading.Tasks;
using Application = System.Windows.Application;
using System.Diagnostics;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        private void BoardChangeBackgroundColorBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_canvasBtnLongPressFired)
            {
                _canvasBtnLongPressFired = false;
                return;
            }

            if (!isLoaded || _isLoadingSettings) return;

            // 该按钮不再切换白板/黑板：白/黑已收敛为「画布」弹窗里的两个预设底色。
            // 轻点、右键、长按三条路径统一呼出弹窗，由用户在弹窗里选预设或自定义取色。
            ToggleCanvasSettingsPopup();
        }

        // 白板模式画笔按钮点击事件 - 独立处理，不影响浮动栏按钮
        private void BoardPenIcon_Click(object sender, RoutedEventArgs e)
        {
            bool needRestoreInk = !isLaserPointerEnabled
                && drawingShapeMode == 0
                && inkCanvas.EditingMode != InkCanvasEditingMode.Ink;
            if (BoardPen.Opacity == 1 || needRestoreInk)
            {
                // 切回画笔时自动关闭激光笔，避免“激光笔开启时切回笔迹书写”出现普通笔与激光笔叠加
                if (isLaserPointerEnabled) SetLaserPointerEnabled(false);
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;

                Main_Grid.Background = new SolidColorBrush(StringToColor("#01FFFFFF"));

                inkCanvas.IsHitTestVisible = true;
                inkCanvas.Visibility = Visibility.Visible;

                GridBackgroundCoverHolder.Visibility = Visibility.Visible;
                GridInkCanvasSelectionCover.Visibility = Visibility.Collapsed;

                StackPanelCanvasControls.Visibility = Visibility.Visible;

                CheckEnableTwoFingerGestureBtnVisibility(true);
                inkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                ColorSwitchCheck();
                HideSubPanels("pen", false, true);
            }
            else
            {
                // 已处于批注状态：再次点击“墨迹”时收起已展开的墨迹选项面板，
                // 否则面板一旦展开将无法在白板模式下收起
                if (BoardPenPalette.Visibility == Visibility.Visible)
                {
                    AnimationsHelper.HideWithSlideAndFade(BoardPenPalette);
                }
                else
                {
                    ShowPenPaletteAtSavedPosition(BoardPenPalette);
                }
            }
        }

        // 白板模式选择按钮点击事件 - 独立处理，不影响浮动栏按钮
        private void BoardSelectIcon_Click(object sender, RoutedEventArgs e)
        {
            BtnSelect_Click(null, null);
            HideSubPanels("select", false, true);
        }

        private void BoardEraserIcon_Click(object sender, RoutedEventArgs e)
        {
            if (BoardEraser.Opacity != 1)
            {
                AnimationsHelper.ShowWithSlideFromBottomAndFade(BoardDeleteIcon);
            }
            else
            {
                // 切橡皮时自动关闭激光笔，否则激光笔仍在 Preview 阶段拦截输入并画出激光轨迹
                if (isLaserPointerEnabled) SetLaserPointerEnabled(false);
                forceEraser = true;
                forcePointEraser = true;
                double k = 1;
                switch (Settings.Canvas.EraserSize)
                {
                    case 0:
                        k = 0.5;
                        break;
                    case 1:
                        k = 0.8;
                        break;
                    case 3:
                        k = 1.25;
                        break;
                    case 4:
                        k = 1.8;
                        break;
                }
                inkCanvas.EraserShape = new EllipseStylusShape(k * 90, k * 90);
                inkCanvas.EditingMode = InkCanvasEditingMode.EraseByPoint;
                drawingShapeMode = 0;

                InkCanvas_EditingModeChanged(inkCanvas, null);
                CancelSingleFingerDragMode();

                HideSubPanels("eraser", false, true);
            }
        }

        private void BoardEraserIconByStrokes_Click(object sender, RoutedEventArgs e)
        {
            if (BoardEraserByStrokes.Opacity != 1)
            {
                AnimationsHelper.ShowWithSlideFromBottomAndFade(BoardDeleteIcon);
            }
            else
            {
                // 切墨迹擦时自动关闭激光笔，避免仍残留激光轨迹
                if (isLaserPointerEnabled) SetLaserPointerEnabled(false);
                forceEraser = true;
                forcePointEraser = false;

                inkCanvas.EraserShape = new EllipseStylusShape(5, 5);
                inkCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
                drawingShapeMode = 0;

                InkCanvas_EditingModeChanged(inkCanvas, null);
                CancelSingleFingerDragMode();

                HideSubPanels("eraserByStrokes", false, true);
            }
        }

        private void BoardSymbolIconDelete_Click(object sender, RoutedEventArgs e)
        {
            BoardPenIcon_Click(null, null);
            SymbolIconDelete_MouseUp(sender, e);
        }

        private void BoardLaunchEasiCamera_Click(object sender, RoutedEventArgs e)
        {
            // 收起「更多设置」弹层；不改变当前模式（桌面/白板都保持原样）。
            // 注意：这里绝不能调用 ImageBlackboard_Click —— 那是模式切换，
            // 会把用户错误地带进白板模式，而本按钮的职责仅是唤起视频展台软件。
            HideSubPanelsImmediately();

            bool launched = SoftwareLauncher.LaunchEasiCamera("希沃视频展台");
            if (launched) return;

            Helpers.LogHelper.WriteLogToFile("未检测到希沃视频展台，弹出安装「视频展台」插件提示", Helpers.LogHelper.LogType.Event);

            // 未找到希沃视频展台：提示用户可改用/安装 ICU 的「视频展台」插件，
            // 并从弹窗直接跳转插件工坊。
            try
            {
                var result = MessageBoxHelper.Show(this,
                    "未检测到「希沃视频展台」。\n\n可以前往插件工坊安装 Ink Canvas Ultra 的「视频展台」插件，"
                    + "安装后即可在软件内使用摄像头展台功能。\n\n是否现在打开插件工坊？",
                    "视频展台", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (result == MessageBoxResult.Yes)
                {
                    OpenPluginWorkshopWindow();
                }
            }
            catch (Exception ex)
            {
                Helpers.LogHelper.WriteLogToFile($"视频展台提示失败: {ex.Message}", Helpers.LogHelper.LogType.Warning);
                ShowNotificationAsync("未检测到希沃视频展台，可在插件工坊安装「视频展台」插件");
            }
        }

        private void BoardLaunchDesmos_Click(object sender, RoutedEventArgs e)
        {
            // 收起「更多设置」弹层；不改变当前模式。
            // 该按钮只负责打开 Desmos 网站，不能调用 ImageBlackboard_Click 切到白板模式。
            HideSubPanelsImmediately();
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "https://www.desmos.com/calculator?lang=zh-CN",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Helpers.LogHelper.WriteLogToFile($"打开 Desmos 失败: {ex.Message}", Helpers.LogHelper.LogType.Warning);
                ShowNotificationAsync("打开 Desmos 失败，请检查默认浏览器设置");
            }
        }

    }
}