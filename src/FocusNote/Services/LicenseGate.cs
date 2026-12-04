using System;
using System.Threading.Tasks;

namespace FocusNote.Services;

/// <summary>
/// 授权来源的统一契约。目前只有「微软商店买断」一个实现。
/// 将来若要接授权码或自建账号，只需写一个新实现并在启动时 Register 一次，
/// 全应用的授权判定都走 LicenseGate，不必再翻遍 MainWindow 里散落的调用点。
/// </summary>
internal interface ILicenseProvider
{
    LicenseState State { get; }
    int TrialDaysLeft { get; }
    bool IsPaid { get; }
    bool IsTrial { get; }
    bool IsExpired { get; }
    bool CanEdit { get; }
    string PriceText { get; }
    event Action? StateChanged;
    Task RefreshAsync();
    Task<bool> RequestPurchaseAsync();
}

/// <summary>
/// 当前实现：逐项委托给 StoreService，行为与抽取前完全一致，不新增任何网络请求。
/// 保留 StoreService 的「查不到或断网一律按已购买」降级策略，避免授权服务故障把课堂锁死。
/// </summary>
internal sealed class StoreLicenseProvider : ILicenseProvider
{
    public static StoreLicenseProvider Instance { get; } = new();

    private StoreLicenseProvider() { }

    public LicenseState State => StoreService.State;
    public int TrialDaysLeft => StoreService.TrialDaysLeft;
    public bool IsPaid => StoreService.IsPaid;
    public bool IsTrial => StoreService.IsTrial;
    public bool IsExpired => StoreService.IsExpired;
    public bool CanEdit => StoreService.CanEdit;
    public string PriceText => StoreService.PriceText;

    public event Action? StateChanged
    {
        add => StoreService.StateChanged += value;
        remove => StoreService.StateChanged -= value;
    }

    public Task RefreshAsync() => StoreService.RefreshAsync();
    public Task<bool> RequestPurchaseAsync() => StoreService.RequestPurchaseAsync();
}

/// <summary>
/// 授权判定门面。应用内所有「能不能写 / 是不是已购 / 还剩几天」都读这里。
/// 默认仍是商店授权；换源时只改 Register 一处，界面与书写链路不用动。
/// </summary>
internal static class LicenseGate
{
    private static event Action? _stateChanged;
    private static readonly Action Relay = () => _stateChanged?.Invoke();
    private static ILicenseProvider _current = StoreLicenseProvider.Instance;

    static LicenseGate()
    {
        // 先把当前来源的变化转发出去；换源时由 Register 重新挂接，不会出现订阅落在旧来源上的情况。
        _current.StateChanged += Relay;
    }

    /// <summary>当前生效的授权来源，供「我的授权」页显示说明文字用。</summary>
    public static ILicenseProvider Current => _current;

    /// <summary>替换授权来源。仅在应用启动、授权初始化之前调用。</summary>
    public static void Register(ILicenseProvider provider)
    {
        var next = provider ?? throw new ArgumentNullException(nameof(provider));
        if (ReferenceEquals(_current, next)) return;

        _current.StateChanged -= Relay;
        _current = next;
        _current.StateChanged += Relay;
        _stateChanged?.Invoke();
    }

    public static LicenseState State => _current.State;
    public static int TrialDaysLeft => _current.TrialDaysLeft;
    public static bool IsPaid => _current.IsPaid;
    public static bool IsTrial => _current.IsTrial;
    public static bool IsExpired => _current.IsExpired;
    public static bool CanEdit => _current.CanEdit;
    public static string PriceText => _current.PriceText;

    public static event Action? StateChanged
    {
        add => _stateChanged += value;
        remove => _stateChanged -= value;
    }

    public static Task RefreshAsync() => _current.RefreshAsync();
    public static Task<bool> RequestPurchaseAsync() => _current.RequestPurchaseAsync();
}
