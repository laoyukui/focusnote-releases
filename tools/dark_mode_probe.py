# 深色模式自检：启动 app 跑 --dark-mode-probe，核对纸底/墨色/可逆/导出。
# 用临时库，绝不碰真实笔记；跑完把 ink.log 里 DARK-PROBE 的结果打出来。
import os
import shutil
import subprocess
import time

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
TMPLIB = os.path.join(os.environ.get("TEMP", "."), "fn_dark_probe_lib")
LOG = os.path.join(os.environ.get("LOCALAPPDATA", "."), "FocusNote", "ink.log")

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)
shutil.rmtree(TMPLIB, ignore_errors=True)
os.makedirs(TMPLIB, exist_ok=True)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = TMPLIB
env["FOCUSNOTE_FORCE_LICENSE"] = "paid"
env["FOCUSNOTE_FORCE_NOPEN"] = "1"
try:
    open(LOG, "w").close()
except OSError:
    pass

out = open(os.path.join(os.environ.get("TEMP", "."), "dark_probe_stdout.txt"), "wb")
proc = subprocess.Popen([EXE, "--dark-mode-probe"], env=env, stdout=out, stderr=out)
print("启动 --dark-mode-probe，等待 DARK-PROBE 结果...")

deadline = time.time() + 90
text = ""
while time.time() < deadline:
    try:
        with open(LOG, "r", encoding="utf-8", errors="ignore") as f:
            text = f.read()
    except OSError:
        pass
    if ("DARK-PROBE light=" in text or "DARK-PROBE fail" in text
            or "DARK-PROBE refuse" in text or "DARK-PROBE open fail" in text):
        break
    if proc.poll() is not None:
        print("app 退出，code=", proc.returncode,
              "(3221226107 = 0xC000027B 合成层崩溃)")
        break
    time.sleep(1.0)

for line in text.splitlines():
    if "DARK-PROBE" in line or "INK-THEME" in line:
        print(line)

print("\n--- 完整 ink.log 末尾 ---")
print("\n".join(text.splitlines()[-25:]))
proc.kill()
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
