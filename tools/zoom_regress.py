# 缩放优化回归：可靠地等「完成标记」，并区分「正常跑完」与「合成层崩溃」。
# 用法：python tools/zoom_regress.py <探针参数> <完成标记> [超时秒]
import os
import shutil
import subprocess
import sys
import time

ARG = sys.argv[1]
DONE = sys.argv[2]
TIMEOUT = int(sys.argv[3]) if len(sys.argv) > 3 else 90

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
TMPLIB = os.path.join(os.environ.get("TEMP", "."), "fn_zoomreg_lib")
LOG = os.path.join(os.environ.get("LOCALAPPDATA", "."), "FocusNote", "ink.log")

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)
shutil.rmtree(TMPLIB, ignore_errors=True)
os.makedirs(TMPLIB, exist_ok=True)

env = dict(os.environ)
env["FOCUSNOTE_LIBRARY"] = TMPLIB
env["FOCUSNOTE_FORCE_LICENSE"] = "paid"
env["FOCUSNOTE_FORCE_NOPEN"] = "1"
env["FOCUSNOTE_TILE_PDF"] = os.path.join(ROOT, "samples", "截图用-九年级物理.pdf")
env["FOCUSNOTE_BITMAP_LOG"] = "1"
try:
    open(LOG, "w").close()
except OSError:
    pass

proc = subprocess.Popen([EXE, ARG], env=env,
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
print("启动", ARG, "等待标记:", DONE)

deadline = time.time() + TIMEOUT
text = ""
done = False
while time.time() < deadline:
    try:
        text = open(LOG, "r", encoding="utf-8", errors="ignore").read()
    except OSError:
        pass
    if DONE in text:
        done = True
        break
    if proc.poll() is not None:
        code = proc.returncode
        print("APP EXITED code=", code, "3221226107=合成层崩溃")
        break
    time.sleep(0.5)

print("--- 关键日志 ---")
for line in text.splitlines():
    if any(k in line for k in ("-STRESS", "TILE-DEMO", "ZOOM-PERF", "PDF-NEW",
                                "DARK", "fail", "done", "崩溃", "UNHANDLED")):
        print(line)

if proc.poll() is None:
    proc.kill()
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)

crashed = proc.poll() is not None and proc.returncode not in (0, 1)
print("RESULT:", "OK" if done and not crashed else ("CRASH" if crashed else "NO-MARK"))
sys.exit(0 if done and not crashed else 1)
