using System;
using System.Threading.Tasks;
using Windows.Services.Store;

namespace FocusNote.Services;

/// <summary>商店授权四态。Expired = 未购买或试用已结束。</summary>
public enum LicenseState
{
    /// <summary>已买断（IsActive 且非试用）。</summary>
    Purchased,
    /// <summary>试用中（IsActive 且 IsTrial）。</summary>
    Trial,
    /// <summary>未购买或试用已结束（IsActive = false）。</summary>
    Expired,
}

/// <summary>
/// 微软商店买断制授权查询（支持免费试用）。
/// 核心结论：商店本身就是「账号系统 + 收银台 + 订单记录 + 已购验证」，焦点笔记不自建任何账号体系。
///
/// 三态判定（全部来自 StoreAppLicense）：
/// - IsActive &amp;&amp; !IsTrial           → Purchased（全功能）
/// - IsActive &amp;&amp; IsTrial            → Trial（全功能，但显示剩余天数）
/// - !IsActive（或查询到空 license） → Expired（只读：能看能导出，不能新建/书写/批注）
///
/// 降级策略（重要，避免把正常用户锁死）：
/// - 非打包环境（裸 exe / Inno Setup 安装包）下 StoreContext 拿不到真实 license，会抛异常 → 一律按 Purchased 处理，
///   既不打扰开发，也符合「普通安装包本来就没有商店关系」的事实。
/// - 打包环境但查询异常（网络/商店服务临时故障）→ 仍按 Purchased 处理，只记日志。
///   一次性买断的小额商品，不该因为一次查询失败就把用户锁成只读。
///
/// 试用期执行完全由应用自己负责：商店既不卸载也不锁功能，不写这段逻辑等于永久免费。
/// </summary>
internal static class StoreService
{
    /// <summary>
    /// 买断价格显示文本。全应用只在这一处写死，所有横幅、弹窗、授权页都读它。
    /// 2026-11-06：由 ¥9 调整为 ¥19。
    /// 注意：改这里的同时必须先在 Partner Center 把定价改成同一个金额并重新提交认证，
    /// 且要先改后台价再发新版，否则应用内显示与商店收银台会不一致。
    /// </summary>
    public const string PriceText = "¥19";

    private static StoreContext? _ctx;
    private static StoreContext Context
    {
        get
        {
            _ctx ??= StoreContext.GetDefault();
            return _ctx;
        }
    }

    /// <summary>当前授权状态。默认 Purchased = 降级放行，首次查询前不打扰用户。</summary>
    public static LicenseState State { get; private set; } = LicenseState.Purchased;

    /// <summary>试用剩余天数（仅 Trial 态有意义；向上取整，剩几小时也算 1 天）。</summary>
    public static int TrialDaysLeft { get; private set; }

    /// <summary>是否已买断。</summary>
    public static bool IsPaid => State == LicenseState.Purchased;

    /// <summary>是否处于试用期。</summary>
    public static bool IsTrial => State == LicenseState.Trial;

    /// <summary>是否已过期（未购买或试用结束）。</summary>
    public static bool IsExpired => State == LicenseState.Expired;

    /// <summary>能否写入：新建笔记、书写、批注、插入对象。只读态一律 false。</summary>
    public static bool CanEdit => State is LicenseState.Purchased or LicenseState.Trial;

    /// <summary>上一次查询是否来自真实商店环境（false 表示裸 exe / 查询失败降级）。</summary>
    public static bool TrustedQuery { get; private set; } = false;

    public static event Action? StateChanged;

    /// <summary>
    /// 异步查询授权状态。非打包环境或任何异常都降级为 Purchased。
    /// </summary>
    public static async Task RefreshAsync()
    {
        // 自检开关：本机没有真实试用牌照时，用它模拟三态做验收
        //   FOCUSNOTE_FORCE_LICENSE=expired | trial:5 | paid
        if (TryApplyForcedState())
        {
            StateChanged?.Invoke();
            return;
        }

        try
        {
            // 非打包（裸 exe）下 GetAppLicenseAsync 会抛 PlatformNotSupported / 空引用异常
            var license = await Context.GetAppLicenseAsync();
            TrustedQuery = true;

            if (license is { IsActive: true, IsTrial: false })
            {
                State = LicenseState.Purchased;
                TrialDaysLeft = 0;
            }
            else if (license is { IsActive: true, IsTrial: true })
            {
                State = LicenseState.Trial;
                // TrialTimeRemaining 是 TimeSpan；向上取整，避免显示「剩 0 天」但还能用
                var remain = license.TrialTimeRemaining;
                TrialDaysLeft = Math.Max(1, (int)Math.Ceiling(remain.TotalDays));
            }
            else
            {
                State = LicenseState.Expired;
                TrialDaysLeft = 0;
            }

            InkProbe.Log($"STORE license active={license?.IsActive} trial={license?.IsTrial} " +
                         $"remain={license?.TrialTimeRemaining} -> {State} days={TrialDaysLeft}");
            StateChanged?.Invoke();
            return;
        }
        catch (Exception ex)
        {
            InkProbe.Log("STORE query failed (non-packaged or offline), treat as purchased: " + ex.GetType().Name);
            TrustedQuery = false;
            State = LicenseState.Purchased;
            TrialDaysLeft = 0;
            StateChanged?.Invoke();
            return;
        }
    }

    /// <summary>
    /// 自检用：读环境变量强制指定授权态，返回 true 表示已接管、不再查商店。
    /// 只在设置了 FOCUSNOTE_FORCE_LICENSE 时生效，正常用户永远走不到。
    /// </summary>
    private static bool TryApplyForcedState()
    {
        var raw = Environment.GetEnvironmentVariable("FOCUSNOTE_FORCE_LICENSE");
        if (string.IsNullOrWhiteSpace(raw)) return false;

        raw = raw.Trim().ToLowerInvariant();
        if (raw == "expired")
        {
            State = LicenseState.Expired;
            TrialDaysLeft = 0;
        }
        else if (raw.StartsWith("trial"))
        {
            State = LicenseState.Trial;
            var parts = raw.Split(':');
            TrialDaysLeft = parts.Length > 1 && int.TryParse(parts[1], out var d) ? Math.Max(1, d) : 7;
        }
        else
        {
            State = LicenseState.Purchased;
            TrialDaysLeft = 0;
        }

        TrustedQuery = false;
        InkProbe.Log($"STORE forced license -> {State} days={TrialDaysLeft}");
        return true;
    }

    /// <summary>
    /// 拉起商店购买页。成功购买后调用方应再 RefreshAsync 刷新横幅。
    /// 返回是否成功拉起（不代表一定买成了）。
    /// </summary>
    public static async Task<bool> RequestPurchaseAsync()
    {
        try
        {
            var productResult = await Context.GetStoreProductForCurrentAppAsync();
            if (productResult?.Product?.StoreId is { } storeId)
            {
                var result = await Context.RequestPurchaseAsync(storeId);
                InkProbe.Log("STORE purchase status: " + result.Status);
            }
            // 购买后立即刷新，关闭横幅
            await RefreshAsync();
            return true;
        }
        catch (Exception ex)
        {
            InkProbe.Log("STORE purchase failed: " + ex.GetType().Name + " " + ex.Message);
            return false;
        }
    }
}
