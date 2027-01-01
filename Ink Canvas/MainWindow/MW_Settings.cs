using Ink_Canvas.Helpers;
using Newtonsoft.Json;
using OSVersionExtension;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using File = System.IO.File;
using Directory = System.IO.Directory;
using Path = System.IO.Path;
using FileStream = System.IO.FileStream;
using StreamWriter = System.IO.StreamWriter;
using FileMode = System.IO.FileMode;
using FileAccess = System.IO.FileAccess;
using FileShare = System.IO.FileShare;

namespace Ink_Canvas
{
    public partial class MainWindow : Window
    {
        #region Behavior

        private void ToggleSwitchIsAutoUpdate_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Startup.IsAutoUpdate = ToggleSwitchIsAutoUpdate.IsOn;
            IsAutoUpdateWithSilenceBlock.Visibility = ToggleSwitchIsAutoUpdate.IsOn ? Visibility.Visible : Visibility.Collapsed;
            // 关闭"自动检查更新"时一并停止已排期的静默安装定时器，避免到点仍被自动下载安装
            if (!ToggleSwitchIsAutoUpdate.IsOn)
            {
                try { timerCheckAutoUpdateWithSilence.Stop(); } catch { }
                _silentInstallVersion = null;
            }
            SaveSettingsToFile();
            var wizard = System.Windows.Application.Current.Windows.OfType<InitialSetupWindow>().FirstOrDefault();
            wizard?.Dispatcher.Invoke(() =>
            {
                wizard.CheckBoxIsAutoUpdate.IsChecked = Settings.Startup.IsAutoUpdate;
                wizard.CheckBoxIsAutoUpdateWithSilence.Visibility = Settings.Startup.IsAutoUpdate ? Visibility.Visible : Visibility.Collapsed;
                if (!Settings.Startup.IsAutoUpdate)
                {
                    wizard.CheckBoxIsAutoUpdateWithSilence.IsChecked = false;
                    wizard.SilencePeriodPanel.Visibility = Visibility.Collapsed;
                }
                else
                {
                    wizard.SilencePeriodPanel.Visibility = Settings.Startup.IsAutoUpdateWithSilence ? Visibility.Visible : Visibility.Collapsed;
                }
            });
        }
        private void ToggleSwitchIsAutoUpdateWithSilence_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Startup.IsAutoUpdateWithSilence = ToggleSwitchIsAutoUpdateWithSilence.IsOn;
            AutoUpdateTimePeriodBlock.Visibility = Settings.Startup.IsAutoUpdateWithSilence ? Visibility.Visible : Visibility.Collapsed;
            // 关闭"静默更新"时停止已启动的静默安装定时器，尊重用户"不再静默更新"的明确意图
            if (!ToggleSwitchIsAutoUpdateWithSilence.IsOn)
            {
                try { timerCheckAutoUpdateWithSilence.Stop(); } catch { }
                _silentInstallVersion = null;
            }
            SaveSettingsToFile();
            var wizard = System.Windows.Application.Current.Windows.OfType<InitialSetupWindow>().FirstOrDefault();
            wizard?.Dispatcher.Invoke(() =>
            {
                if (wizard.CheckBoxIsAutoUpdate.IsChecked == true)
                {
                    wizard.SilencePeriodPanel.Visibility = Settings.Startup.IsAutoUpdateWithSilence ? Visibility.Visible : Visibility.Collapsed;
                }
                else
                {
                    wizard.SilencePeriodPanel.Visibility = System.Windows.Visibility.Collapsed;
                }
            });
        }

        private void ToggleSwitchIsAutoUpdateWithProxy_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Startup.IsAutoUpdateWithProxy = ToggleSwitchIsAutoUpdateWithProxy.IsOn;
            AutoUpdateWithProxy_Title.Visibility = Settings.Startup.IsAutoUpdateWithProxy ? Visibility.Visible : Visibility.Collapsed;
            SaveSettingsToFile();
        }

        private void AutoUpdateProxyTextBox_TextChanged(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Startup.AutoUpdateProxy = AutoUpdateProxyTextBox.Text;
            SaveSettingsToFile();
        }

        private void BtnResetAutoUpdateProxyToGHProxy_Click(object sender, RoutedEventArgs e)
        {
            AutoUpdateProxyTextBox.Text = "https://ghproxy.net/";
        }

        private async void BtnCheckAutoUpdateProxyReturnedData_Click(object sender, RoutedEventArgs e)
        {
            string ProxyReturnedData = await AutoUpdateHelper.GetRemoteVersion(Settings.Startup.AutoUpdateProxy + "https://raw.githubusercontent.com/muqiu-pika/Ink-Canvas-Ultra/master/AutomaticUpdateVersionControl.txt");
            ShowNotificationAsync(ProxyReturnedData);
        }

        /// <summary>设置窗口"立即检查更新"：忽略静默设置，手动对比版本号并执行更新。</summary>
        private async void BtnCheckUpdateNow_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Settings.Startup.LastUpdateCheckTime = DateTime.Now.ToString("yyyy/M/d");
                SaveSettingsToFile();
                UpdateManualCheckInfoText();

                // 防止重复点击
                try { if (BtnCheckUpdateNow != null) BtnCheckUpdateNow.IsEnabled = false; } catch { }
                ShowManualUpdateStatus("正在检查更新...", isIndeterminate: true);

                string latest = null;
                AutoUpdateHelper.UpdateCheckResult checkResult;
                if (Settings.Startup.IsAutoUpdateWithProxy) checkResult = await AutoUpdateHelper.CheckForUpdatesDetailed(Settings.Startup.AutoUpdateProxy);
                else checkResult = await AutoUpdateHelper.CheckForUpdatesDetailed();

                // 区分"网络异常"与"确实没有新版本"，避免断网时误报"您已安装最新版"
                if (checkResult.IsNetworkError)
                {
                    HideManualUpdateProgress();
                    ShowNotificationAsync("检查更新失败：无法连接服务器，请检查网络后重试。");
                    return;
                }
                latest = checkResult.LatestVersion;

                if (string.IsNullOrEmpty(latest))
                {
                    // 无更新：提示已是最新版本（与插件启用提示同一种通知），按钮改为"您已是最新版！"（本次设置窗口会话内有效）
                    string currentVersion = AutoUpdateHelper.GetDisplayVersion();
                    ShowNotificationAsync($"您已安装最新版 v{currentVersion}");
                    try { if (BtnCheckUpdateNow != null) BtnCheckUpdateNow.Content = "您已是最新版！"; } catch { }
                    HideManualUpdateProgress();
                    return;
                }

                // 有更新：忽略静默设置，弹窗询问（立即更新 / 稍后再说 / 忽略此版本）
                // 主动点"立即检查更新"是明确的用户动作，因此不受"已忽略版本"标记影响。
                var choice = PromptUpdateChoice(latest);
                if (choice == UpdatePromptChoice.Ignore)
                {
                    IgnoreUpdateVersion(latest, showNotification: false);
                    UpdateManualCheckInfoText();
                    HideManualUpdateProgress();
                    return;
                }
                if (choice != UpdatePromptChoice.Update)
                {
                    HideManualUpdateProgress();
                    return;
                }

                // 下载安装包并显示更新进度
                // 用户主动点更新 = 明确的重试意图：清掉该版本的"自动更新失败/安装尝试"标记与安装包缓存，
                // 确保这次是真正重新下载（而不是复用上次那份可能导致安装没生效的缓存）；
                // 同时清掉"已忽略版本"标记（用户既然选择更新，就不该再留着忽略状态）。
                AutoUpdateHelper.PrepareManualRetry(latest);
                ClearIgnoredUpdateVersion();
                ShowManualUpdateStatus("正在下载更新安装包...", isIndeterminate: true);
                bool downloadOk;
                if (Settings.Startup.IsAutoUpdateWithProxy)
                    downloadOk = await AutoUpdateHelper.DownloadSetupFileAndSaveStatus(latest, Settings.Startup.AutoUpdateProxy, pct => UpdateManualDownloadProgress(pct));
                else
                    downloadOk = await AutoUpdateHelper.DownloadSetupFileAndSaveStatus(latest, "", pct => UpdateManualDownloadProgress(pct));

                if (!downloadOk)
                {
                    HideManualUpdateProgress();
                    ShowNotificationAsync("更新安装包下载失败，请检查网络后重试。");
                    return;
                }

                // 下载完成：询问是否安装并重启以启用最新版（提示重启可能导致笔迹丢失）
                var restart = MessageBoxHelper.Show(
                    this,
                    "更新安装包已下载完成。是否立即安装并重启以启用最新版本？\n\n提示：重启可能会导致未保存的笔迹丢失。",
                    "Ink Canvas Ultra New Version Available",
                    MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (restart == MessageBoxResult.Yes)
                {
                    AutoUpdateHelper.InstallNewVersionApp(latest, false);
                }
                else
                {
                    HideManualUpdateProgress();
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"手动检查更新失败: {ex.Message}", LogHelper.LogType.Error);
                HideManualUpdateProgress();
                ShowNotificationAsync("检查更新失败，请检查网络后重试。");
            }
            finally
            {
                // 应用可能已被 InstallNewVersionApp 关闭，此处仅兜底恢复按钮
                try { if (BtnCheckUpdateNow != null) BtnCheckUpdateNow.IsEnabled = true; } catch { }
            }
        }

        /// <summary>刷新"立即检查更新"按钮旁的提示（上次检测时间 + 当前版本号）。</summary>
        private void UpdateManualCheckInfoText()
        {
            try
            {
                if (TextBlockUpdateCheckInfo == null) return;
                string lastCheck = string.IsNullOrEmpty(Settings.Startup.LastUpdateCheckTime) ? "从未检测" : Settings.Startup.LastUpdateCheckTime;
                // 已"忽略此版本"时把版本号显示出来，用户才知道为什么没被提醒、以及去哪里恢复提示
                string ignored = Settings.Startup?.IgnoredUpdateVersion;
                string ignoredHint = string.IsNullOrWhiteSpace(ignored) ? "" : $" · 已忽略版本：v{ignored}";
                TextBlockUpdateCheckInfo.Text = $"上次检测：{lastCheck} · 当前版本号：{AutoUpdateHelper.GetDisplayVersion()}{ignoredHint}";
            }
            catch { }
        }

        private void ShowManualUpdateStatus(string status, bool isIndeterminate)
        {
            try
            {
                if (ManualUpdateProgressBlock == null) return;
                ManualUpdateProgressBlock.Visibility = Visibility.Visible;
                if (TextBlockManualUpdateStatus != null) TextBlockManualUpdateStatus.Text = status;
                if (ProgressBarManualUpdate != null)
                {
                    ProgressBarManualUpdate.IsIndeterminate = isIndeterminate;
                    ProgressBarManualUpdate.Value = 0;
                }
            }
            catch { }
        }

        /// <summary>更新下载进度条（进度回调来自后台线程，需切回 UI 线程）。</summary>
        private void UpdateManualDownloadProgress(double pct)
        {
            Dispatcher.Invoke(() =>
            {
                try
                {
                    if (ManualUpdateProgressBlock == null) return;
                    ManualUpdateProgressBlock.Visibility = Visibility.Visible;
                    if (ProgressBarManualUpdate != null)
                    {
                        ProgressBarManualUpdate.IsIndeterminate = pct < 0;
                        if (pct >= 0) ProgressBarManualUpdate.Value = Math.Min(100, pct);
                    }
                    if (TextBlockManualUpdateStatus != null)
                        TextBlockManualUpdateStatus.Text = pct >= 0
                            ? $"正在下载更新安装包 {Math.Min(100, (int)pct)}%..."
                            : "正在下载更新安装包...";
                }
                catch { }
            });
        }

        private void HideManualUpdateProgress()
        {
            try
            {
                if (ManualUpdateProgressBlock == null) return;
                ManualUpdateProgressBlock.Visibility = Visibility.Collapsed;
            }
            catch { }
        }

        private void AutoUpdateWithSilenceStartTimeComboBox_SelectionChanged(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Startup.AutoUpdateWithSilenceStartTime = (string)AutoUpdateWithSilenceStartTimeComboBox.SelectedItem;
            SaveSettingsToFile();
        }

        private void AutoUpdateWithSilenceEndTimeComboBox_SelectionChanged(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Startup.AutoUpdateWithSilenceEndTime = (string)AutoUpdateWithSilenceEndTimeComboBox.SelectedItem;
            SaveSettingsToFile();
        }

        private void ToggleSwitchRunAtStartup_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ToggleSwitchRunAtStartup.IsOn)
            {
                StartAutomaticallyDel("InkCanvas");
                StartAutomaticallyDel("Ink Canvas Annotation");
                StartAutomaticallyCreate("Ink Canvas Ultra");
            }
            else
            {
                StartAutomaticallyDel("InkCanvas");
                StartAutomaticallyDel("Ink Canvas Annotation");
                StartAutomaticallyDel("Ink Canvas Ultra");
            }
            var wizard = System.Windows.Application.Current.Windows.OfType<InitialSetupWindow>().FirstOrDefault();
            wizard?.Dispatcher.Invoke(() =>
            {
                wizard.CheckBoxRunAtStartup.IsChecked = ToggleSwitchRunAtStartup.IsOn;
            });
        }

        private void ToggleSwitchFoldAtStartup_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Startup.IsFoldAtStartup = ToggleSwitchFoldAtStartup.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchSupportPowerPoint_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;

            Settings.PowerPointSettings.PowerPointSupport = ToggleSwitchSupportPowerPoint.IsOn;
            SaveSettingsToFile();

            if (Settings.PowerPointSettings.PowerPointSupport)
            {
                timerCheckPPT.Start();
            }
            else
            {
                timerCheckPPT.Stop();
                // 关闭 PPT 支持时同步断开 COM 连接并解除事件订阅：
                // 否则残留的旧连接（尤其是重装 WPS/Office 后失效的 RCW）会干扰重新开启后的重连
                try { ReleasePptComReferences(); } catch { }
            }
        }

        private void ToggleSwitchShowCanvasAtNewSlideShow_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;

            Settings.PowerPointSettings.IsShowCanvasAtNewSlideShow = ToggleSwitchShowCanvasAtNewSlideShow.IsOn;
            SaveSettingsToFile();
        }

        #endregion

        public void SetAutoUpdateEnabled(bool enabled)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ToggleSwitchIsAutoUpdate == null) { Settings.Startup.IsAutoUpdate = enabled; return; }
            ToggleSwitchIsAutoUpdate.IsOn = enabled;
            ToggleSwitchIsAutoUpdate_Toggled(ToggleSwitchIsAutoUpdate, new RoutedEventArgs());
        }

        public void SetAutoUpdateWithSilenceEnabled(bool enabled)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ToggleSwitchIsAutoUpdateWithSilence == null) { Settings.Startup.IsAutoUpdateWithSilence = enabled; return; }
            ToggleSwitchIsAutoUpdateWithSilence.IsOn = enabled;
            ToggleSwitchIsAutoUpdateWithSilence_Toggled(ToggleSwitchIsAutoUpdateWithSilence, new RoutedEventArgs());
        }

        public void SetRunAtStartupEnabled(bool enabled)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ToggleSwitchRunAtStartup == null)
            {
                if (enabled) StartAutomaticallyCreate("Ink Canvas Ultra");
                else StartAutomaticallyDel("Ink Canvas Ultra");
                return;
            }
            ToggleSwitchRunAtStartup.IsOn = enabled;
            ToggleSwitchRunAtStartup_Toggled(ToggleSwitchRunAtStartup, new RoutedEventArgs());
        }

        #region Startup

        private void ToggleSwitchEnableNibMode_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (sender == ToggleSwitchEnableNibMode)
            {
                BoardToggleSwitchEnableNibMode.IsOn = ToggleSwitchEnableNibMode.IsOn;
            }
            else
            {
                ToggleSwitchEnableNibMode.IsOn = BoardToggleSwitchEnableNibMode.IsOn;
            }
            Settings.Startup.IsEnableNibMode = ToggleSwitchEnableNibMode.IsOn;

            if (Settings.Startup.IsEnableNibMode)
            {
                BoundsWidth = Settings.Advanced.NibModeBoundsWidth;
            }
            else
            {
                BoundsWidth = Settings.Advanced.FingerModeBoundsWidth;
            }
            SaveSettingsToFile();
        }
        #endregion

        #region Appearance
        private void ToggleSwitchEnableDisPlayFloatBarText_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.IsEnableDisPlayFloatBarText = ToggleSwitchEnableDisPlayFloatBarText.IsOn;
            SaveSettingsToFile();
            LoadSettings();
        }

        private void ToggleSwitchEnableDisPlayNibModeToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.IsEnableDisPlayNibModeToggler = ToggleSwitchEnableDisPlayNibModeToggle.IsOn;
            SaveSettingsToFile();
            LoadSettings();
        }

        private void ToggleSwitchToolbarAlwaysExpanded_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.IsToolbarAlwaysExpanded = ToggleSwitchToolbarAlwaysExpanded.IsOn;
            SaveSettingsToFile();

            // 立即生效：开启时把批注按钮区常驻展开；关闭时若当前处于鼠标/非批注状态则按原逻辑收起
            try
            {
                if (Settings.Appearance.IsToolbarAlwaysExpanded)
                {
                    if (StackPanelCanvasControls != null)
                    {
                        StackPanelCanvasControls.Visibility = Visibility.Visible;
                    }
                }
                else if (Main_Grid != null && Main_Grid.Background == System.Windows.Media.Brushes.Transparent)
                {
                    if (StackPanelCanvasControls != null)
                    {
                        StackPanelCanvasControls.Visibility = Visibility.Collapsed;
                    }
                }
                ViewboxFloatingBarMarginAnimation();
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile("应用工具栏始终展开设置失败: " + ex.Message, LogHelper.LogType.Warning);
            }
        }

        private void ApplyScaling()
        {
            Settings.Appearance.FloatingBarScale = NormalizeFloatingBarScale(Settings.Appearance.FloatingBarScale);
            double floatingBarScaleFactor = Settings.Appearance.FloatingBarScale / 100.0;
            ViewboxFloatingBarScaleTransform.ScaleX = floatingBarScaleFactor;
            ViewboxFloatingBarScaleTransform.ScaleY = floatingBarScaleFactor;

            double blackboardScaleFactor = Settings.Appearance.BlackboardScale / 100.0;
            ViewboxBlackboardLeftSideScaleTransform.ScaleX = blackboardScaleFactor;
            ViewboxBlackboardLeftSideScaleTransform.ScaleY = blackboardScaleFactor;
            ViewboxBlackboardCenterSideScaleTransform.ScaleX = blackboardScaleFactor;
            ViewboxBlackboardCenterSideScaleTransform.ScaleY = blackboardScaleFactor;
            ViewboxBlackboardRightSideScaleTransform.ScaleX = blackboardScaleFactor;
            ViewboxBlackboardRightSideScaleTransform.ScaleY = blackboardScaleFactor;

            // 「墨迹选项」「图形」面板独立缩放（与整体缩放互不影响）
            ApplyIndependentPanelScales(floatingBarScaleFactor, blackboardScaleFactor);

            ViewboxFloatingBarMarginAnimation();
        }

        private void ApplyIndependentPanelScales(double floatingBarScaleFactor, double blackboardScaleFactor)
        {
            try
            {
                if (floatingBarScaleFactor <= 0 || blackboardScaleFactor <= 0) return;

                // null = 尚未独立调整过（旧配置升级），跟随整体缩放以保持原视觉
                double penPalettePercent = NormalizeFloatingBarScale(
                    Settings.Appearance.PenPaletteScale ?? Settings.Appearance.FloatingBarScale);
                double drawShapePercent = NormalizeFloatingBarScale(
                    Settings.Appearance.DrawShapeScale ?? Settings.Appearance.FloatingBarScale);
                double penPaletteFactor = penPalettePercent / 100.0;
                double drawShapeFactor = drawShapePercent / 100.0;

                var penPaletteScaleTransform = PenPaletteScaleTransform;
                if (penPaletteScaleTransform != null)
                {
                    penPaletteScaleTransform.ScaleX = penPaletteFactor / floatingBarScaleFactor;
                    penPaletteScaleTransform.ScaleY = penPaletteFactor / floatingBarScaleFactor;
                }

                var boardPenPaletteScaleTransform = BoardPenPaletteScaleTransform;
                if (boardPenPaletteScaleTransform != null)
                {
                    boardPenPaletteScaleTransform.ScaleX = penPaletteFactor / blackboardScaleFactor;
                    boardPenPaletteScaleTransform.ScaleY = penPaletteFactor / blackboardScaleFactor;
                }

                var borderDrawShapeScaleTransform = BorderDrawShapeScaleTransform;
                if (borderDrawShapeScaleTransform != null)
                {
                    borderDrawShapeScaleTransform.ScaleX = drawShapeFactor / floatingBarScaleFactor;
                    borderDrawShapeScaleTransform.ScaleY = drawShapeFactor / floatingBarScaleFactor;
                }

                var boardBorderDrawShapeScaleTransform = BoardBorderDrawShapeScaleTransform;
                if (boardBorderDrawShapeScaleTransform != null)
                {
                    boardBorderDrawShapeScaleTransform.ScaleX = drawShapeFactor / blackboardScaleFactor;
                    boardBorderDrawShapeScaleTransform.ScaleY = drawShapeFactor / blackboardScaleFactor;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"应用面板独立缩放失败: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        private void ApplyVideoPresenterSidebarPosition()
        {
            if (VideoPresenterSidebar != null)
            {
                string position = Settings.Appearance.VideoPresenterSidebarPosition ?? "Left";
                
                if (position == "Right")
                {
                    VideoPresenterSidebar.HorizontalAlignment = HorizontalAlignment.Right;
                }
                else
                {
                    VideoPresenterSidebar.HorizontalAlignment = HorizontalAlignment.Left;
                }
            }
        }

        private void SliderFloatingBarScale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.FloatingBarScale = e.NewValue;
            ApplyScaling(); // Apply the change visually
            SaveSettingsToFile();
        }

        private void SliderBlackboardScale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.BlackboardScale = e.NewValue;
            ApplyScaling(); // Apply the change visually
            SaveSettingsToFile();
        }

        private void SliderLaserPointerHold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.LaserPointerHoldSeconds = e.NewValue;
            SaveSettingsToFile();
        }

        private void SliderLaserPointerHighlight_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.LaserPointerHighlightWidth = e.NewValue;
            SaveSettingsToFile();
        }

        private void SliderLaserPointerCore_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.LaserPointerCoreWidth = e.NewValue;
            SaveSettingsToFile();
        }

        private void BtnSetFloatingBarScale_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && double.TryParse(btn.Tag.ToString(), out double scalePercent))
            {
                SliderFloatingBarScale.Value = scalePercent; // This will trigger ValueChanged
            }
        }

        private void SliderFloatingBarBottomMargin_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.FloatingBarBottomMargin = e.NewValue;
            ViewboxFloatingBarMarginAnimation();
            SaveSettingsToFile();
        }

        private void BtnSetFloatingBarMargin_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && double.TryParse(btn.Tag.ToString(), out double margin))
            {
                SliderFloatingBarBottomMargin.Value = margin;
            }
        }

        private void BtnSetBlackboardScale_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && double.TryParse(btn.Tag.ToString(), out double scalePercent))
            {
                SliderBlackboardScale.Value = scalePercent; // This will trigger ValueChanged
            }
        }

        private void SliderPenPaletteScale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.PenPaletteScale = e.NewValue;
            ApplyScaling(); // Apply the change visually
            SaveSettingsToFile();
        }

        private void BtnSetPenPaletteScale_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && double.TryParse(btn.Tag.ToString(), out double scalePercent))
            {
                SliderPenPaletteScale.Value = scalePercent; // This will trigger ValueChanged
            }
        }

        private void SliderDrawShapeScale_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Appearance.DrawShapeScale = e.NewValue;
            ApplyScaling(); // Apply the change visually
            SaveSettingsToFile();
        }

        private void BtnSetDrawShapeScale_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag != null && double.TryParse(btn.Tag.ToString(), out double scalePercent))
            {
                SliderDrawShapeScale.Value = scalePercent; // This will trigger ValueChanged
            }
        }

        private void ToggleSwitchShowButtonPPTNavigationBottom_OnToggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsShowPPTNavigationBottom = ToggleSwitchShowButtonPPTNavigationBottom.IsOn;
            PptNavigationBottomBtn.Visibility = Settings.PowerPointSettings.IsShowPPTNavigationBottom ? Visibility.Visible : Visibility.Collapsed;
            SaveSettingsToFile();
        }

        private void ToggleSwitchShowButtonPPTNavigationSides_OnToggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsShowPPTNavigationSides = ToggleSwitchShowButtonPPTNavigationSides.IsOn;
            PptNavigationSidesBtn.Visibility = Settings.PowerPointSettings.IsShowPPTNavigationSides ? Visibility.Visible : Visibility.Collapsed;
            SaveSettingsToFile();
        }

        private void ToggleSwitchShowPPTNavigationPanelBottom_OnToggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsShowBottomPPTNavigationPanel = ToggleSwitchShowPPTNavigationPanelBottom.IsOn;
            if (BtnPPTSlideShowEnd.Visibility == Visibility.Visible)
            {
                PPTNavigationBottomLeft.Visibility = Settings.PowerPointSettings.IsShowBottomPPTNavigationPanel ? Visibility.Visible : Visibility.Collapsed;
                PPTNavigationBottomRight.Visibility = Settings.PowerPointSettings.IsShowBottomPPTNavigationPanel ? Visibility.Visible : Visibility.Collapsed;
            }
            SaveSettingsToFile();
        }

        private void ToggleSwitchShowPPTNavigationPanelSide_OnToggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsShowSidePPTNavigationPanel = ToggleSwitchShowPPTNavigationPanelSide.IsOn;
            if (BtnPPTSlideShowEnd.Visibility == Visibility.Visible)
            {
                PPTNavigationSidesLeft.Visibility = Settings.PowerPointSettings.IsShowSidePPTNavigationPanel ? Visibility.Visible : Visibility.Collapsed;
                PPTNavigationSidesRight.Visibility = Settings.PowerPointSettings.IsShowSidePPTNavigationPanel ? Visibility.Visible : Visibility.Collapsed;
            }
            SaveSettingsToFile();
        }

        /// <summary>
        /// 「进入编辑模式」按钮：通过路由把拖拽编辑交给「PPT 控件自定义」插件处理；
        /// 未安装插件时给出提示（模式同 MW_ElementsControls.MediaUnified 的 video-insert 路由）。
        /// </summary>
        private void BtnPptNavEditMode_Click(object sender, RoutedEventArgs e)
        {
            var host = Plugins.PluginHost.Instance;
            if (host == null || !host.IsRouteAvailable("ppt-nav-edit-mode"))
            {
                ShowNotificationAsync("未安装「PPT 控件自定义」插件，无法编辑翻页控件位置。请在插件工坊安装。");
                return;
            }
            host.TriggerRoute("ppt-nav-edit-mode");
        }

        private void ToggleSwitchCompressPicturesUploaded_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.IsCompressPicturesUploaded = ToggleSwitchCompressPicturesUploaded.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchShowCursor_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.IsShowCursor = ToggleSwitchShowCursor.IsOn;
            InkCanvas_EditingModeChanged(inkCanvas, null);
            SaveSettingsToFile();
        }

        #endregion

        #region Canvas

        /// <summary>
        /// 压感开关（墨迹选项×2 + 设置窗口共用）。IsOn=true 表示启用压感，false=关闭压感数据读取。
        /// 三个实例状态互相同步，写入 DisablePressure 并立即同步到 DrawingAttributes。
        /// </summary>
        private void ToggleSwitchDisablePressure_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            bool enabled = true;
            if (sender == ToggleSwitchDisablePressureFloatBar)
            {
                enabled = ToggleSwitchDisablePressureFloatBar.IsOn;
                ToggleSwitchDisablePressureBoard.IsOn = enabled;
                ToggleSwitchDisablePressureSettings.IsOn = enabled;
            }
            else if (sender == ToggleSwitchDisablePressureBoard)
            {
                enabled = ToggleSwitchDisablePressureBoard.IsOn;
                ToggleSwitchDisablePressureFloatBar.IsOn = enabled;
                ToggleSwitchDisablePressureSettings.IsOn = enabled;
            }
            else
            {
                enabled = ToggleSwitchDisablePressureSettings.IsOn;
                ToggleSwitchDisablePressureFloatBar.IsOn = enabled;
                ToggleSwitchDisablePressureBoard.IsOn = enabled;
            }
            Settings.Canvas.DisablePressure = !enabled;
            ApplyPressureSettings();
            SaveSettingsToFile();
        }

        private void ComboBoxPenStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (sender == ComboBoxPenStyle)
            {
                Settings.Canvas.InkStyle = ComboBoxPenStyle.SelectedIndex;
                BoardComboBoxPenStyle.SelectedIndex = ComboBoxPenStyle.SelectedIndex;
            }
            else
            {
                Settings.Canvas.InkStyle = BoardComboBoxPenStyle.SelectedIndex;
                ComboBoxPenStyle.SelectedIndex = BoardComboBoxPenStyle.SelectedIndex;
            }
            // 「关闭笔锋」只关闭模拟笔锋，不关闭触控笔硬件压感；同步 IgnorePressure/FitToCurve。
            ApplyPressureSettings();
            SaveSettingsToFile();
        }

        private void ComboBoxEraserSize_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.EraserSize = ComboBoxEraserSize.SelectedIndex;
            SaveSettingsToFile();
        }

        private void ComboBoxHyperbolaAsymptoteOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.HyperbolaAsymptoteOption = (OptionalOperation)ComboBoxHyperbolaAsymptoteOption.SelectedIndex;
            SaveSettingsToFile();
        }

        private void ComboBoxVideoPresenterSidebarPosition_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ComboBoxVideoPresenterSidebarPosition.SelectedItem is ComboBoxItem item && item.Tag != null)
            {
                Settings.Appearance.VideoPresenterSidebarPosition = item.Tag.ToString();
                ApplyVideoPresenterSidebarPosition();
                SaveSettingsToFile();
            }
        }

        #endregion

        #region Automation

        private void StartOrStoptimerCheckAutoFold()
        {
            if (Settings.Automation.IsEnableAutoFold)
            {
                timerCheckAutoFold.Start();
            }
            else
            {
                timerCheckAutoFold.Stop();
            }
        }

        private void ToggleSwitchAutoFoldInEasiNote_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInEasiNote = ToggleSwitchAutoFoldInEasiNote.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInEasiNoteIgnoreDesktopAnno_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInEasiNoteIgnoreDesktopAnno = ToggleSwitchAutoFoldInEasiNoteIgnoreDesktopAnno.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchAutoFoldInEasiCamera_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInEasiCamera = ToggleSwitchAutoFoldInEasiCamera.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInEasiNote3C_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInEasiNote3C = ToggleSwitchAutoFoldInEasiNote3C.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInSeewoPincoTeacher_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInSeewoPincoTeacher = ToggleSwitchAutoFoldInSeewoPincoTeacher.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInHiteTouchPro_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInHiteTouchPro = ToggleSwitchAutoFoldInHiteTouchPro.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInHiteCamera_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInHiteCamera = ToggleSwitchAutoFoldInHiteCamera.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInWxBoardMain_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInWxBoardMain = ToggleSwitchAutoFoldInWxBoardMain.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInOldZyBoard_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInOldZyBoard = ToggleSwitchAutoFoldInOldZyBoard.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInMSWhiteboard_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInMSWhiteboard = ToggleSwitchAutoFoldInMSWhiteboard.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldInPPTSlideShow_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldInPPTSlideShow = ToggleSwitchAutoFoldInPPTSlideShow.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoFoldAfterPPTSlideShowQuit_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoFoldAfterPPTSlideShowQuit = ToggleSwitchAutoFoldAfterPPTSlideShowQuit.IsOn;
            SaveSettingsToFile();
            StartOrStoptimerCheckAutoFold();
        }

        private void ToggleSwitchAutoKillPptService_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoKillPptService = ToggleSwitchAutoKillPptService.IsOn;
            SaveSettingsToFile();

            if (Settings.Automation.IsAutoKillEasiNote || Settings.Automation.IsAutoKillPptService)
            {
                timerKillProcess.Start();
            }
            else
            {
                timerKillProcess.Stop();
            }
        }

        private void ToggleSwitchAutoKillEasiNote_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoKillEasiNote = ToggleSwitchAutoKillEasiNote.IsOn;
            SaveSettingsToFile();
            if (Settings.Automation.IsAutoKillEasiNote || Settings.Automation.IsAutoKillPptService)
            {
                timerKillProcess.Start();
            }
            else
            {
                timerKillProcess.Stop();
            }
        }

        private void ToggleSwitchInterceptSeewoFloatingWindow_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsInterceptSeewoFloatingWindow = ToggleSwitchInterceptSeewoFloatingWindow.IsOn;
            SaveSettingsToFile();
            ApplySeewoFloatingInterceptor();
        }

        private void ToggleSwitchSaveScreenshotsInDateFolders_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsSaveScreenshotsInDateFolders = ToggleSwitchSaveScreenshotsInDateFolders.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchAutoSaveStrokesAtScreenshot_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoSaveStrokesAtScreenshot = ToggleSwitchAutoSaveStrokesAtScreenshot.IsOn;
            ToggleSwitchAutoSaveStrokesAtClear.Header = ToggleSwitchAutoSaveStrokesAtScreenshot.IsOn ? "清屏时自动截图并保存墨迹" : "清屏时自动截图";
            SaveSettingsToFile();
        }

        private void ToggleSwitchCopyScreenshotToClipboard_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsCopyScreenshotToClipboard = ToggleSwitchCopyScreenshotToClipboard.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchAutoSaveStrokesAtClear_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.IsAutoSaveStrokesAtClear = ToggleSwitchAutoSaveStrokesAtClear.IsOn;
            SaveSettingsToFile();
        }

        /// <summary>
        /// 「退出书写模式时自动清空」。这个设置一直被 MW_FloatBarIcons 读取（决定退出批注时是否清屏），
        /// 但此前没有任何 UI 也没有写入点，用户永远只能拿到默认值 false。
        /// </summary>
        private void ToggleSwitchAutoClearWhenExitingWritingMode_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ToggleSwitchAutoClearWhenExitingWritingMode == null) return;
            Settings.Automation.IsAutoClearWhenExitingWritingMode = ToggleSwitchAutoClearWhenExitingWritingMode.IsOn;
            SaveSettingsToFile();
        }

        /// <summary>
        /// 「PPT 中选择时不自动清空墨迹」。MW_FloatBarIcons 的退出批注路径会读它，
        /// 此前没有 UI 也没有写入点，用户只能拿到默认 true。
        /// </summary>
        private void ToggleSwitchNoClearStrokeOnSelectInPowerPoint_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ToggleSwitchNoClearStrokeOnSelectInPowerPoint == null) return;
            Settings.PowerPointSettings.IsNoClearStrokeOnSelectWhenInPowerPoint = ToggleSwitchNoClearStrokeOnSelectInPowerPoint.IsOn;
            SaveSettingsToFile();
        }

        /// <summary>
        /// 「PPT 中选择时仍显示墨迹」。决定放映时切到选择工具后墨迹是否隐藏，
        /// 此前没有 UI 也没有写入点，用户只能拿到默认 false。
        /// </summary>
        private void ToggleSwitchShowStrokeOnSelectInPowerPoint_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ToggleSwitchShowStrokeOnSelectInPowerPoint == null) return;
            Settings.PowerPointSettings.IsShowStrokeOnSelectInPowerPoint = ToggleSwitchShowStrokeOnSelectInPowerPoint.IsOn;
            SaveSettingsToFile();
        }

        /// <summary>四边形识别角度容差：决定一条线被判定为“横/竖”的允许倾角。此前只能吃默认值 15°。</summary>
        private void RectangleAngleThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (RectangleAngleThresholdSlider == null) return;
            double v = Math.Max(3, Math.Min(45, RectangleAngleThresholdSlider.Value));
            Settings.InkToShape.RectangleAngleThreshold = v;
            SaveSettingsToFile();
        }

        /// <summary>四边形端点吸附距离：四条边端点相距在此值内才认为可拼成矩形。此前只能吃默认值 30px。</summary>
        private void RectangleEndpointThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (RectangleEndpointThresholdSlider == null) return;
            double v = Math.Max(5, Math.Min(100, RectangleEndpointThresholdSlider.Value));
            Settings.InkToShape.RectangleEndpointThreshold = v;
            SaveSettingsToFile();
        }

        private void ToggleSwitchHideStrokeWhenSelecting_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.HideStrokeWhenSelecting = ToggleSwitchHideStrokeWhenSelecting.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchAutoSaveStrokesInPowerPoint_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsAutoSaveStrokesInPowerPoint = ToggleSwitchAutoSaveStrokesInPowerPoint.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchNotifyPreviousPage_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsNotifyPreviousPage = ToggleSwitchNotifyPreviousPage.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchNotifyHiddenPage_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsNotifyHiddenPage = ToggleSwitchNotifyHiddenPage.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchNotifyAutoPlayPresentation_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsNotifyAutoPlayPresentation = ToggleSwitchNotifyAutoPlayPresentation.IsOn;
            SaveSettingsToFile();
        }

        private void SideControlMinimumAutomationSlider_ValueChanged(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.MinimumAutomationStrokeNumber = (int)SideControlMinimumAutomationSlider.Value;
            SaveSettingsToFile();
        }

        private void AutoSavedStrokesLocationTextBox_TextChanged(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.AutoSavedStrokesLocation = AutoSavedStrokesLocation.Text;
            SaveSettingsToFile();
        }

        private void PhotoClarityDpiSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            int dpi = (int)Math.Round(e.NewValue);
            Settings.Automation.PhotoClarityDpi = dpi;
            SaveSettingsToFile();
        }

        private void AutoSavedStrokesLocationButton_Click(object sender, RoutedEventArgs e)
        {
            System.Windows.Forms.FolderBrowserDialog folderBrowser = new System.Windows.Forms.FolderBrowserDialog();
            // 指定宿主窗口：该按钮由设置窗口触发，用设置窗口（没有则退化为当前窗口）作 owner，
            // 使文件夹对话框成为其 owned window，避免被置顶的画板/弹出窗口挡住
            var settingsHost = System.Windows.Application.Current.Windows.OfType<MW_Settings>().FirstOrDefault();
            var dialogOwner = Helpers.PopupWindowLayerHelper.AsWin32Owner((System.Windows.Window)settingsHost ?? this);
            if (dialogOwner != null)
            {
                folderBrowser.ShowDialog(dialogOwner);
            }
            else
            {
                folderBrowser.ShowDialog();
            }
            if (folderBrowser.SelectedPath.Length > 0) AutoSavedStrokesLocation.Text = folderBrowser.SelectedPath;
        }

        private void SetAutoSavedStrokesLocationToDiskDButton_Click(object sender, RoutedEventArgs e)
        {
            if (AutoSavedStrokesLocation != null)
                AutoSavedStrokesLocation.Text = @"D:\Ink Canvas";
            Settings.Automation.AutoSavedStrokesLocation = @"D:\Ink Canvas";
        }

        private void SetAutoSavedStrokesLocationToDocumentFolderButton_Click(object sender, RoutedEventArgs e)
        {
            var path = App.DefaultAutoSavedStrokesLocation;
            if (AutoSavedStrokesLocation != null)
                AutoSavedStrokesLocation.Text = path;
            Settings.Automation.AutoSavedStrokesLocation = path;
        }

        private void ToggleSwitchAutoDelSavedFiles_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Automation.AutoDelSavedFiles = ToggleSwitchAutoDelSavedFiles.IsOn;
            SaveSettingsToFile();
        }

        private void ComboBoxAutoDelSavedFilesDaysThreshold_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (ComboBoxAutoDelSavedFilesDaysThreshold.SelectedItem is ComboBoxItem item
                && item.Content != null
                && int.TryParse(item.Content.ToString(), out int days))
            {
                Settings.Automation.AutoDelSavedFilesDaysThreshold = days;
                SaveSettingsToFile();
            }
        }

        private void ToggleSwitchAutoSaveScreenShotInPowerPoint_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsAutoSaveScreenShotInPowerPoint = ToggleSwitchAutoSaveScreenShotInPowerPoint.IsOn;
            SaveSettingsToFile();
        }

        #endregion

        #region Gesture

        private void ComboBoxMatrixTransformCenterPoint_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Gesture.MatrixTransformCenterPoint = (MatrixTransformCenterPointOptions)ComboBoxMatrixTransformCenterPoint.SelectedIndex;
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableFingerGestureSlideShowControl_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsEnableFingerGestureSlideShowControl = ToggleSwitchEnableFingerGestureSlideShowControl.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchAutoSwitchTwoFingerGesture_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Gesture.AutoSwitchTwoFingerGesture = ToggleSwitchAutoSwitchTwoFingerGesture.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableTwoFingerZoom_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (sender == ToggleSwitchEnableTwoFingerZoom)
            {
                BoardToggleSwitchEnableTwoFingerZoom.IsOn = ToggleSwitchEnableTwoFingerZoom.IsOn;
            }
            else
            {
                ToggleSwitchEnableTwoFingerZoom.IsOn = BoardToggleSwitchEnableTwoFingerZoom.IsOn;
            }
            Settings.Gesture.IsEnableTwoFingerZoom = ToggleSwitchEnableTwoFingerZoom.IsOn;
            CheckEnableTwoFingerGestureBtnColorPrompt();
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableMultiTouchMode_Toggled(object sender, RoutedEventArgs e)
        {
            //if (!isLoaded || _isLoadingSettings) return;
            if (sender == ToggleSwitchEnableMultiTouchMode)
            {
                BoardToggleSwitchEnableMultiTouchMode.IsOn = ToggleSwitchEnableMultiTouchMode.IsOn;
            }
            else
            {
                ToggleSwitchEnableMultiTouchMode.IsOn = BoardToggleSwitchEnableMultiTouchMode.IsOn;
            }
            if (ToggleSwitchEnableMultiTouchMode.IsOn)
            {
                if (!isInMultiTouchMode) BorderMultiTouchMode_MouseUp(null, null);
            }
            else
            {
                if (isInMultiTouchMode) BorderMultiTouchMode_MouseUp(null, null);
            }
            Settings.Gesture.IsEnableMultiTouchMode = ToggleSwitchEnableMultiTouchMode.IsOn;
            CheckEnableTwoFingerGestureBtnColorPrompt();
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableTwoFingerTranslate_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (sender == ToggleSwitchEnableTwoFingerTranslate)
            {
                BoardToggleSwitchEnableTwoFingerTranslate.IsOn = ToggleSwitchEnableTwoFingerTranslate.IsOn;
            }
            else
            {
                ToggleSwitchEnableTwoFingerTranslate.IsOn = BoardToggleSwitchEnableTwoFingerTranslate.IsOn;
            }
            Settings.Gesture.IsEnableTwoFingerTranslate = ToggleSwitchEnableTwoFingerTranslate.IsOn;
            CheckEnableTwoFingerGestureBtnColorPrompt();
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableTwoFingerRotation_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;

            if (sender == ToggleSwitchEnableTwoFingerRotation)
            {
                BoardToggleSwitchEnableTwoFingerRotation.IsOn = ToggleSwitchEnableTwoFingerRotation.IsOn;
            }
            else
            {
                ToggleSwitchEnableTwoFingerRotation.IsOn = BoardToggleSwitchEnableTwoFingerRotation.IsOn;
            }
            Settings.Gesture.IsEnableTwoFingerRotation = ToggleSwitchEnableTwoFingerRotation.IsOn;
            Settings.Gesture.IsEnableTwoFingerRotationOnSelection = ToggleSwitchEnableTwoFingerRotationOnSelection.IsOn;
            CheckEnableTwoFingerGestureBtnColorPrompt();
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableTwoFingerGestureInPresentationMode_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.PowerPointSettings.IsEnableTwoFingerGestureInPresentationMode = ToggleSwitchEnableTwoFingerGestureInPresentationMode.IsOn;
            SaveSettingsToFile();
        }

        #endregion

        #region Reset

        public static void SetSettingsToRecommendation()
        {
            Settings = new Settings();
        }

        private void BtnResetToSuggestion_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                isLoaded = false;
                SetSettingsToRecommendation();
                SaveSettingsToFile();
                LoadSettings();
                isLoaded = true;
                if (ToggleSwitchRunAtStartup != null)
                    ToggleSwitchRunAtStartup.IsOn = true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"MW_Settings | Error reading touch multiplier range: {ex.Message}", LogHelper.LogType.Error);
            }
            ShowNotificationAsync("设置已重置为默认推荐设置~");
        }

        private void BtnOpenInitialSetup_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                // 不指定 Owner：由 PopupWindowLayerHelper 统一绑到主窗口；
                // 也不设 Topmost —— 置顶状态跟随主窗口，避免始终压住外部窗口
                var wizard = new InitialSetupWindow();
                Helpers.WindowMemoryHelper.ReleaseOnClose(wizard);
                wizard.Show();
                Helpers.PopupWindowLayerHelper.BringToFront(wizard);
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"MW_Settings | Error opening initial setup: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        private async void SpecialVersionResetToSuggestion_Click()
        {
            await Task.Delay(1000);
            try
            {
                isLoaded = false;
                SetSettingsToRecommendation();
                SaveSettingsToFile();
                LoadSettings();
                isLoaded = true;
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"MW_Settings | Error resetting settings: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        #endregion

        #region Ink To Shape

        // 主开关状态写入的防重入标记，避免三处开关互相触发 Toggled 造成死循环
        private bool _syncingInkToShapeToggles = false;

        private void ToggleSwitchEnableInkToShape_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            if (_syncingInkToShapeToggles) return;

            // 以触发事件的开关状态为准（设置窗口 / 浮动栏 / 白板任一开关都能触发）
            bool isOn = false;
            try
            {
                if (sender is iNKORE.UI.WPF.Modern.Controls.ToggleSwitch ts)
                    isOn = ts.IsOn;
            }
            catch { }

            Settings.InkToShape.IsInkToShapeEnabled = isOn;
            SaveSettingsToFile();

            // 联动：设置窗口 / 浮动栏 / 白板三处开关保持同一状态
            _syncingInkToShapeToggles = true;
            try
            {
                if (ToggleSwitchEnableInkToShape != null)
                    ToggleSwitchEnableInkToShape.IsOn = isOn;
                if (ToggleSwitchEnableInkToShapeFloatBar != null)
                    ToggleSwitchEnableInkToShapeFloatBar.IsOn = isOn;
                if (ToggleSwitchEnableInkToShapeBoard != null)
                    ToggleSwitchEnableInkToShapeBoard.IsOn = isOn;
            }
            catch { }
            finally
            {
                _syncingInkToShapeToggles = false;
            }
            // 主开关关闭时隐藏子开关并置为关闭；重新启用时恢复显示并还原之前状态
            UpdateInkRecognitionSubOptionsVisibility(isOn);
        }

        // 子开关状态备份（关闭主开关前记住，重新启用时还原）
        private bool _inkSubOptionsBackedUp = false;
        private bool _backupTriangle = false;
        private bool _backupRectangle = false;
        private bool _backupCircle = false;
        private bool _backupHexagon = false;
        private bool _backupParabola = false;
        private bool _backupAutoStraighten = false;
        private bool _backupLineEndpointSnapping = false;
        private bool _backupStopTiming = false;

        private void UpdateInkRecognitionSubOptionsVisibility(bool enabled)
        {
            try
            {
                if (InkRecognitionSubOptions == null) return;

                if (enabled)
                {
                    // 重新启用：显示子开关并还原之前备份的状态
                    if (_inkSubOptionsBackedUp)
                    {
                        if (ToggleSwitchEnableTriangleRecognition != null)
                            ToggleSwitchEnableTriangleRecognition.IsOn = _backupTriangle;
                        if (ToggleSwitchEnableRectangleRecognition != null)
                            ToggleSwitchEnableRectangleRecognition.IsOn = _backupRectangle;
                        if (ToggleSwitchEnableCircleRecognition != null)
                            ToggleSwitchEnableCircleRecognition.IsOn = _backupCircle;
                        if (ToggleSwitchEnableHexagonRecognition != null)
                            ToggleSwitchEnableHexagonRecognition.IsOn = _backupHexagon;
                        if (ToggleSwitchEnableParabolaRecognition != null)
                            ToggleSwitchEnableParabolaRecognition.IsOn = _backupParabola;
                        if (ToggleSwitchAutoStraightenLine != null)
                            ToggleSwitchAutoStraightenLine.IsOn = _backupAutoStraighten;
                        if (ToggleSwitchLineEndpointSnapping != null)
                            ToggleSwitchLineEndpointSnapping.IsOn = _backupLineEndpointSnapping;
                        if (ToggleSwitchStopTimingStraighten != null)
                            ToggleSwitchStopTimingStraighten.IsOn = _backupStopTiming;
                        _inkSubOptionsBackedUp = false;
                    }
                    InkRecognitionSubOptions.Visibility = Visibility.Visible;
                }
                else
                {
                    if (!_inkSubOptionsBackedUp)
                    {
                        _backupTriangle = ToggleSwitchEnableTriangleRecognition?.IsOn ?? false;
                        _backupRectangle = ToggleSwitchEnableRectangleRecognition?.IsOn ?? false;
                        _backupCircle = ToggleSwitchEnableCircleRecognition?.IsOn ?? false;
                        _backupHexagon = ToggleSwitchEnableHexagonRecognition?.IsOn ?? false;
                        _backupParabola = ToggleSwitchEnableParabolaRecognition?.IsOn ?? false;
                        _backupAutoStraighten = ToggleSwitchAutoStraightenLine?.IsOn ?? false;
                        _backupLineEndpointSnapping = ToggleSwitchLineEndpointSnapping?.IsOn ?? false;
                        _backupStopTiming = ToggleSwitchStopTimingStraighten?.IsOn ?? false;
                        _inkSubOptionsBackedUp = true;
                    }
                    if (ToggleSwitchEnableTriangleRecognition != null)
                        ToggleSwitchEnableTriangleRecognition.IsOn = false;
                    if (ToggleSwitchEnableRectangleRecognition != null)
                        ToggleSwitchEnableRectangleRecognition.IsOn = false;
                    if (ToggleSwitchEnableCircleRecognition != null)
                        ToggleSwitchEnableCircleRecognition.IsOn = false;
                    if (ToggleSwitchEnableHexagonRecognition != null)
                        ToggleSwitchEnableHexagonRecognition.IsOn = false;
                    if (ToggleSwitchEnableParabolaRecognition != null)
                        ToggleSwitchEnableParabolaRecognition.IsOn = false;
                    if (ToggleSwitchAutoStraightenLine != null)
                        ToggleSwitchAutoStraightenLine.IsOn = false;
                    if (ToggleSwitchLineEndpointSnapping != null)
                        ToggleSwitchLineEndpointSnapping.IsOn = false;
                    if (ToggleSwitchStopTimingStraighten != null)
                        ToggleSwitchStopTimingStraighten.IsOn = false;
                    InkRecognitionSubOptions.Visibility = Visibility.Collapsed;
                }
            }
            catch { }
        }

        #endregion

        #region Advanced

        private void ToggleSwitchIsSpecialScreen_OnToggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.IsSpecialScreen = ToggleSwitchIsSpecialScreen.IsOn;
            TouchMultiplierSlider.Visibility = ToggleSwitchIsSpecialScreen.IsOn ? Visibility.Visible : Visibility.Collapsed;
            SaveSettingsToFile();
        }

        private void TouchMultiplierSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.TouchMultiplier = e.NewValue;
            SaveSettingsToFile();
        }

        // 特殊屏幕自动检测口径：与 InitialSetupWindow 的特殊屏幕校准保持一致。
        // 面积擦橡皮目标直径 45px；倍数为 0 会在特殊屏下关闭手势橡皮，故下限 0.05。
        private const double TouchMultiplierEraserDiameterTarget = 45.0;
        private const double TouchMultiplierWidthFactor = 1.1;
        private const double TouchMultiplierMinSafeValue = 0.05;

        private void BorderCalculateMultiplier_TouchDown(object sender, TouchEventArgs e)
        {
            var args = e.GetTouchPoint(null).Bounds;
            double value;
            if (!Settings.Advanced.IsQuadIR) value = args.Width;
            else value = Math.Sqrt(args.Width * args.Height); //四边红外

            // 非法/无效触点宽度：不给出推荐值，避免 Infinity/NaN 一路传播到设置
            if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
            {
                TextBlockShowCalculatedMultiplier.Text = "触点宽度无效，请重试";
                return;
            }

            // 橡皮直径目标 45px：运行时橡皮 = 实测宽 × EraserSize(1.0) × 倍数，
            // 故倍数应为 45 / (实测宽 × 1.1)。旧值 5 会把直径算小约 9 倍，橡皮几乎擦不动。
            double recommended = TouchMultiplierEraserDiameterTarget / (value * TouchMultiplierWidthFactor);
            TextBlockShowCalculatedMultiplier.Text = recommended.ToString("F2");

            // 范围夹紧：下限不得低于安全值 0.05（Slider 的 Minimum=0，直接用会把倍数夹到 0 从而禁用手势橡皮）
            double touchMultiplierMin = TouchMultiplierMinSafeValue;
            double touchMultiplierMax = 5.0;
            try
            {
                // 若控件已加载，优先以控件的范围为准，但仍保留安全下限
                if (TouchMultiplierSlider != null)
                {
                    touchMultiplierMin = Math.Max(TouchMultiplierMinSafeValue, TouchMultiplierSlider.Minimum);
                    touchMultiplierMax = TouchMultiplierSlider.Maximum;
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"MW_Settings | Error resetting settings: {ex.Message}", LogHelper.LogType.Error);
            }
            double recommendedClamped = Math.Max(touchMultiplierMin, Math.Min(touchMultiplierMax, recommended));

            try
            {
                var promptText = $"检测到推荐触摸倍数为 {recommended:F2}。\n\n是否启用特殊屏幕并自动调整相关参数？\n将执行：\n- TouchMultiplier = 推荐值\n- IsSpecialScreen = 启用\n- ThresholdValue = 2.5\n- EraserSize 因子 = 1.0\n- BoundsWidth 保持当前模式值";
                var result = MessageBoxHelper.Show(promptText, "应用推荐设置", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (result == MessageBoxResult.Yes)
                {
                    Settings.Advanced.IsSpecialScreen = true;
                    Settings.Advanced.TouchMultiplier = recommendedClamped;
                    Settings.Advanced.NibModeBoundsWidthThresholdValue = 2.5;
                    Settings.Advanced.FingerModeBoundsWidthThresholdValue = 2.5;
                    // 与校准窗口一致：EraserSize 归一为 1.0，避免与倍数叠加把橡皮缩得过小
                    Settings.Advanced.NibModeBoundsWidthEraserSize = 1.0;
                    Settings.Advanced.FingerModeBoundsWidthEraserSize = 1.0;

                    // 更新界面控件（若存在，避免异常）
                    try
                    {
                        if (TouchMultiplierSlider != null)
                        {
                            var v = Settings.Advanced.TouchMultiplier;
                            TouchMultiplierSlider.Value = Math.Max(TouchMultiplierSlider.Minimum, Math.Min(TouchMultiplierSlider.Maximum, v));
                        }
                        NibModeBoundsWidthThresholdValueSlider.Value = Settings.Advanced.NibModeBoundsWidthThresholdValue;
                        FingerModeBoundsWidthThresholdValueSlider.Value = Settings.Advanced.FingerModeBoundsWidthThresholdValue;
                        NibModeBoundsWidthEraserSizeSlider.Value = Settings.Advanced.NibModeBoundsWidthEraserSize;
                        FingerModeBoundsWidthEraserSizeSlider.Value = Settings.Advanced.FingerModeBoundsWidthEraserSize;
                    }
                    catch (Exception ex)
                    {
                        LogHelper.WriteLogToFile($"MW_Settings | Error applying touch multiplier settings: {ex.Message}", LogHelper.LogType.Error);
                    }

                    SaveSettingsToFile();
                    MessageBoxHelper.Show("已应用推荐设置并调整相关参数。", "完成", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                LogHelper.WriteLogToFile($"MW_Settings | Error calculating touch multiplier: {ex.Message}", LogHelper.LogType.Error);
            }
        }

        private void NibModeBoundsWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.NibModeBoundsWidth = (int)e.NewValue;
            BoundsWidth = Settings.Startup.IsEnableNibMode ? Settings.Advanced.NibModeBoundsWidth : Settings.Advanced.FingerModeBoundsWidth;
            SaveSettingsToFile();
        }

        private void FingerModeBoundsWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.FingerModeBoundsWidth = (int)e.NewValue;
            BoundsWidth = Settings.Startup.IsEnableNibMode ? Settings.Advanced.NibModeBoundsWidth : Settings.Advanced.FingerModeBoundsWidth;
            SaveSettingsToFile();
        }

        private void NibModeBoundsWidthThresholdValueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.NibModeBoundsWidthThresholdValue = (double)e.NewValue;
            SaveSettingsToFile();
        }

        private void FingerModeBoundsWidthThresholdValueSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.FingerModeBoundsWidthThresholdValue = (double)e.NewValue;
            SaveSettingsToFile();
        }

        private void NibModeBoundsWidthEraserSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.NibModeBoundsWidthEraserSize = (double)e.NewValue;
            SaveSettingsToFile();
        }

        private void FingerModeBoundsWidthEraserSizeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.FingerModeBoundsWidthEraserSize = (double)e.NewValue;
            SaveSettingsToFile();
        }

        private void ToggleSwitchIsQuadIR_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.IsQuadIR = ToggleSwitchIsQuadIR.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchIsLogEnabled_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.IsLogEnabled = ToggleSwitchIsLogEnabled.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchIsSecondConfimeWhenShutdownApp_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.IsSecondConfimeWhenShutdownApp = ToggleSwitchIsSecondConfimeWhenShutdownApp.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchIsEnableEdgeGestureUtil_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.IsEnableEdgeGestureUtil = ToggleSwitchIsEnableEdgeGestureUtil.IsOn;
            if (OSVersion.GetOperatingSystem() >= OSVersionExtension.OperatingSystem.Windows10) EdgeGestureUtil.DisableEdgeGestures(new WindowInteropHelper(this).Handle, ToggleSwitchIsEnableEdgeGestureUtil.IsOn);
            SaveSettingsToFile();
        }

        private void ToggleSwitchIsEnableSilentRestartOnCrash_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.IsEnableSilentRestartOnCrash = ToggleSwitchIsEnableSilentRestartOnCrash.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchIsEnableDpiDisplayFix_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Advanced.IsEnableDpiDisplayFix = ToggleSwitchIsEnableDpiDisplayFix.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchAutoStraightenLine_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.AutoStraightenLine = ToggleSwitchAutoStraightenLine.IsOn;
            SaveSettingsToFile();
        }

        private void AutoStraightenLineThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.AutoStraightenLineThreshold = (int)e.NewValue;
            SaveSettingsToFile();
        }

        private void ToggleSwitchLineEndpointSnapping_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.LineEndpointSnapping = ToggleSwitchLineEndpointSnapping.IsOn;
            SaveSettingsToFile();
        }

        private void LineEndpointSnappingThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.LineEndpointSnappingThreshold = (int)e.NewValue;
            SaveSettingsToFile();
        }

        private void LineStraightenSensitivitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.InkToShape.LineStraightenSensitivity = e.NewValue;
            SaveSettingsToFile();
        }

        private void ToggleSwitchStopTimingStraighten_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.StopTimingStraighten = ToggleSwitchStopTimingStraighten.IsOn;
            SaveSettingsToFile();
        }

        private void StopTimingThresholdMsSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.StopTimingThresholdMs = (int)e.NewValue;
            SaveSettingsToFile();
        }

        private void StopTimingErrorSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.Canvas.StopTimingError = e.NewValue;
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableTriangleRecognition_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.InkToShape.IsInkToShapeTriangle = ToggleSwitchEnableTriangleRecognition.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableRectangleRecognition_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.InkToShape.IsInkToShapeRectangle = ToggleSwitchEnableRectangleRecognition.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableCircleRecognition_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.InkToShape.IsInkToShapeCircle = ToggleSwitchEnableCircleRecognition.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableHexagonRecognition_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.InkToShape.IsInkToShapeHexagon = ToggleSwitchEnableHexagonRecognition.IsOn;
            SaveSettingsToFile();
        }

        private void ToggleSwitchEnableParabolaRecognition_Toggled(object sender, RoutedEventArgs e)
        {
            if (!isLoaded || _isLoadingSettings) return;
            Settings.InkToShape.IsInkToShapeParabola = ToggleSwitchEnableParabolaRecognition.IsOn;
            SaveSettingsToFile();
        }

        #endregion

        // ==== 设置保存防抖 ====
        // 设置页每个开关都会调 SaveSettingsToFile()（全仓 145 处），原先每次都做全量 JSON
        // 序列化 + 同步写盘：连续切换 N 个开关 = N 次全量写。现在 500ms 窗口内的多次调用
        // 合并为一次（常见的合并写/防抖模式）。
        // 关键路径（窗口关闭、崩溃静默重启）用 SaveSettingsToFileNow() 强制即时写盘。
        private const int SettingsSaveDebounceMs = 500;
        private static readonly object _settingsSaveTimerLock = new object();
        private static System.Timers.Timer _settingsSaveTimer;
        // 设置写锁：SaveSettingsToFileNow 可从多个线程到达（UI 线程的防抖回调/窗口关闭/手动重启、
        // 静默更新的后台 Timer 线程、非 UI 线程的崩溃处理器），而 AtomicWriteAllText 使用固定的
        // Settings.json.tmp 文件名 + FileShare.None——并发写会有一方 IOException 并错误地回落写
        // exe 目录。静态锁串行化所有写者（锁内仅序列化+写盘，毫秒级）。lock 可重入，
        // UI 线程嵌套调用（如 Window_Closed 内再触发）安全。
        private static readonly object _settingsSaveLock = new object();

        /// <summary>防抖保存：标脏并调度 500ms 延迟合并写；调用点签名与原同步版一致。</summary>
        public static void SaveSettingsToFile()
        {
            if (IsStartupSaveBlocked()) return;

            lock (_settingsSaveTimerLock)
            {
                if (_settingsSaveTimer == null)
                {
                    _settingsSaveTimer = new System.Timers.Timer(SettingsSaveDebounceMs) { AutoReset = false };
                    _settingsSaveTimer.Elapsed += SettingsSaveTimer_Elapsed;
                }
                _settingsSaveTimer.Stop();
                _settingsSaveTimer.Start();
            }
        }

        private static void SettingsSaveTimer_Elapsed(object sender, System.Timers.ElapsedEventArgs e)
        {
            // 回调在 Timer 线程执行：dispatcher 可能正处于关闭中（BeginInvoke 抛 InvalidOperationException）、
            // SaveSettingsToFileNow 也可能因退出竞态失败——异常绝不能从 Timer 回调逃逸，整体兜底并留痕。
            try
            {
                // 回调在线程池线程：序列化+落盘回 UI 线程执行，避免与设置对象变更并发（读到撕裂状态）。
                // 应用退出中（Application.Current 为 null）时直接在当前线程写：退出路径随后还有
                // SaveSettingsToFileNow 兜底。
                var app = System.Windows.Application.Current;
                if (app != null)
                {
                    // 用 Normal 而非 Background：书写时输入/渲染优先级持续较高，
                    // Background 可能被长时间饿死导致设置迟迟不落盘；一次序列化耗时很短，Normal 足够轻量。
                    app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Normal,
                        new Action(SaveSettingsToFileNow));
                }
                else
                {
                    SaveSettingsToFileNow();
                }
            }
            catch (Exception timerEx)
            {
                try { LogHelper.WriteLogToFile($"设置防抖保存调度失败（多为退出竞态）| {timerEx.Message}", LogHelper.LogType.Trace); } catch { }
            }
        }

        /// <summary>
        ///     立即保存设置并取消挂起的防抖（关机/崩溃重启等关键路径使用）。
        ///     线程安全：可从任意线程调用（含后台 Timer/崩溃处理器），写者经 _settingsSaveLock 串行化。
        ///     残余边界：后台线程序列化 Settings 时 UI 线程恰好改字段会读到轻微撕裂的快照
        ///     （概率极低、下次保存自愈）——不能改用 Dispatcher.Invoke 硬等 UI 线程，
        ///     因为崩溃路径的调用方（非 UI 线程未处理异常）面对的可能是已挂死的 UI 线程，会死锁。
        /// </summary>
        public static void SaveSettingsToFileNow()
        {
            if (IsStartupSaveBlocked()) return;

            try { lock (_settingsSaveTimerLock) { if (_settingsSaveTimer != null) _settingsSaveTimer.Stop(); } } catch { }

            lock (_settingsSaveLock)
            {
                string text = JsonConvert.SerializeObject(Settings, Formatting.Indented);

                // 优先写入用户数据目录（始终可写，避免安装到 Program Files 时静默保存失败）
                string userFile = App.UserDataPath + settingsFileName;
                try
                {
                    if (!Directory.Exists(App.UserDataPath))
                    {
                        try { Directory.CreateDirectory(App.UserDataPath); } catch { }
                    }
                    AtomicWriteAllText(userFile, text);
                }
                catch (Exception ex)
                {
                    LogHelper.WriteLogToFile($"MW_Settings | Error saving settings to user data path: {ex.Message}", LogHelper.LogType.Error);

                    // 回退尝试写入 exe 目录（兼容便携模式 / 旧版本行为）
                    string legacyFile = App.RootPath + settingsFileName;
                    try
                    {
                        AtomicWriteAllText(legacyFile, text);
                    }
                    catch (Exception ex2)
                    {
                        LogHelper.WriteLogToFile($"MW_Settings | Error saving settings to legacy path: {ex2.Message}", LogHelper.LogType.Error);
                    }
                }
            }
        }

        /// <summary>
        ///     启动早期拦截：设置尚未载入时，若已存在配置文件则阻止保存（避免默认值覆盖用户配置）。
        ///     与原实现语义一致：文件不存在（首次运行）时不拦截，允许落盘。
        /// </summary>
        private static bool IsStartupSaveBlocked()
        {
            if (_settingsReadyForSave) return false;
            try
            {
                string probeFile = App.UserDataPath + settingsFileName;
                string legacyFile = App.RootPath + settingsFileName;
                if (File.Exists(probeFile) || File.Exists(legacyFile))
                {
                    // 只在首次拦截时记录一条：启动早期（插件初始化等）的保存是正常的
                    // 可恢复路径，无需每次启动都刷日志
                    if (!_startupSaveBlockedLogged)
                    {
                        _startupSaveBlockedLogged = true;
                        LogHelper.WriteLogToFile(
                            "已拦截启动早期的设置保存（设置尚未载入，避免默认值覆盖用户配置）",
                            LogHelper.LogType.Info);
                    }
                    return true;
                }
            }
            catch { }
            return false;
        }

        private static void AtomicWriteAllText(string targetPath, string content)
        {
            string dir = Path.GetDirectoryName(targetPath);
            string tmpPath = Path.Combine(dir, settingsFileName + ".tmp");

            // 1) 先落盘临时文件；Flush(true) 强制把文件系统缓存一并写入磁盘
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var sw = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
            {
                sw.Write(content);
                sw.Flush();
                fs.Flush(true);
            }

            // 2) 原子替换目标文件；旧文件被另存为 .bak，作为损坏后的恢复源
            if (File.Exists(targetPath))
            {
                try
                {
                    File.Replace(tmpPath, targetPath, targetPath + ".bak", true);
                }
                catch
                {
                    // Replace 在个别文件系统/权限下可能失败，退化为"删除+移动"，
                    // 仍比直接截断写入安全（窗口期极短，且临时文件已完整落盘）
                    File.Delete(targetPath);
                    File.Move(tmpPath, targetPath);
                }
            }
            else
            {
                File.Move(tmpPath, targetPath);
            }
        }

        private void SCManipulationBoundaryFeedback(object sender, ManipulationBoundaryFeedbackEventArgs e)
        {
            e.Handled = true;
        }

        private void HyperlinkSourceToPresentRepository_Click(object sender, RoutedEventArgs e)
        {
            Process.Start("https://github.com/muqiu-pika/Ink-Canvas-Ultra");
            HideSubPanels();
        }

        private void HyperlinkSourceToOringinalRepository_Click(object sender, RoutedEventArgs e)
        {
            Process.Start("https://github.com/WXRIW/Ink-Canvas");
            HideSubPanels();
        }
    }
}
