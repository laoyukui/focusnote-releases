"""0.6.0 封面功能自检：造一个临时库（含真实 PDF），跑 --cover-shot 截三张图。

用法：
    python tools/cover_shot.py home      # 首页（PDF 卡片应显示首页缩略图）
    python tools/cover_shot.py new       # 新建对话框（32 张封面网格）
    python tools/cover_shot.py pick      # 更换封面弹窗

库固定落在 %TEMP%\fn06，不碰用户真实库（FOCUSNOTE_LIBRARY 顶掉）。
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
SAMPLE = os.path.join(ROOT, "samples", "测试文档.pdf")
LIB = os.path.join(tempfile.gettempdir(), "fn06")
OUT_DIR = os.path.join(ROOT, "tools")


def entry(title, kind=0, **kw):
    now = "2026-10-27T09:00:00"
    e = {
        "Id": uuid.uuid4().hex[:12],
        "Title": title,
        "Kind": kind,
        "PdfFile": None,
        "ThumbFile": None,
        "CoverId": -1,
        "IsExam": False,
        "Folder": "",
        "Tags": [],
        "CreatedAt": now,
        "UpdatedAt": now,
        "PageCount": 1,
        "LastPage": 0,
        "Paper": "grid",
        "PagePapers": None,
        "Trashed": False,
    }
    e.update(kw)
    return e


def build_library():
    if os.path.isdir(LIB):
        shutil.rmtree(LIB)
    for d in ("notes", "pdfs", "images", "exampdfs", "thumbs"):
        os.makedirs(os.path.join(LIB, d))

    notes = [
        entry("九年级物理 · 电磁感应", UpdatedAt="2026-10-27T08:30:00", CoverId=1),
        entry("课堂随记 2026-10-26", UpdatedAt="2026-10-26T14:00:00"),
        entry("错题整理 · 力学综合", UpdatedAt="2026-10-25T19:20:00"),
        entry("光的折射 · 作图训练", UpdatedAt="2026-10-24T10:00:00"),
    ]

    # 两本 PDF：标题不同，首页缩略图应该能一眼分辨
    for title, stamp in (("人教版九年级物理 上册", "2026-10-27T07:50:00"),
                         ("中考物理实验专题讲义", "2026-10-23T16:10:00")):
        e = entry(title, kind=1, UpdatedAt=stamp, PageCount=3)
        e["PdfFile"] = "pdfs/%s.pdf" % e["Id"]
        shutil.copy(SAMPLE, os.path.join(LIB, e["PdfFile"]))
        notes.append(e)

    with open(os.path.join(LIB, "index.json"), "w", encoding="utf-8") as f:
        json.dump(notes, f, ensure_ascii=False, indent=2)
    with open(os.path.join(LIB, "folders.json"), "w", encoding="utf-8") as f:
        json.dump([], f)
    print("library ->", LIB, len(notes), "notes")


def run(mode):
    out = os.path.join(OUT_DIR, "_cover_%s.png" % mode)
    if os.path.exists(out):
        os.remove(out)

    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
    time.sleep(1.0)

    env = dict(os.environ, FOCUSNOTE_LIBRARY=LIB,
               # 自检不验付费墙：本机若没买过，新建对话框会被许可门禁挡住
               FOCUSNOTE_FORCE_LICENSE="paid")
    proc = subprocess.Popen([EXE, "--cover-shot=%s|%s" % (out, mode)], env=env)

    # home 模式要先补 PDF 缩略图再解码，留够时间
    deadline = time.time() + (24 if mode == "home" else 16)
    while time.time() < deadline:
        if os.path.exists(out) and os.path.getsize(out) > 4096:
            time.sleep(0.6)
            break
        if proc.poll() is not None:
            print("APP EXITED early code=", proc.returncode)
            break
        time.sleep(0.5)

    subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)

    if os.path.exists(out):
        print("shot ->", out, os.path.getsize(out), "bytes")
    else:
        print("NO SHOT")
        return 1
    return 0


if __name__ == "__main__":
    mode = sys.argv[1] if len(sys.argv) > 1 else "home"
    keep = "--keep" in sys.argv
    if not os.path.exists(EXE):
        print("missing exe:", EXE)
        sys.exit(2)
    if not keep:
        build_library()
    sys.exit(run(mode))
