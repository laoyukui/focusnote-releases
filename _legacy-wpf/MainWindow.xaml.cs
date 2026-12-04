using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace FocusNote;

public enum ToolKind
{
    Pen,
    Highlighter,
    Eraser,
    Lasso
}

public partial class MainWindow : Window
{
    private const int MaxUndo = 80;

    private readonly List<byte[]> _undo = new();
    private readonly List<byte[]> _redo = new();
    private byte[] _last = [];
    private bool _restoring;

    private ToolKind _tool = ToolKind.Pen;
    private Color _color = Color.FromRgb(0x23, 0x20, 0x1C);
    private double _width = 4;

    public MainWindow()
    {
        InitializeComponent();

        Ink.Strokes.StrokesChanged += Strokes_Changed;

        // 书写时工具栏让位，抬笔后回来
        Ink.StylusDown += (_, _) => FadeToolBar(0.28);
        Ink.StylusUp += (_, _) => FadeToolBar(1.0);

        _last = Snapshot();
        ApplyTool();
        UpdateUndoButtons();

        StateChanged += (_, _) =>
            MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    // ==================== 墨迹属性 ====================

    private void ApplyTool()
    {
        switch (_tool)
        {
            case ToolKind.Pen:
                Ink.EditingMode = InkCanvasEditingMode.Ink;
                Ink.DefaultDrawingAttributes = new DrawingAttributes
                {
                    Color = _color,
                    Width = _width,
                    Height = _width,
                    FitToCurve = true,        // 贝塞尔平滑
                    IgnorePressure = false,   // 压感控制粗细
                    StylusTip = StylusTip.Ellipse
                };
                break;

            case ToolKind.Highlighter:
                Ink.EditingMode = InkCanvasEditingMode.Ink;
                Ink.DefaultDrawingAttributes = new DrawingAttributes
                {
                    Color = Color.FromArgb(0x4A, 0xF2, 0xC0, 0x4D),
                    Width = 20,
                    Height = 9,
                    FitToCurve = true,
                    IgnorePressure = true,
                    StylusTip = StylusTip.Rectangle,
                    // 斜切，让笔头看起来是横着扫的而不是正矩形
                    StylusTipTransform = new Matrix(1, 0, -0.32, 1, 0, 0)
                };
                break;

            case ToolKind.Eraser:
                Ink.EditingMode = InkCanvasEditingMode.EraseByStroke;
                break;

            case ToolKind.Lasso:
                Ink.EditingMode = InkCanvasEditingMode.Select;
                break;
        }
    }

    // ==================== 撤销栈（ISF 快照） ====================

    private byte[] Snapshot()
    {
        using var ms = new MemoryStream();
        Ink.Strokes.Save(ms);
        return ms.ToArray();
    }

    private void Restore(byte[] data)
    {
        using var ms = new MemoryStream(data);
        var strokes = new StrokeCollection(ms);

        // 保持同一个集合实例，否则会在替换后丢掉事件订阅
        _restoring = true;
        try
        {
            Ink.Strokes.Clear();
            Ink.Strokes.Add(strokes);
        }
        finally
        {
            _restoring = false;
        }

        _last = Snapshot();
    }

    private void Strokes_Changed(object? sender, StrokeCollectionChangedEventArgs e)
    {
        if (_restoring) return;

        _undo.Add(_last);
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        _redo.Clear();
        _last = Snapshot();
        UpdateUndoButtons();
    }

    private void Undo()
    {
        if (_undo.Count == 0) return;

        _redo.Add(Snapshot());
        var data = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        Restore(data);
        UpdateUndoButtons();
    }

    private void Redo()
    {
        if (_redo.Count == 0) return;

        _undo.Add(Snapshot());
        var data = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        Restore(data);
        UpdateUndoButtons();
    }

    private void UpdateUndoButtons()
    {
        UndoButton.IsEnabled = _undo.Count > 0;
        RedoButton.IsEnabled = _redo.Count > 0;
    }

    // ==================== 工具栏交互 ====================

    private void Tool_Checked(object sender, RoutedEventArgs e)
    {
        if (Ink is null) return; // XAML 初始化期间
        if (sender is RadioButton { Tag: string tag } && System.Enum.TryParse<ToolKind>(tag, out var tool))
        {
            _tool = tool;
            ApplyTool();
        }
    }

    private void Color_Checked(object sender, RoutedEventArgs e)
    {
        if (Ink is null) return;
        if (sender is RadioButton { Tag: string hex })
        {
            _color = (Color)ColorConverter.ConvertFromString(hex);
            if (_tool == ToolKind.Pen) ApplyTool();
        }
    }

    private void Width_Checked(object sender, RoutedEventArgs e)
    {
        if (Ink is null) return;
        if (sender is RadioButton { Tag: string raw } && double.TryParse(raw, out var w))
        {
            _width = w;
            if (_tool == ToolKind.Pen) ApplyTool();
        }
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => Undo();
    private void Redo_Click(object sender, RoutedEventArgs e) => Redo();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (Ink.Strokes.Count == 0) return;

        var answer = MessageBox.Show(this, "清空本页所有笔迹？", "焦点笔记",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;

        _restoring = true;
        try { Ink.Strokes.Clear(); }
        finally { _restoring = false; }

        _undo.Add(_last);
        if (_undo.Count > MaxUndo) _undo.RemoveAt(0);
        _redo.Clear();
        _last = Snapshot();
        UpdateUndoButtons();
    }

    private void FadeToolBar(double opacity)
    {
        ToolBarHost.BeginAnimation(OpacityProperty, new DoubleAnimation
        {
            To = opacity,
            Duration = TimeSpan.FromMilliseconds(140),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        });
    }

    // ==================== 窗口控制 ====================

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ==================== 快捷键 ====================

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            switch (e.Key)
            {
                case Key.Z: Undo(); e.Handled = true; break;
                case Key.Y: Redo(); e.Handled = true; break;
            }
        }
        else if (Keyboard.Modifiers == ModifierKeys.None)
        {
            switch (e.Key)
            {
                case Key.D1: ToolPen.IsChecked = true; break;
                case Key.D2: ToolHighlighter.IsChecked = true; break;
                case Key.D3: ToolEraser.IsChecked = true; break;
                case Key.D4: ToolLasso.IsChecked = true; break;
            }
        }

        base.OnPreviewKeyDown(e);
    }
}
