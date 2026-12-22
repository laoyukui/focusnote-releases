using System;
using System.Collections.Generic;
using System.Linq;
using FocusNote.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI;

namespace FocusNote;

/// <summary>
/// 1.8.17：文本框 —— 在纸面上直接打字，落下来就是一个普通的 <see cref="TextObject"/>。
///
/// <para>
/// 不新造一种「页面对象」：文字对象本来就具备存盘（TextStore）、导出 PDF、
/// 套索整体搬动 / 缩放 / 删除、橡皮擦字、撤销重做、白模重绘（RenderTexts）。
/// 文本框只负责「把字打进这个对象里」：编辑期间页面里临时放一个真 <see cref="TextBox"/>，
/// 用户在物理键盘 / 输入法里打字，提交时把文字写回 TextObject，再走原来的渲染与存盘。
/// </para>
///
/// <para>
/// 编辑框直接挂在 page.Frame 里（ZIndex 80，墨迹 / 文字 / 套索之上）：
/// 页面缩放平移走 PagesHost 上的 ScaleTransform，框子跟着纸一起缩放，位置不用换算。
/// 文本框工具下整页墨迹输入被摘掉（同套索 / 图片），笔 / 鼠标点击才会正常到 XAML；
/// 点框子本身由 WinUI TextBox 自己接管光标与选区，点框外提交并收起。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>新建文本框默认字号（页内 DIP）。</summary>
    private const double TextBoxDefaultFontSize = 28;

    /// <summary>点击已有文字时，四周多算一点容差（页内 DIP），字小时也好点中。</summary>
    private const double TextBoxHitPadding = 6;

    /// <summary>正在编辑的输入框。null = 当前没在编辑。</summary>
    private TextBox? _textEditBox;

    /// <summary>编辑框所在的宿主 Canvas（提交时整个摘掉）。</summary>
    private Canvas? _textEditHost;

    /// <summary>这次编辑发生在哪一页 / 改的是哪个文字对象（null = 新建）。</summary>
    private PageView? _textEditPage;
    private TextObject? _textEditTarget;

    /// <summary>新建文本框时定下的属性：提交时写进 TextObject，编辑期间不变。</summary>
    private double _textEditX;
    private double _textEditY;
    private double _textEditFontSize = TextBoxDefaultFontSize;
    private string _textEditFont = "STKaiti";
    private uint _textEditArgb = 0xFF1E1B17;

    /// <summary>文本框工具下按在纸面上（笔 / 鼠标）；触摸不进来，留给滚动。</summary>
    private void TextToolPointerDown(Windows.Foundation.Point view)
    {
        // 正在编辑时点别处：先把当前内容收下，这一下只负责结束，不顺手再新建一个框。
        if (_textEditBox is not null)
        {
            CommitTextEdit();
            return;
        }

        if (_active is not { } session || !LicenseGate.CanEdit) return;

        PageView? page = null;
        foreach (var p in session.Pages)
        {
            if (PosInFrame(p, view)) { page = p; break; }
        }

        if (page is null) return;

        var local = ToPagePoint(page, view);

        // 从后往前找（后加的字盖在上面）：点在已有文字上 = 改字（含美化出来的文字）
        for (var i = page.Texts.Count - 1; i >= 0; i--)
        {
            var t = page.Texts[i];
            if (local.X >= t.X - TextBoxHitPadding
                && local.X <= t.X + t.BoxWidth + TextBoxHitPadding
                && local.Y >= t.Y - TextBoxHitPadding
                && local.Y <= t.Y + t.BoxHeight + TextBoxHitPadding)
            {
                BeginTextEdit(page, t, local);
                return;
            }
        }

        BeginTextEdit(page, null, local);
    }

    /// <summary>鼠标 / 笔按下的源是不是落在这个输入框里（是就交给 TextBox，别抢）。</summary>
    private bool IsInTextEditor(object? source)
    {
        if (_textEditBox is not { } box) return false;

        var d = source as DependencyObject;
        while (d is not null)
        {
            if (ReferenceEquals(d, box)) return true;
            d = VisualTreeHelper.GetParent(d);
        }

        return false;
    }

    /// <summary>
    /// 打开一个输入框：<paramref name="target"/> 不为 null 是改已有文字，
    /// 为 null 是在 <paramref name="local"/> 处新建。
    /// </summary>
    private void BeginTextEdit(PageView page, TextObject? target, Windows.Foundation.Point local)
    {
        if (_textEditBox is not null) CommitTextEdit();

        var fontSize = target is { FontSize: > 0 }
            ? Math.Clamp(target.FontSize, 8, 200)
            : TextBoxDefaultFontSize;
        var font = target is not null
            ? BeautifyFonts.Resolve(target.Font)
            : BeautifyFonts.Resolve(_beautifyFont);
        var color = target is not null ? target.Color : PenColorForTheme;

        _textEditFontSize = fontSize;
        _textEditFont = font;

        // 新建：字框左上角落在笔尖处，文字竖着大致以落点为中线。
        // 已有：位置沿用原对象，提交时 X/Y 不动。
        double left, top;
        if (target is not null)
        {
            _textEditX = target.X;
            _textEditY = target.Y;
            _textEditArgb = target.Argb;
            left = target.X - 4;
            top = target.Y + fontSize * 0.05 - 2;
        }
        else
        {
            _textEditX = local.X;
            _textEditY = local.Y - fontSize * 0.55;
            var c = color;
            _textEditArgb = ((uint)c.A << 24) | ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
            left = _textEditX - 4;
            top = _textEditY + fontSize * 0.05 - 2;
        }

        var box = new TextBox
        {
            Text = target?.Text ?? "",
            FontFamily = new FontFamily(BeautifyFonts.XamlFamily(font)),
            FontSize = fontSize,
            Foreground = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x4A, 0x62, 0xD0)),
            BorderThickness = new Thickness(1.5),
            Background = new SolidColorBrush(Color.FromArgb(0x12, 0x4A, 0x62, 0xD0)),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(3, 0, 3, 1),
            MinWidth = 180,
            MinHeight = 0,
            AcceptsReturn = false,
            TextWrapping = TextWrapping.NoWrap,
            PlaceholderText = "输入文字",
            IsSpellCheckEnabled = false,
            UseSystemFocusVisuals = false,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            VerticalContentAlignment = VerticalAlignment.Top
        };

        var host = new Canvas();
        Canvas.SetZIndex(host, 80);
        Canvas.SetLeft(box, left);
        Canvas.SetTop(box, top);
        host.Children.Add(box);
        page.Frame.Children.Add(host);

        // 改已有文字：先把原文字块藏起来，免得框里字和底下的字叠成重影
        if (target is not null && page.TextNodes.TryGetValue(target, out var oldNode))
            oldNode.Visibility = Visibility.Collapsed;

        _textEditBox = box;
        _textEditHost = host;
        _textEditPage = page;
        _textEditTarget = target;

        box.KeyDown += TextEditBox_KeyDown;
        box.LostFocus += TextEditBox_LostFocus;

        // 等布局把 TextBox 进树之后再聚焦；直接 Focus 有时焦点会被页面后的处理抢走
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!ReferenceEquals(_textEditBox, box)) return;
            try
            {
                box.Focus(FocusState.Programmatic);
                box.SelectionStart = box.Text.Length;
            }
            catch { /* 焦点拿不到也能继续点进去打字 */ }
        });

        InkProbe.Log($"TEXTBOX begin page={page.Index} mode={(target is null ? "new" : "edit")} "
                     + $"at=({_textEditX:F0},{_textEditY:F0}) fs={fontSize:F1} font={font}");
    }

    private void TextEditBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (sender is not TextBox box || !ReferenceEquals(box, _textEditBox)) return;

        // 单行文本框：回车 / Esc 都是「写好了」。输入法组字时的回车由输入法先吃掉，不会走到这里。
        if (e.Key is VirtualKey.Enter or VirtualKey.Escape)
        {
            e.Handled = true;
            CommitTextEdit();
        }
    }

    private void TextEditBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, _textEditBox)) return;

        // 延迟一拍再提交：点纸面空白时，若焦点先走（LostFocus 同步到），
        // 紧接着的 PointerPressed 会以为「现在没在编辑」，把这一下又新建一个框。
        // 交给下一轮消息循环，PointerPressed 有时间先把「正在编辑 → 收尾」吃掉。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (ReferenceEquals(sender, _textEditBox)) CommitTextEdit();
        });
    }

    /// <summary>
    /// 提交当前编辑：把框里的字写回页面文字对象（新建 / 替换 / 清空删除），
    /// 记一步撤销并标脏。没在编辑时调用是空操作。
    /// </summary>
    private void CommitTextEdit()
    {
        if (_textEditBox is not { } box || _textEditPage is not { } page) return;

        var target = _textEditTarget;
        var host = _textEditHost;

        // 先清状态：卸框 / 重绘会触发焦点变化，回调再进来必须直接返回
        _textEditBox = null;
        _textEditHost = null;
        _textEditPage = null;
        _textEditTarget = null;

        box.KeyDown -= TextEditBox_KeyDown;
        box.LostFocus -= TextEditBox_LostFocus;

        if (host is not null)
        {
            try { page.Frame.Children.Remove(host); }
            catch { /* 页面已经拆掉时可能已不在树里 */ }
        }

        if (target is not null && page.TextNodes.TryGetValue(target, out var oldNode))
            oldNode.Visibility = Visibility.Visible;

        var text = (box.Text ?? "").Trim();

        // 空内容：新建当没发生；改已有 = 把这段文字删掉
        if (text.Length == 0)
        {
            if (target is null) return;

            page.Texts.Remove(target);
            RenderTexts(page);

            if (!_suppressUndo)
            {
                Record(new UndoStep
                {
                    Page = page.Index,
                    TextRemoved = [target]
                });
            }

            MarkDirty(page.Index);
            ClearLasso();
            InkProbe.Log($"TEXTBOX delete page={page.Index} '{target.Text}'");
            return;
        }

        if (target is not null)
        {
            // 换一个新对象而不是原地改 Text：撤销栈的语义是「TextAdded 撤掉、TextRemoved 加回」，
            // 和改字（CharPick）同一条约定；Clone 会带上原笔迹备份（若这是美化文字）。
            var replacement = target.Clone();
            replacement.Text = text;
            var fs = replacement.FontSize > 0 ? replacement.FontSize : TextBoxDefaultFontSize;
            replacement.FontSize = fs;
            replacement.Width = Math.Max(1, EmWidth(text) * fs);
            replacement.Height = fs;
            replacement.FitWidth = replacement.Width;
            replacement.FitFontSize = fs;

            page.Texts.Remove(target);
            page.Texts.Add(replacement);
            RenderTexts(page);

            if (!_suppressUndo)
            {
                Record(new UndoStep
                {
                    Page = page.Index,
                    TextAdded = [replacement],
                    TextRemoved = [target]
                });
            }

            MarkDirty(page.Index);
            ClearLasso();
            InkProbe.Log($"TEXTBOX edit page={page.Index} '{target.Text}' -> '{text}' fs={fs:F1}");
            return;
        }

        var fontSize = _textEditFontSize;
        var obj = new TextObject
        {
            Text = text,
            X = _textEditX,
            Y = _textEditY,
            Width = Math.Max(1, EmWidth(text) * fontSize),
            Height = fontSize,
            FontSize = fontSize,
            Font = _textEditFont,
            Argb = _textEditArgb,
            FitWidth = Math.Max(1, EmWidth(text) * fontSize),
            FitFontSize = fontSize
        };

        page.Texts.Add(obj);
        RenderTexts(page);

        if (!_suppressUndo)
        {
            Record(new UndoStep
            {
                Page = page.Index,
                TextAdded = [obj]
            });
        }

        MarkDirty(page.Index);
        ClearLasso();
        InkProbe.Log($"TEXTBOX add page={page.Index} '{text}' fs={fontSize:F1} "
                     + $"at=({obj.X:F0},{obj.Y:F0}) w={obj.Width:F0} font={obj.Font}");
    }
}
