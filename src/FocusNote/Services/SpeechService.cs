using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;

namespace FocusNote.Services;

/// <summary>
/// 点名语音播报（0.5.0）：走系统自带的 WinRT 语音合成（Windows.Media.SpeechSynthesis），
/// 零 NuGet、零体积增加。实测在**非打包** win32（本项目的形态）下可直接用，
/// 中文系统自带 Huihui / Yaoyao / Kangkang 三个音色。
///
/// 三个必须守住的点：
///  · <see cref="MediaPlayer"/> 一定要字段级持有。写成局部变量会被 GC 回收，
///    表现是「合成成功但没声音」，而且很难查。
///  · 每次播报前先 <see cref="Stop"/>：连续点名时不清上一次会叠音。
///  · 没装中文音色时不要假装成功 —— 降级为静默并让调用方提示一次，
///    否则用户会以为功能坏了。
/// </summary>
public static class SpeechService
{
    private static SpeechSynthesizer? _synth;

    // 字段级持有：MediaPlayer 是 COM 对象，局部变量被回收后播放会静默中断
    private static MediaPlayer? _player;

    // 播放中的数据流也要留着：下一次播报才释放，播放当中 Dispose 会截断声音
    private static SpeechSynthesisStream? _stream;

    /// <summary>有没有可用的中文音色。false 时 <see cref="SpeakAsync"/> 直接返回。</summary>
    public static bool IsAvailable { get; private set; }

    /// <summary>当前音色的显示名（UI 上给用户看，比如 Huihui）。</summary>
    public static string VoiceLabel { get; private set; } = "";

    /// <summary>语速。0.5 慢 ~ 6 快，1 为正常。</summary>
    public static double Rate
    {
        get => _synth?.Options.SpeakingRate ?? 1.0;
        set
        {
            if (_synth is null) return;
            try { _synth.Options.SpeakingRate = Math.Clamp(value, 0.5, 6.0); } catch { }
        }
    }

    /// <summary>可用的中文音色（给下拉/切换用）。</summary>
    public static List<VoiceInformation> ChineseVoices { get; private set; } = [];

    /// <summary>启动时调一次：挑中文音色并建好合成器。失败只是不能播报，不影响别的功能。</summary>
    public static void Init()
    {
        try
        {
            if (_synth is not null) return;

            ChineseVoices = [.. SpeechSynthesizer.AllVoices
                .Where(v => v.Language?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true)];

            _synth = new SpeechSynthesizer();

            // 默认音色不是中文（英文系统）时手动挑一个；一个都没有就只能静默
            var picked = ChineseVoices.FirstOrDefault(v => _synth.Voice?.Id == v.Id)
                         ?? ChineseVoices.FirstOrDefault(v => v.Language.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase))
                         ?? ChineseVoices.FirstOrDefault();

            if (picked is null)
            {
                IsAvailable = false;
                VoiceLabel = "";
                return;
            }

            _synth.Voice = picked;
            VoiceLabel = picked.DisplayName;
            IsAvailable = true;

            // 播报节奏：课堂念名字，比默认稍慢一点点更清楚，但不至于拖沓
            _synth.Options.SpeakingRate = 0.95;
        }
        catch
        {
            IsAvailable = false;
            VoiceLabel = "";
        }
    }

    /// <summary>换音色（列表来自 <see cref="ChineseVoices"/>）。</summary>
    public static void SetVoice(string voiceId)
    {
        if (_synth is null) return;
        var v = ChineseVoices.FirstOrDefault(x => x.Id == voiceId);
        if (v is null) return;
        try
        {
            _synth.Voice = v;
            VoiceLabel = v.DisplayName;
        }
        catch { }
    }

    /// <summary>
    /// 播报一句话。失败静默 —— 点名不该因为 TTS 出问题就中断，
    /// 名字已经显示在转盘上了，声音只是锦上添花。
    /// </summary>
    public static async Task SpeakAsync(string text)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(text)) return;

        Stop();

        try
        {
            var stream = await _synth!.SynthesizeTextToStreamAsync(text);
            _stream = stream;

            _player ??= new MediaPlayer();
            _player.Source = MediaSource.CreateFromStream(stream, stream.ContentType);
            _player.Play();
        }
        catch
        {
            // 合成失败（音色包被卸载、音频设备没了）就当没播，不弹窗打断课堂
        }
    }

    /// <summary>停掉当前播报并释放上一次的数据流。</summary>
    public static void Stop()
    {
        try { _player?.Pause(); } catch { }
        try { if (_player is not null) _player.Source = null; } catch { }
        try { _stream?.Dispose(); } catch { }
        _stream = null;
    }
}
