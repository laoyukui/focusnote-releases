using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using FocusNote.Services;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;

namespace FocusNote;

/// <summary>
/// 首页「批量选择 / 清空回收站」的自检（0.9.16）。
///
/// <para>
/// 只做只读验证：切换界面状态、截图、恢复原状，**不会真的删除、移动或清空任何笔记**。
/// 需要真的验证删除结果时，手工在界面上点，别让自检代劳 —— 这个库是用户的教学资料。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>
    /// 依次截三张：常态（右上角只有「选择」）、批量选中两张、
    /// 回收站视图（右上角出现「清空回收站」）。
    /// </summary>
    public async Task BatchShotForTestAsync(string outDir)
    {
        try
        {
            Directory.CreateDirectory(outDir);

            // 自检要落在首页：编辑页开着的话先退回去（启动就带这个参数时一般不会走到）
            if (_active is not null)
            {
                ShowHome();
                await Task.Delay(700);
            }

            await Task.Delay(500);

            // ---- 1) 常态 ----
            ExitBatchMode();
            await Task.Delay(260);
            await ShotAsync(outDir, "01-normal");

            // ---- 2) 批量选择：勾前两张 ----
            BatchSelect_Click(this, new Microsoft.UI.Xaml.RoutedEventArgs());
            await Task.Delay(200);

            var picked = 0;
            foreach (var card in _cardsById.Values)
            {
                if (picked >= 2) break;
                if (card.Entry is { } entry)
                {
                    ToggleBatchSelection(entry);
                    picked++;
                }
            }

            await Task.Delay(320);
            await ShotAsync(outDir, "02-selected");

            InkProbe.Log($"BATCH-SHOT selected={_batchSelected.Count} cards={_cardsById.Count} "
                         + $"moveBtn={BatchMoveButton.Visibility} delBtn={BatchDeleteButton.Visibility} "
                         + $"delText={BatchDeleteButton.Content} done={BatchDoneButton.Visibility}");

            // ---- 2b) 列表视图下的批量选择（同一批勾选，换个排法） ----
            ViewListButton.IsChecked = true;
            await Task.Delay(400);
            await ShotAsync(outDir, "02b-selected-list");
            ViewCoverButton.IsChecked = true;
            await Task.Delay(300);

            // ---- 3) 回收站视图：右上角该出现「清空回收站」 ----
            ExitBatchMode();
            _filter = HomeFilter.Trash;
            _folderFilter = "";
            SectionTitle.Text = "回收站";
            RefreshLibraryUi();
            await Task.Delay(400);
            await ShotAsync(outDir, "03-trash");

            InkProbe.Log($"BATCH-SHOT trashView emptyBtn={EmptyTrashButton.Visibility} "
                         + $"selectBtn={BatchSelectButton.Visibility} "
                         + $"trashCount={NoteLibrary.Current.Notes.Count(n => n.Trashed)}");

            // ---- 收尾：回到「全部笔记」，别把用户留在回收站 ----
            _filter = HomeFilter.All;
            _folderFilter = "";
            SectionTitle.Text = "全部笔记";
            _kindFilter = null;
            TabAll.IsChecked = true;
            RefreshLibraryUi();

            Title = "PROBE BATCH-SHOT done";
        }
        catch (Exception ex)
        {
            InkProbe.Log("BATCH-SHOT fail " + ex);
        }
    }

    /// <summary>把首页主区渲成 PNG。只截 HomeMain（正文区），不截侧栏，省得图太宽。</summary>
    private async Task ShotAsync(string outDir, string name)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(HomeMain);

        var pixels = (await bitmap.GetPixelsAsync()).ToArray();
        var path = Path.Combine(outDir, name + ".png");

        using (var file = File.Create(path))
        {
            var encoder = await BitmapEncoder.CreateAsync(
                BitmapEncoder.PngEncoderId, file.AsRandomAccessStream());

            encoder.SetPixelData(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96, 96, pixels);

            await encoder.FlushAsync();
        }

        InkProbe.Log($"BATCH-SHOT {name} {bitmap.PixelWidth}x{bitmap.PixelHeight} -> {path}");
    }
}
