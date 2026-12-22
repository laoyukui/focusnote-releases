using System.Runtime.InteropServices;
using System.Text;

namespace FocusNote.Services;

/// <summary>
/// 当前进程是不是从 MSIX 包（Microsoft Store 版）里启动的。
///
/// <para>商店版的更新、数据目录等行为和普通安装包不同：商店版不能自己下载并拉起
/// Inno Setup 安装包，否则既绕过了商店更新，也会在用户的电脑上装出第二份焦点笔记。
/// 这里用 AppModel API 判断，而不是看安装路径里有没有 WindowsApps
/// （路径判断在侧载 / 开发环境里不可靠）。</para>
/// </summary>
internal static class Packaging
{
    private const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(
        ref uint packageFullNameLength, StringBuilder? packageFullName);

    public static bool IsPackaged { get; } = Detect();

    private static bool Detect()
    {
        try
        {
            // 自检用：非打包 exe 也能走一遍「商店版」分支
            if (Environment.GetEnvironmentVariable("FOCUSNOTE_FORCE_PACKAGED") == "1")
                return true;

            uint length = 0;
            var rc = GetCurrentPackageFullName(ref length, null);
            return rc == ErrorInsufficientBuffer || rc != AppModelErrorNoPackage && length > 0;
        }
        catch
        {
            // 极老的系统没有这个 API 时按普通安装版处理
            return false;
        }
    }
}
