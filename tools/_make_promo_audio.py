# 焦点笔记宣传视频：旁白配音 + 背景音乐生成。
#   python tools/_make_promo_audio.py
# 输出：%TEMP%/fn-promo-audio/ 下的旁白分段 mp3 + music.wav + timeline.json
# timeline.json 供 _make_promo_video.py 读取，按旁白长度决定每幕时长并混音。
import asyncio
import array
import json
import math
import os
import re
import subprocess
import wave

import edge_tts

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
AUD = os.path.join(os.environ["TEMP"], "fn-promo-audio")
FFMPEG = os.path.join(os.environ["APPDATA"], "Python", "Python313",
                      "site-packages", "imageio_ffmpeg", "binaries",
                      "ffmpeg-win-x86_64-v9.0.2.exe")
VOICE = "zh-CN-XiaoxiaoNeural"          # 微软晓晓，中文女声
RATE = "-4%"                            # 稍慢一点，宣传片更稳

# 旁白脚本：key 与视频时间轴的段落一一对应
NARRATION = [
    ("intro",  "焦点笔记，为老师和学生打造的手写笔记软件。"),
    ("s0",     "笔记和试卷按学期归档，缩略图一眼找到，文件夹还能自由排序。"),
    ("s1",     "五种笔型随手切换，压感书写，笔锋随力度自然变化，写完还能一键美化。"),
    ("s2",     "导入 PDF 原卷，直接在上面圈画批注，完成后导出新 PDF 发给学生。"),
    ("s3",     "课堂点名转盘，随机抽取学生，带语音播报，提问分组都能用。"),
    ("s4",     "护眼深色模式，夜间批改不刺眼。"),
    ("outro",  "书写、批注、归档、点名，一切都在一台电脑上完成。焦点笔记。"),
]

# 每段最短停留（秒），旁白比它长就按旁白走
MIN_DUR = {"intro": 2.5, "s0": 4.0, "s1": 4.0, "s2": 4.0,
           "s3": 4.0, "s4": 3.2, "outro": 2.5}
PAD = 0.55  # 旁白结束后留白


def probe_duration(path):
    r = subprocess.run([FFMPEG, "-i", path], capture_output=True, text=True)
    m = re.search(r"Duration:\s*(\d+):(\d+):(\d+\.\d+)", r.stderr)
    if not m:
        raise RuntimeError("无法读取时长: " + path)
    return int(m[1]) * 3600 + int(m[2]) * 60 + float(m[3])


async def synth_all():
    for key, text in NARRATION:
        out = os.path.join(AUD, key + ".mp3")
        comm = edge_tts.Communicate(text, VOICE, rate=RATE)
        await comm.save(out)
        print("tts", key, os.path.getsize(out), "bytes")


# ---------------- 背景音乐：纯合成的轻柔钢琴琶音，无需外部素材 ----------------
SR = 44100

def midi_hz(m):
    return 440.0 * (2.0 ** ((m - 69) / 12.0))

# 和弦进行 C - G - Am - F，每个 4 秒，循环铺满全片
CHORDS = [
    [48, 55, 60, 64, 67],   # C
    [43, 50, 59, 62, 67],   # G
    [45, 52, 57, 60, 64],   # Am
    [41, 48, 53, 57, 60],   # F
]
CHORD_SEC = 4.0
NOTE_SEC = 1.4              # 单音含尾音
STEP = 0.24                 # 琶音间隔


def note_wave(midi):
    """一个音符的波形片段：基频 + 泛音，带衰减包络（音乐盒/钢琴质感）。"""
    n = int(NOTE_SEC * SR)
    buf = array.array("f", [0.0]) * n
    f = midi_hz(midi)
    two_pi_f = 2 * math.pi * f
    attack = int(0.008 * SR)
    for i in range(n):
        t = i / SR
        # 泛音：基频 + 2倍 + 3倍，比例随衰减变化，听感更柔和
        s = (math.sin(two_pi_f * t)
             + 0.28 * math.sin(2 * two_pi_f * t) * math.exp(-t * 2.2)
             + 0.10 * math.sin(3 * two_pi_f * t) * math.exp(-t * 3.5))
        env = (min(1.0, i / attack) if i < attack else 1.0) * math.exp(-t * 1.9)
        buf[i] = s * env
    return buf


def make_music(seconds, out):
    total = int(seconds * SR)
    mix = array.array("f", [0.0]) * total
    cache = {}
    # 预生成所需音符波形
    for ch in CHORDS:
        for m in ch:
            if m not in cache:
                cache[m] = note_wave(m)
    # 逐和弦、逐琶音把音符叠进去（上下行交替）
    chord_idx = 0
    t = 0.0
    while t < seconds:
        ch = CHORDS[chord_idx % len(CHORDS)]
        order = ch if (chord_idx % 2 == 0) else list(reversed(ch))
        for m in order:
            start = int(t * SR)
            w = cache[m]
            for i in range(len(w)):
                pos = start + i
                if pos >= total:
                    break
                mix[pos] += w[i]
            t += STEP
        t = (chord_idx + 1) * CHORD_SEC   # 下一个和弦对齐到整点
        chord_idx += 1
    # 归一化 + 淡入淡出 + 转成 16bit PCM
    peak = max(1e-6, max(abs(x) for x in mix))
    scale = 0.26 / peak                  # 整体压低，给人声留空间
    fade_in = int(1.2 * SR)
    fade_out = int(2.0 * SR)
    pcm = array.array("h")
    for i, x in enumerate(mix):
        v = x * scale
        if i < fade_in:
            v *= i / fade_in
        if i > total - fade_out:
            v *= max(0.0, (total - i) / fade_out)
        pcm.append(int(max(-1.0, min(1.0, v)) * 32767))
    with wave.open(out, "wb") as wf:
        wf.setnchannels(1)
        wf.setsampwidth(2)
        wf.setframerate(SR)
        wf.writeframes(pcm.tobytes())
    print("music", out, os.path.getsize(out) // 1024, "KB")


def build():
    os.makedirs(AUD, exist_ok=True)
    # 1) 旁白
    asyncio.run(synth_all())
    # 2) 每段时长与起始时间
    timeline = []
    cursor = 0.3  # 片头留 0.3s 静音再开声
    for key, text in NARRATION:
        mp3 = os.path.join(AUD, key + ".mp3")
        voice_len = probe_duration(mp3)
        dur = max(MIN_DUR[key], voice_len + PAD)
        timeline.append({"key": key, "text": text, "mp3": mp3,
                         "start": round(cursor, 3), "voice_len": round(voice_len, 3),
                         "dur": round(dur, 3)})
        cursor += dur
    total = round(cursor + 0.6, 3)
    # 3) 背景音乐铺满全片
    make_music(total, os.path.join(AUD, "music.wav"))
    meta = {"total": total, "segments": timeline,
            "music": os.path.join(AUD, "music.wav")}
    with open(os.path.join(AUD, "timeline.json"), "w", encoding="utf-8") as f:
        json.dump(meta, f, ensure_ascii=False, indent=2)
    print("TOTAL", total, "s")
    for s in timeline:
        print(f"  {s['key']:6} start={s['start']:6.2f} voice={s['voice_len']:5.2f} dur={s['dur']:5.2f}")


if __name__ == "__main__":
    build()
