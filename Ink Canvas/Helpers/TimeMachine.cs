using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;

namespace Ink_Canvas.Helpers
{
    public class TimeMachine
    {
        private readonly List<TimeMachineHistory> _currentStrokeHistory = new List<TimeMachineHistory>();

        private int _currentIndex = -1;

        public delegate void OnUndoStateChange(bool status);

        public event OnUndoStateChange OnUndoStateChanged;

        public delegate void OnRedoStateChange(bool status);

        public event OnRedoStateChange OnRedoStateChanged;

        public const int MaxHistoryCount = 100;

        /// <summary>只查询撤销区域内的引用，不更改重做分支。</summary>
        public void CollectHistoryStrokes(HashSet<Stroke> result, bool includeRedo)
        {
            if (result == null) return;
            int limit = includeRedo ? _currentStrokeHistory.Count : _currentIndex + 1;
            for (int i = 0; i < limit; i++)
            {
                var item = _currentStrokeHistory[i];
                if (item == null) continue;
                if (item.CurrentStroke != null) foreach (Stroke s in item.CurrentStroke) if (s != null) result.Add(s);
                if (item.ReplacedStroke != null) foreach (Stroke s in item.ReplacedStroke) if (s != null) result.Add(s);
                if (item.AffineTransforms != null) foreach (var a in item.AffineTransforms) if (a?.Stroke != null) result.Add(a.Stroke);
                if (item.DrawingAttributes != null) foreach (var pair in item.DrawingAttributes) if (pair.Key != null) result.Add(pair.Key);
            }
        }

        public bool HasAffineStep(int affineIndex, bool undo)
        {
            int index = undo ? _currentIndex : _currentIndex + 1;
            return index >= 0 && index < _currentStrokeHistory.Count
                && _currentStrokeHistory[index]?.AffineTransforms != null
                && _currentStrokeHistory[index].AffineTransforms.Count > 0;
        }

        public void CommitAffineStrokeHistory(List<StrokeAffineTransform> transforms)
        {
            if (transforms == null || transforms.Count == 0) return;
            CheckHistoryIndex();
            AppendHistory(new TimeMachineHistory(transforms));
        }

        private void CheckHistoryIndex()
        {
            if (_currentIndex + 1 < _currentStrokeHistory.Count)
            {
                _currentStrokeHistory.RemoveRange(_currentIndex + 1, (_currentStrokeHistory.Count - 1) - _currentIndex);
            }
        }

        /// <summary>追加一条历史记录，并把栈裁剪到上限以内，最后通知撤销/重做状态变化。</summary>
        private void AppendHistory(TimeMachineHistory item)
        {
            _currentStrokeHistory.Add(item);
            _currentIndex = _currentStrokeHistory.Count - 1;
            TrimHistoryToLimit();
            NotifyUndoRedoState();
        }

        /// <summary>
        /// 把撤销栈裁剪到 MaxHistoryCount：从头部（最早的记录）移除，并同步修正当前索引，
        /// 使 Undo/Redo 落点仍然指向同一条记录。
        /// </summary>
        private void TrimHistoryToLimit()
        {
            if (_currentStrokeHistory.Count <= MaxHistoryCount) return;

            int excess = _currentStrokeHistory.Count - MaxHistoryCount;
            _currentStrokeHistory.RemoveRange(0, excess);
            _currentIndex -= excess;
            if (_currentIndex < -1) _currentIndex = -1;
        }

        public void CommitStrokeUserInputHistory(StrokeCollection stroke)
        {
            // 与其他 Commit* 一致：Undo 后新落笔必须裁掉重做分支，
            // 否则新笔迹和旧 redo 历史交错，撤销时会把状态写回错误集合。
            CheckHistoryIndex();
            AppendHistory(new TimeMachineHistory(stroke, TimeMachineHistoryType.UserInput, false));
        }

        public void CommitStrokeShapeHistory(StrokeCollection strokeToBeReplaced, StrokeCollection generatedStroke)
        {
            CheckHistoryIndex();
            AppendHistory(new TimeMachineHistory(generatedStroke, TimeMachineHistoryType.ShapeRecognition, false, strokeToBeReplaced));
        }

        public void CommitStrokeManipulationHistory(
            Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>> stylusPointDictionary,
            Dictionary<string, Tuple<object, TransformGroup>> ElementsManipulationHistory)
        {
            CheckHistoryIndex();
            AppendHistory(new TimeMachineHistory(stylusPointDictionary, ElementsManipulationHistory, TimeMachineHistoryType.Manipulation));
        }

        public void CommitStrokeDrawingAttributesHistory(Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>> drawingAttributes)
        {
            CheckHistoryIndex();
            AppendHistory(new TimeMachineHistory(drawingAttributes, TimeMachineHistoryType.DrawingAttributes));
        }

        public void CommitStrokeEraseHistory(StrokeCollection stroke, StrokeCollection sourceStroke = null)
        {
            CheckHistoryIndex();
            AppendHistory(new TimeMachineHistory(stroke, TimeMachineHistoryType.Clear, true, sourceStroke));
        }

        public void CommitElementInsertHistory(UIElement element, bool strokeHasBeenCleared = false)
        {
            CheckHistoryIndex();
            AppendHistory(new TimeMachineHistory(element, TimeMachineHistoryType.ElementInsert, strokeHasBeenCleared));
        }

        public void ClearStrokeHistory()
        {
            _currentStrokeHistory.Clear();
            _currentIndex = -1;
            NotifyUndoRedoState();
        }

        public TimeMachineHistory Undo()
        {
            if (_currentIndex < 0) return null;
            var item = _currentStrokeHistory[_currentIndex];
            item.StrokeHasBeenCleared = !item.StrokeHasBeenCleared;
            _currentIndex--;
            NotifyUndoRedoState();
            return item;
        }

        public TimeMachineHistory Redo()
        {
            if (_currentIndex >= _currentStrokeHistory.Count - 1) return null;
            var item = _currentStrokeHistory[++_currentIndex];
            item.StrokeHasBeenCleared = !item.StrokeHasBeenCleared;
            NotifyUndoRedoState();
            return item;
        }

        public TimeMachineHistory[] ExportTimeMachineHistory()
        {
            CheckHistoryIndex();
            return _currentStrokeHistory.ToArray();
        }

        /// <summary>
        /// 收集当前撤销栈中所有 Manipulation 历史引用的元素 key，追加到调用方集合。
        /// 与 ExportTimeMachineHistory 不同，本方法不会调用 CheckHistoryIndex（即不会截断
        /// 重做分支），因此没有副作用，可以安全地用于判断某条数据是否仍被撤销栈引用。
        /// </summary>
        public void CollectManipulationElementKeys(HashSet<string> keys)
        {
            if (keys == null) return;

            for (int i = 0; i < _currentStrokeHistory.Count; i++)
            {
                var history = _currentStrokeHistory[i];
                if (history == null || history.ElementsManipulationHistory == null) continue;

                foreach (var pair in history.ElementsManipulationHistory)
                {
                    if (!string.IsNullOrEmpty(pair.Key)) keys.Add(pair.Key);
                }
            }
        }

        public bool ImportTimeMachineHistory(TimeMachineHistory[] sourceHistory)
        {
            if (sourceHistory == null) return false;
            _currentStrokeHistory.Clear();
            _currentStrokeHistory.AddRange(sourceHistory);
            _currentIndex = _currentStrokeHistory.Count - 1;
            NotifyUndoRedoState();
            return true;
        }

        private void NotifyUndoRedoState()
        {
            OnUndoStateChanged?.Invoke(_currentIndex > -1);
            OnRedoStateChanged?.Invoke(_currentIndex < _currentStrokeHistory.Count - 1);
        }
    }

    public class TimeMachineHistory
    {
        public TimeMachineHistoryType CommitType;
        public bool StrokeHasBeenCleared = false;
        public bool IsContentBaseline = false;
        public StrokeCollection CurrentStroke;
        public StrokeCollection ReplacedStroke;
        public UIElement Element;
        //这里说一下 Tuple 的 Value1 是初始值 ; Value 2 是改变值
        public Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>> StylusPointDictionary;
        public List<StrokeAffineTransform> AffineTransforms;
        public TimeMachineHistory(List<StrokeAffineTransform> transforms)
        {
            CommitType = TimeMachineHistoryType.Manipulation;
            AffineTransforms = transforms;
        }
        public Dictionary<string, Tuple<object, TransformGroup>> ElementsManipulationHistory;
        public Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>> DrawingAttributes;
        public TimeMachineHistory(StrokeCollection currentStroke, TimeMachineHistoryType commitType, bool strokeHasBeenCleared)
        {
            CommitType = commitType;
            CurrentStroke = currentStroke;
            StrokeHasBeenCleared = strokeHasBeenCleared;
            ReplacedStroke = null;
        }
        public TimeMachineHistory(StrokeCollection currentStroke, TimeMachineHistoryType commitType, bool strokeHasBeenCleared, StrokeCollection replacedStroke)
        {
            CommitType = commitType;
            CurrentStroke = currentStroke;
            StrokeHasBeenCleared = strokeHasBeenCleared;
            ReplacedStroke = replacedStroke;
        }
        // StrokeManipulation, ElementManipulation
        public TimeMachineHistory(
            Dictionary<Stroke, Tuple<StylusPointCollection, StylusPointCollection>> stylusPointDictionary,
            Dictionary<string, Tuple<object, TransformGroup>> elementsManipulationHistory,
            TimeMachineHistoryType commitType)
        {
            CommitType = commitType;
            ElementsManipulationHistory = elementsManipulationHistory;
            StylusPointDictionary = stylusPointDictionary;
        }
        // trokeDrawingAttributes
        public TimeMachineHistory(Dictionary<Stroke, Tuple<DrawingAttributes, DrawingAttributes>> drawingAttributes, TimeMachineHistoryType commitType)
        {
            CommitType = commitType;
            DrawingAttributes = drawingAttributes;
        }
        public TimeMachineHistory(UIElement element, TimeMachineHistoryType commitType, bool strokeHasBeenCleared)
        {
            CommitType = commitType;
            Element = element;
            StrokeHasBeenCleared = strokeHasBeenCleared;
        }
    }

    public enum TimeMachineHistoryType
    {
        UserInput,
        ShapeRecognition,
        Clear,
        Manipulation,
        DrawingAttributes,
        ElementInsert
    }
}
