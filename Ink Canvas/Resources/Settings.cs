using Newtonsoft.Json;
using System;
using System.Collections.Generic;

#pragma warning disable IDE0130 // 命名空间"Ink_Canvas"与文件夹结构不匹配
namespace Ink_Canvas
{
    public class Settings
    {
        [JsonProperty("advanced")]
        public Advanced Advanced { get; set; } = new Advanced();
        [JsonProperty("appearance")]
        public Appearance Appearance { get; set; } = new Appearance();
        [JsonProperty("automation")]
        public Automation Automation { get; set; } = new Automation();
        [JsonProperty("behavior")]
        public PowerPointSettings PowerPointSettings { get; set; } = new PowerPointSettings();
        [JsonProperty("canvas")]
        public Canvas Canvas { get; set; } = new Canvas();
        [JsonProperty("gesture")]
        public Gesture Gesture { get; set; } = new Gesture();
        [JsonProperty("inkToShape")]
        public InkToShape InkToShape { get; set; } = new InkToShape();
        [JsonProperty("startup")]
        public Startup Startup { get; set; } = new Startup();
        [JsonProperty("randSettings")]
        public RandSettings RandSettings { get; set; } = new RandSettings();
        [JsonProperty("camera")]
        public CameraSettings Camera { get; set; } = new CameraSettings();
    }

    public class Canvas
    {
        [JsonProperty("inkWidth")]
        public double InkWidth { get; set; } = 2.5;
        [JsonProperty("inkAlpha")]
        public int InkAlpha { get; set; } = 140;
        [JsonProperty("annotationInkAlpha")]
        public int AnnotationInkAlpha { get; set; } = 255;
        [JsonProperty("isCompressPicturesUploaded")]
        public bool IsCompressPicturesUploaded { get; set; } = false;
        [JsonProperty("isShowCursor")]
        public bool IsShowCursor { get; set; } = false;
        [JsonProperty("inkStyle")]
        public int InkStyle { get; set; } = 2;
        /// <summary>
        /// 笔宽模式：0=硬件压感优先（默认），1=模拟笔锋，2=固定粗细。
        /// 硬件压感始终优先：即使设为 1/2，只要设备上报真实压力变化就保留真实笔压。
        /// </summary>
        [JsonProperty("penPressureWidthMode")]
        public int PenPressureWidthMode { get; set; } = 0;
        /// <summary>全局屏蔽压感：true 时所有笔迹固定粗细并忽略压感。</summary>
        [JsonProperty("disablePressure")]
        public bool DisablePressure { get; set; } = false;
        [JsonProperty("eraserSize")]
        public int EraserSize { get; set; } = 2;
        // 注：原 eraserType 已移除。橡皮擦类型由工具栏按钮直接切换（BoardEraserIcon_Click /
        // BoardEraserIconByStrokes_Click），没有读取该字段的代码，也没有对应 UI。
        [JsonProperty("hideStrokeWhenSelecting")]
        public bool HideStrokeWhenSelecting { get; set; } = true;
        [JsonProperty("laserPointerHoldSeconds")]
        public double LaserPointerHoldSeconds { get; set; } = 1.2;
        [JsonProperty("laserPointerHighlightWidth")]
        public double LaserPointerHighlightWidth { get; set; } = 9.0;
        [JsonProperty("laserPointerCoreWidth")]
        public double LaserPointerCoreWidth { get; set; } = 3.5;

        [JsonProperty("usingWhiteboard")]
        public bool UsingWhiteboard { get; set; } = true;

        /// <summary>
        /// 画布底色（#AARRGGBB）。null = 使用内置默认（暖纸白 #FFF7F6F2）。
        /// 该值由画布弹窗的预设色块或取色器写入，属于主程序自身状态，
        /// 不依赖「自定义颜色」插件（插件只提供取色窗口与调色板扩展）。
        /// UsingWhiteboard 由该颜色的亮度派生，不再单独切换。
        /// </summary>
        [JsonProperty("canvasBackground")]
        public string CanvasBackground { get; set; }

        [JsonProperty("hyperbolaAsymptoteOption")]
        public OptionalOperation HyperbolaAsymptoteOption { get; set; } = OptionalOperation.Ask;

        // 注：原 tetrahedronHeightOption 已移除。该字段从未有任何读取方或 UI，
        // 四面体高度确认流程并不存在（与本类里的 HyperbolaAsymptoteOption 不同，后者三端齐全）。

        [JsonProperty("autoStraightenLine")]
        public bool AutoStraightenLine { get; set; } = true;
        [JsonProperty("autoStraightenLineThreshold")]
        public int AutoStraightenLineThreshold { get; set; } = 120;
        [JsonProperty("lineEndpointSnapping")]
        public bool LineEndpointSnapping { get; set; } = true;
        [JsonProperty("lineEndpointSnappingThreshold")]
        public int LineEndpointSnappingThreshold { get; set; } = 15;
        
        [JsonProperty("stopTimingStraighten")]
        public bool StopTimingStraighten { get; set; } = true;
        [JsonProperty("stopTimingThresholdMs")]
        public int StopTimingThresholdMs { get; set; } = 600;
        [JsonProperty("stopTimingError")]
        public double StopTimingError { get; set; } = 5.0;

        [JsonProperty("defaultPenColorIndex")]
        public int DefaultPenColorIndex { get; set; } = -1;

        // 三种默认笔色（-1 = 跟随内置默认：浮动栏红 / 白板亮底黑 / 白板暗底白）
        [JsonProperty("defaultDesktopPenColorIndex")]
        public int DefaultDesktopPenColorIndex { get; set; } = -1;

        [JsonProperty("defaultBoardLightPenColorIndex")]
        public int DefaultBoardLightPenColorIndex { get; set; } = -1;

        [JsonProperty("defaultBoardDarkPenColorIndex")]
        public int DefaultBoardDarkPenColorIndex { get; set; } = -1;

        // ==== 画布网格纸（白板「画布」弹窗）====
        // 这三项以前只存在 MainWindow 的内存字段里，开关/类型/间距改动后重启即丢失，
        // 表现为「调了数值没生效」。现在落盘到配置。

        /// <summary>是否显示网格纸。</summary>
        [JsonProperty("isGridPaperEnabled")]
        public bool IsGridPaperEnabled { get; set; } = false;

        /// <summary>网格类型：0=方格 1=横线 2=四线格。</summary>
        [JsonProperty("gridPaperType")]
        public int GridPaperType { get; set; } = 0;

        /// <summary>水平方格间距（px，仅方格模式有效）。</summary>
        [JsonProperty("gridSpacingX")]
        public double GridSpacingX { get; set; } = 30.0;

        /// <summary>垂直间距（px，三种模式都有效）。</summary>
        [JsonProperty("gridSpacingY")]
        public double GridSpacingY { get; set; } = 30.0;

        /// <summary>
        /// 「图形」面板是否自动收起。true = 画完自动收起（默认）；false = 用户点了图钉「钉住」，面板常驻。
        /// 以前这个状态只存在于浮动栏那个 ToggleSwitch 的 IsOn 里，从不落盘，重启即丢。
        /// </summary>
        [JsonProperty("drawShapeBorderAutoHide")]
        public bool DrawShapeBorderAutoHide { get; set; } = true;
    }

    public enum OptionalOperation
    {
        Yes,
        No,
        Ask
    }

    public class Gesture
    {
        [JsonIgnore]
        public bool IsEnableTwoFingerGesture => IsEnableTwoFingerZoom || IsEnableTwoFingerTranslate || IsEnableTwoFingerRotation;
        [JsonIgnore]
        public bool IsEnableTwoFingerGestureTranslateOrRotation => IsEnableTwoFingerTranslate || IsEnableTwoFingerRotation;
        [JsonProperty("isEnableMultiTouchMode")]
        public bool IsEnableMultiTouchMode { get; set; } = false;
        [JsonProperty("isEnableTwoFingerZoom")]
        public bool IsEnableTwoFingerZoom { get; set; } = false;
        [JsonProperty("isEnableTwoFingerTranslate")]
        public bool IsEnableTwoFingerTranslate { get; set; } = false;
        [JsonProperty("AutoSwitchTwoFingerGesture")]
        public bool AutoSwitchTwoFingerGesture { get; set; } = true;
        [JsonProperty("isEnableTwoFingerRotation")]
        public bool IsEnableTwoFingerRotation { get; set; } = false;
        [JsonProperty("isEnableTwoFingerRotationOnSelection")]
        public bool IsEnableTwoFingerRotationOnSelection { get; set; } = true;

        [JsonProperty("matrixTransformCenterPoint")]
        public MatrixTransformCenterPointOptions MatrixTransformCenterPoint { get; set; } = MatrixTransformCenterPointOptions.CanvasCenterPoint;
    }

    public enum MatrixTransformCenterPointOptions
    {
        CanvasCenterPoint,
        SelectedElementsCenterPoint,
        GestureOperationCenterPoint
    }

    public class Startup
    {
        [JsonProperty("isAutoUpdate")]
        public bool IsAutoUpdate { get; set; } = true;
        [JsonProperty("isAutoUpdateWithProxy")]
        public bool IsAutoUpdateWithProxy { get; set; } = false;
        [JsonProperty("autoUpdateProxy")]
        public string AutoUpdateProxy { get; set; } = "https://ghproxy.net/";
        [JsonProperty("isAutoUpdateWithSilence")]
        public bool IsAutoUpdateWithSilence { get; set; } = false;
        [JsonProperty("isAutoUpdateWithSilenceStartTime")]
        public string AutoUpdateWithSilenceStartTime { get; set; } = "00:00";
        [JsonProperty("isAutoUpdateWithSilenceEndTime")]
        public string AutoUpdateWithSilenceEndTime { get; set; } = "00:00";

        // 上次执行更新检测的时间（含启动/打开设置时的自动检测与手动"立即检查"），格式 yyyy/M/d
        [JsonProperty("lastUpdateCheckTime")]
        public string LastUpdateCheckTime { get; set; } = "";

        [JsonProperty("lastRunVersion")]
        public string LastRunVersion { get; set; } = "";

        [JsonProperty("ignoredUpdateVersion")]
        public string IgnoredUpdateVersion { get; set; } = "";

        [JsonProperty("isEnableNibMode")]
        public bool IsEnableNibMode { get; set; } = false;
        [JsonProperty("isFoldAtStartup")]
        public bool IsFoldAtStartup { get; set; } = false;

        [JsonProperty("isInitialSetupCompleted")]
        public bool IsInitialSetupCompleted { get; set; } = false;
    }

    public class Appearance
    {
        [JsonProperty("isEnableDisPlayFloatBarText")]
        public bool IsEnableDisPlayFloatBarText { get; set; } = false;

        [JsonProperty("isEnableDisPlayNibModeToggler")]
        public bool IsEnableDisPlayNibModeToggler { get; set; } = true;

        // 工具栏"始终展开"：开启后浮动栏的批注按钮区（StackPanelCanvasControls）保持常驻显示，
        // 不再随着批注/鼠标模式切换而收起、展开变换形态
        [JsonProperty("isToolbarAlwaysExpanded")]
        public bool IsToolbarAlwaysExpanded { get; set; } = false;

        [JsonProperty("enableViewboxFloatingBarScaleTransform")]
        public double FloatingBarScale { get; set; } = 80.0;

        [JsonProperty("enableViewboxBlackBoardScaleTransform")]
        public double BlackboardScale { get; set; } = 80.0;

        [JsonProperty("penPaletteScale")]
        public double? PenPaletteScale { get; set; } = null;

        // 「图形」面板独立缩放（%）：语义同上。
        [JsonProperty("drawShapeScale")]
        public double? DrawShapeScale { get; set; } = null;

        [JsonProperty("floatingBarBottomMargin")]
        public double FloatingBarBottomMargin { get; set; } = 50.0;

        // 用户手动拖动浮动栏后「锁定」的（桌面/批注）位置，double.NaN 表示未自定义
        [JsonProperty("floatingBarPositionLockedX")]
        public double FloatingBarPositionLockedX { get; set; } = double.NaN;
        [JsonProperty("floatingBarPositionLockedY")]
        public double FloatingBarPositionLockedY { get; set; } = double.NaN;

        // 注：以下 6 个浮动栏按钮显隐字段（isTransparentButtonBackground / isShowExitButton /
        // isShowEraserButton / isShowHideControlButton / isShowLRSwitchButton /
        // isShowModeFingerToggleSwitch）已从项目初始就从未被任何代码读取或写入，
        // 按钮显隐现由 toolbarreorder 插件的 toolbarconfig.json 管理。已移除这些死字段。

        [JsonProperty("theme")]
        public int Theme { get; set; } = 0;
        
        [JsonProperty("videoPresenterSidebarPosition")]
        public string VideoPresenterSidebarPosition { get; set; } = "Left"; // Left 或 Right
    }

    public class PowerPointSettings
    {
        [JsonProperty("isShowPPTNavigationBottom")]
        public bool IsShowPPTNavigationBottom { get; set; } = true;
        [JsonProperty("isShowPPTNavigationSides")]
        public bool IsShowPPTNavigationSides { get; set; } = false;
        [JsonProperty("isShowBottomPPTNavigationPanel")]
        public bool IsShowBottomPPTNavigationPanel { get; set; } = true;
        [JsonProperty("isShowSidePPTNavigationPanel")]
        public bool IsShowSidePPTNavigationPanel { get; set; } = false;
        [JsonProperty("powerPointSupport")]
        public bool PowerPointSupport { get; set; } = true;
        [JsonProperty("isShowCanvasAtNewSlideShow")]
        public bool IsShowCanvasAtNewSlideShow { get; set; } = true;
        [JsonProperty("isNoClearStrokeOnSelectWhenInPowerPoint")]
        public bool IsNoClearStrokeOnSelectWhenInPowerPoint { get; set; } = true;
        [JsonProperty("isShowStrokeOnSelectInPowerPoint")]
        public bool IsShowStrokeOnSelectInPowerPoint { get; set; } = false;
        [JsonProperty("isAutoSaveStrokesInPowerPoint")]
        public bool IsAutoSaveStrokesInPowerPoint { get; set; } = true;
        [JsonProperty("isAutoSaveScreenShotInPowerPoint")]
        public bool IsAutoSaveScreenShotInPowerPoint { get; set; } = false;
        [JsonProperty("isNotifyPreviousPage")]
        public bool IsNotifyPreviousPage { get; set; } = true;
        [JsonProperty("isNotifyHiddenPage")]
        public bool IsNotifyHiddenPage { get; set; } = true;
        [JsonProperty("isNotifyAutoPlayPresentation")]
        public bool IsNotifyAutoPlayPresentation { get; set; } = true;
        [JsonProperty("isEnableTwoFingerGestureInPresentationMode")]
        public bool IsEnableTwoFingerGestureInPresentationMode { get; set; } = false;
        [JsonProperty("isEnableFingerGestureSlideShowControl")]
        public bool IsEnableFingerGestureSlideShowControl { get; set; } = true;
        [JsonProperty("isSupportWPS")]
        public bool IsSupportWPS { get; set; } = true;
        [JsonProperty("enableRotFirst")]
        public bool EnableRotFirst { get; set; } = true;
        [JsonProperty("pptNavBottomLeftPosition")]
        public int PptNavBottomLeftPosition { get; set; } = 0;
        [JsonProperty("pptNavBottomRightPosition")]
        public int PptNavBottomRightPosition { get; set; } = 0;
        [JsonProperty("pptNavSideLeftPosition")]
        public int PptNavSideLeftPosition { get; set; } = 0;
        [JsonProperty("pptNavSideRightPosition")]
        public int PptNavSideRightPosition { get; set; } = 0;
    }

    public class Automation
    {
        [JsonIgnore]
        public bool IsEnableAutoFold => 
            IsAutoFoldInEasiNote
            || IsAutoFoldInEasiCamera
            || IsAutoFoldInEasiNote3C
            || IsAutoFoldInSeewoPincoTeacher
            || IsAutoFoldInHiteTouchPro
            || IsAutoFoldInHiteCamera
            || IsAutoFoldInWxBoardMain
            || IsAutoFoldInOldZyBoard
            || IsAutoFoldInPPTSlideShow
            || IsAutoFoldInMSWhiteboard;

        [JsonProperty("isAutoFoldInEasiNote")]
        public bool IsAutoFoldInEasiNote { get; set; } = false;

        [JsonProperty("isAutoFoldInEasiNoteIgnoreDesktopAnno")]
        public bool IsAutoFoldInEasiNoteIgnoreDesktopAnno { get; set; } = false;

        [JsonProperty("isAutoFoldInEasiCamera")]
        public bool IsAutoFoldInEasiCamera { get; set; } = false;

        [JsonProperty("isAutoFoldInEasiNote3C")]
        public bool IsAutoFoldInEasiNote3C { get; set; } = false;

        [JsonProperty("isAutoFoldInSeewoPincoTeacher")]
        public bool IsAutoFoldInSeewoPincoTeacher { get; set; } = false;

        [JsonProperty("isAutoFoldInHiteTouchPro")]
        public bool IsAutoFoldInHiteTouchPro { get; set; } = false;

        [JsonProperty("isAutoFoldInHiteCamera")]
        public bool IsAutoFoldInHiteCamera { get; set; } = false;

        [JsonProperty("isAutoFoldInWxBoardMain")]
        public bool IsAutoFoldInWxBoardMain { get; set; } = false;
        [JsonProperty("isAutoFoldInOldZyBoard")]
        public bool IsAutoFoldInOldZyBoard { get; set; } = false;

        [JsonProperty("isAutoFoldInMSWhiteboard")]
        public bool IsAutoFoldInMSWhiteboard { get; set; } = false;

        [JsonProperty("isAutoFoldInPPTSlideShow")]
        public bool IsAutoFoldInPPTSlideShow { get; set; } = false;

        [JsonProperty("isAutoFoldAfterPPTSlideShowQuit")]
        public bool IsAutoFoldAfterPPTSlideShowQuit { get; set; } = false;

        [JsonProperty("isAutoKillPptService")]
        public bool IsAutoKillPptService { get; set; } = false;

        [JsonProperty("isAutoKillEasiNote")]
        public bool IsAutoKillEasiNote { get; set; } = false;

        /// <summary>自动拦截/查杀希沃系列悬浮窗（隐藏窗口而不结束进程）。</summary>
        [JsonProperty("isInterceptSeewoFloatingWindow")]
        public bool IsInterceptSeewoFloatingWindow { get; set; } = false;

        [JsonProperty("isSaveScreenshotsInDateFolders")]
        public bool IsSaveScreenshotsInDateFolders { get; set; } = false;

        [JsonProperty("isAutoSaveStrokesAtScreenshot")]
        public bool IsAutoSaveStrokesAtScreenshot { get; set; } = false;

        [JsonProperty("isCopyScreenshotToClipboard")]
        public bool IsCopyScreenshotToClipboard { get; set; } = false;

        [JsonProperty("isAutoSaveStrokesAtClear")]
        public bool IsAutoSaveStrokesAtClear { get; set; } = false;

        [JsonProperty("isAutoClearWhenExitingWritingMode")]
        public bool IsAutoClearWhenExitingWritingMode { get; set; } = false;

        [JsonProperty("minimumAutomationStrokeNumber")]
        public int MinimumAutomationStrokeNumber { get; set; } = 0;

        [JsonProperty("autoSavedStrokesLocation")]
        public string AutoSavedStrokesLocation = App.DefaultAutoSavedStrokesLocation;

        [JsonProperty("autoDelSavedFiles")]
        public bool AutoDelSavedFiles = false;

        [JsonProperty("autoDelSavedFilesDaysThreshold")]
        public int AutoDelSavedFilesDaysThreshold = 15;

        [JsonProperty("photoClarityDpi")]
        public int PhotoClarityDpi = 150;
    }

    public class Advanced
    {
        [JsonProperty("isSpecialScreen")]
        public bool IsSpecialScreen { get; set; } = false;

        [JsonProperty("isQuadIR")]
        public bool IsQuadIR { get; set; } = false;

        [JsonProperty("touchMultiplier")]
        public double TouchMultiplier { get; set; } = 0.25;

        [JsonProperty("nibModeBoundsWidth")]
        public int NibModeBoundsWidth { get; set; } = 10;

        [JsonProperty("fingerModeBoundsWidth")]
        public int FingerModeBoundsWidth { get; set; } = 30;

        [JsonProperty("nibModeBoundsWidthThresholdValue")]
        public double NibModeBoundsWidthThresholdValue { get; set; } = 2.5;

        [JsonProperty("fingerModeBoundsWidthThresholdValue")]
        public double FingerModeBoundsWidthThresholdValue { get; set; } = 2.5;

        [JsonProperty("nibModeBoundsWidthEraserSize")]
        public double NibModeBoundsWidthEraserSize { get; set; } = 0.8;

        [JsonProperty("fingerModeBoundsWidthEraserSize")]
        public double FingerModeBoundsWidthEraserSize { get; set; } = 0.8;

        [JsonProperty("isEnableEdgeGestureUtil")]
        public bool IsEnableEdgeGestureUtil { get; set; } = false;

        /// <summary>
        /// 分辨率/DPI 变化或窗口被意外改小后，自动把浮动栏拉回屏幕可见区域。
        /// </summary>
        [JsonProperty("isEnableDpiDisplayFix")]
        public bool IsEnableDpiDisplayFix { get; set; } = true;

        [JsonProperty("isLogEnabled")]
        public bool IsLogEnabled { get; set; } = true;

        [JsonProperty("isSecondConfimeWhenShutdownApp")]
        public bool IsSecondConfimeWhenShutdownApp { get; set; } = false;

        [JsonProperty("isEnableSilentRestartOnCrash")]
        public bool IsEnableSilentRestartOnCrash { get; set; } = true;
    }

    public class InkToShape
    {
        [JsonProperty("isInkToShapeEnabled")]
        public bool IsInkToShapeEnabled { get; set; } = true;

        [JsonProperty("isInkToShapeTriangle")]
        public bool IsInkToShapeTriangle { get; set; } = true;
        [JsonProperty("isInkToShapeRectangle")]
        public bool IsInkToShapeRectangle { get; set; } = true;
        [JsonProperty("isInkToShapeCircle")]
        public bool IsInkToShapeCircle { get; set; } = true;
        [JsonProperty("isInkToShapeHexagon")]
        public bool IsInkToShapeHexagon { get; set; } = true;
        [JsonProperty("isInkToShapeParabola")]
        public bool IsInkToShapeParabola { get; set; } = true;

        [JsonProperty("lineStraightenSensitivity")]
        public double LineStraightenSensitivity { get; set; } = 0.8;

        [JsonProperty("rectangleEndpointThreshold")]
        public double RectangleEndpointThreshold { get; set; } = 30.0;
        [JsonProperty("rectangleAngleThreshold")]
        public double RectangleAngleThreshold { get; set; } = 15.0;
    }

    /// <summary>
    /// 随机点名窗口的设置（预留）。
    /// RandWindow 的人数来自 Names.txt 名单文件、"不重复"使用窗口自己的局部字段，
    /// 二者都不读写本类。本类保留只是为了不破坏既有 json 结构，并非生效中的配置。
    /// </summary>
    public class RandSettings {
        [JsonProperty("peopleCount")]
        public int PeopleCount { get; set; } = 60;
        [JsonProperty("isNotRepeatName")]
        public bool IsNotRepeatName { get; set; } = false;
    }

    public class CameraSettings
    {
        [JsonProperty("rotationAngle")]
        public int RotationAngle { get; set; } = 0;

        [JsonProperty("resolutionWidth")]
        public int ResolutionWidth { get; set; } = 1920;

        [JsonProperty("resolutionHeight")]
        public int ResolutionHeight { get; set; } = 1080;

        [JsonProperty("selectedCameraIndex")]
        public int SelectedCameraIndex { get; set; } = 0;
    }

}
#pragma warning restore IDE0130
