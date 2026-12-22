# 给说明书截图造一套**完全虚构**的演示笔记库，绝不使用真实用户数据。
# 输出目录固定为 %TEMP%\fn-manual-lib，可被 _capture_manual.py 直接引用。
import json
import os
import shutil

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LIB = os.path.join(os.environ["TEMP"], "fn-manual-lib")
SAMPLES = os.path.join(ROOT, "samples")


def entry(eid, title, kind=0, folder="", paper="grid", pages=2, pdf=None, tags=None):
    return {
        "Id": eid,
        "Title": title,
        "Kind": kind,
        "PdfFile": pdf,
        "ThumbFile": None,
        "CoverId": -1,
        "IsExam": False,
        "Folder": folder,
        "Tags": tags or [],
        "CreatedAt": "2026-12-01T09:00:00",
        "UpdatedAt": "2026-12-08T15:30:00",
        "PageCount": pages,
        "LastPage": 0,
        "Paper": paper,
        "PagePapers": None,
        "Tint": "cream",
        "MarginL": 0,
        "MarginT": 0,
        "MarginR": 0,
        "MarginB": 0,
        "MarginPaper": "blank",
        "Trashed": False,
    }


def main():
    if os.path.isdir(LIB):
        shutil.rmtree(LIB)
    for sub in ("notes", "pdfs", "images", "exampdfs", "thumbs"):
        os.makedirs(os.path.join(LIB, sub), exist_ok=True)

    # 示例 PDF 由 tools/make-sample-pdf.py 生成，内容是虚构的物理教材/讲义
    shutil.copyfile(os.path.join(SAMPLES, "截图用-九年级物理.pdf"),
                    os.path.join(LIB, "pdfs", "demo-textbook.pdf"))
    shutil.copyfile(os.path.join(SAMPLES, "截图用-实验专题.pdf"),
                    os.path.join(LIB, "pdfs", "demo-lab.pdf"))

    notes = [
        entry("demo-note-01", "示例笔记：光的反射", folder="教学资料", paper="grid", pages=3,
              tags=["示例", "物理"]),
        entry("demo-pdf-01", "示例 PDF：九年级物理", kind=1, folder="教学资料",
              pdf="pdfs/demo-textbook.pdf", pages=2, tags=["示例"]),
        entry("demo-pdf-02", "示例 PDF：实验专题", kind=1, folder="课堂练习",
              pdf="pdfs/demo-lab.pdf", pages=2),
        entry("demo-note-02", "课堂随记（示例）", folder="随记", paper="lined", pages=1),
    ]
    with open(os.path.join(LIB, "index.json"), "w", encoding="utf-8") as f:
        json.dump(notes, f, ensure_ascii=False, indent=2)

    with open(os.path.join(LIB, "folders.json"), "w", encoding="utf-8") as f:
        json.dump(["教学资料", "课堂练习", "随记"], f, ensure_ascii=False)

    with open(os.path.join(LIB, "roster.json"), "w", encoding="utf-8") as f:
        json.dump({
            "ActiveClassId": "demo-class",
            "Classes": [{
                "Id": "demo-class",
                "Name": "示例班级",
                "Students": [f"学生{i:02d}" for i in range(1, 13)],
            }],
        }, f, ensure_ascii=False, indent=2)

    # 中性设置：不写用户的网盘路径、不写 AI Key
    with open(os.path.join(LIB, "settings.json"), "w", encoding="utf-8") as f:
        json.dump({
            "BackupDir": "D:\\演示备份",
            "BackupWithPdf": False,
            "AutoBackup": False,
            "Theme": "Light",
            "HomeView": "cover",
        }, f, ensure_ascii=False, indent=2)

    open(os.path.join(LIB, ".folder-order-v1250"), "w").close()
    print("clean demo library:", LIB)


if __name__ == "__main__":
    main()
