using System;
using Microsoft.UI.Xaml.Controls;
using FocusNote.Services;

namespace FocusNote;

/// <summary>
/// 一次性实验（2026-11-05）：验证微软实验版 SDK 的「自定义干燥」
/// （ActivateCustomDrying / InkSynchronizer）能不能把「笔还没抬起来」的湿墨
/// 也交给应用自己画。如果可以，就能真正实现「按住不动直接变成规则形状」，
/// 不用再靠同色线覆盖手绘线。
///
/// <para>
/// 隔离保证：只有带 --dry-probe 启动时 DryProbeEnabled 才为 true。
/// 正常双击打开的应用，下面每个方法第一行就 return，书写路径一行都不变。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>由 App.OnLaunched 在创建窗口之前设置，之后只读。</summary>
    internal static bool DryProbeEnabled { get; set; }

    /// <summary>实验 2：把 InkCanvas 整层设为透明，看湿墨是否跟着消失、笔是否照收。</summary>
    internal static bool HideProbeEnabled { get; set; }

    private Microsoft.UI.Xaml.Controls.InkSynchronizer? _drySync;

    /// <summary>
    /// 必须在 InkCanvas 加入可视树 / Loaded 之前调用，否则系统会抛
    /// E_ILLEGAL_METHOD_CALL (0x8000000E)。调用后 InkCanvas 不再自己渲染墨迹，
    /// 由应用通过 InkSynchronizer.BeginDry/EndDry 接管。
    /// </summary>
    private void DryProbeActivate(InkCanvas ink, string tag)
    {
        if (HideProbeEnabled)
        {
            // 关键假设：整层透明后，系统画的湿墨是否也一起消失？笔还收得到吗？
            // 抬笔（StrokesCollected）时恢复不透明，看干墨能不能无缝回来。
            // 0 会让 InkCanvas 完全不接笔（连 StrokeStarted 都没有，实测）；
            // 0.01 能既藏住湿墨又保住输入。这里再验证：落笔那一刻才切换，
            // 会不会把正在进行中的这一笔打断。
            ink.InkPresenter.StrokeInput.StrokeStarted += (_, _) =>
            {
                ink.Opacity = 0.01;
                InkProbe.Log($"HIDEPROBE hide-on-down tag={tag}");
            };
            ink.InkPresenter.StrokesCollected += (_, _) =>
            {
                ink.Opacity = 1;
                InkProbe.Log($"HIDEPROBE restored tag={tag}");
            };
            InkProbe.Log($"HIDEPROBE armed tag={tag}");
        }

        if (!DryProbeEnabled) return;

        try
        {
            _drySync = ink.InkPresenter.ActivateCustomDrying();
            InkProbe.Log($"DRYPROBE activate ok={_drySync is not null} tag={tag}");

            // 抬笔后的笔画是否还照常收进来：决定这条路会不会把整个书写体系弄坏
            ink.InkPresenter.StrokesCollected += (_, e) =>
                InkProbe.Log($"DRYPROBE collected count={e.Strokes.Count}");
        }
        catch (Exception ex)
        {
            InkProbe.Log($"DRYPROBE activate FAIL {ex.GetType().Name} h=0x{ex.HResult:X8} {ex.Message}");
        }
    }
}
