using FocusNote.Services;
using Microsoft.UI.Xaml;
using Windows.UI.Input.Inking;

namespace FocusNote;

/// <summary>
/// 一键清除本页墨迹（0.9.12x）。入口在橡皮的弹窗里（见 MainWindow.EraserSize.cs 的
/// <c>BuildClearInkRow</c>）—— 橡皮擦一笔，这一行是它的「整页版」。
///
/// <para><b>和「清空本页」的区别（那个在工具栏右侧，别搞混）：</b>
/// <see cref="MainWindow.Clear_Click"/> 是「这页不要了」—— 所有图层的笔迹、
/// 手写美化出来的文字、插入的图片一起删，而且先弹一次确认。
/// 这里是课堂上更高频的那个动作：讲完一页，笔迹擦干净接着写。
/// 所以只清<b>墨迹</b>（所有图层 + 胶带 + 激光笔迹），
/// 美化文字和图片原样留着，也不弹确认 —— 点一下立刻生效。</para>
///
/// <para><b>为什么敢不确认：</b>整页笔迹记成一步撤销，
/// Ctrl+Z（或工具栏的撤销）一次就全回来，见 <see cref="UndoStep.RemovedByLayer"/>。</para>
///
/// <para><b>为什么不复用 <see cref="UndoStep.Removed"/>：</b>那条路只带一个 LayerId，
/// 撤销时会把所有层的笔迹一起倒进当前活动层 —— 一层变多层的错乱。
/// 这里按「层 Id → 那层的笔」记账，撤销时各回各家。</para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>橡皮弹窗里那一行调用的入口：清掉当前这一页的墨迹。</summary>
    private void ClearCurrentPageInk()
    {
        if (_active is null) return;
        ClearPageInk(PageOf(_pageIndex));
    }

    /// <summary>
    /// 清掉一页的所有墨迹（所有图层的笔迹 + 胶带 + 激光），文字对象和图片不动。
    /// </summary>
    private void ClearPageInk(PageView? page)
    {
        if (_active is null || page is null) return;

        // 套索 / 缩放框里握着的是旧笔迹的引用，等笔删掉再收，那些引用就成了死对象
        //（ResetStrokeMovePreview 还会去动它们的位置），所以先收干净。
        ClearLasso();
        HideSnapHandles();

        // 逐层收集。只认已经装载过存档的层：容器没建、或者还没把存档装进来的层，
        // 容器里根本没有笔 —— 硬清一次会让它存盘时写进一个空的 ISF，
        // 原笔迹从文件里消失却撤销不回来。
        var removed = new Dictionary<string, List<InkStroke>>();
        var total = 0;

        foreach (var layer in page.Layers)
        {
            if (!layer.InkLoaded || layer.Container is not { } box) continue;

            var strokes = box.GetStrokes().ToList();
            if (strokes.Count == 0) continue;

            removed[layer.Id] = strokes;
            total += strokes.Count;
        }

        // 胶带在墨迹层里就是几笔色带（见 MainWindow.Tape.cs 顶部说明），
        // 清墨迹必然把它带走。只清笔不删对象，会留下一段「看不见但还在」的胶带
        //（贴纸层只在「已掀开」时画虚线框），所以对象一起删，撤销时靠 TapeChanges 放回来。
        var tapes = page.Tapes.ToList();

        if (total == 0 && tapes.Count == 0)
        {
            // 没有可清的：只剩激光笔迹也有可能，顺手收掉（激光不入存档、不可撤销）
            ClearLaserLayer(page);
            return;
        }

        // 自动美化可能正在跑：它拿的是清空之前的笔画快照，回来会把文字摆到空页上。
        // 和 Clear_Click 同一套处理。
        _beautifyTimer?.Stop();
        _beautifyPage = null;
        _beautifyEpoch++;

        Record(new UndoStep
        {
            Page = page.Index,

            // LayerId 留空：这一步的笔迹按 RemovedByLayer 各自归位，
            // 不走 LayerId → 当前层那条兜底
            RemovedByLayer = removed,

            // 胶带按「删除」记：Before 有值、After 为 null，撤销时放回去
            TapeChanges = [.. tapes.Select(t => new TapeChange(t, t.Clone(), null))]
        });

        // 只清刚刚记过账的那些层 —— 没记账的层（没装载）一律不碰，
        // 免得 Clear 出来的空容器在存盘时覆盖掉文件里的原笔迹。
        foreach (var layer in page.Layers)
        {
            if (!removed.ContainsKey(layer.Id)) continue;
            layer.Container?.Clear();
        }

        foreach (var tape in tapes)
        {
            page.Tapes.Remove(tape);
            page.TapeNodes.Remove(tape);
        }
        if (tapes.Count > 0) RenderTapes(page);

        ClearLaserLayer(page);

        // 笔迹没了，这些按笔画 Id 记的账就永远对不上任何一笔。
        // BeautifySettled 尤其要清：新写的笔万一撞到旧 Id，会被当成「已经判定过」
        // 而永远不美化（Clear_Click 里同一个道理）。
        page.RestoredIds.Clear();
        page.BeautifySettled.Clear();

        MarkDirty(page.Index);

        InkProbe.Log($"CLEARINK page={page.Index + 1} strokes={total} "
                     + $"layers={removed.Count} tapes={tapes.Count}");
    }
}
