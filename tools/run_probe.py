# 通用探针启动器：带临时库跑一个 --xxx 探针，等成功/失败标记或崩溃退出。
# 用法：python tools/run_probe.py <探针参数> <成功标志子串> [等待秒数]
import os
import shutil
import subprocess
import sys
import time

ARG = sys.argv[1]
SUCCESS = sys.argv[2]
TIMEOUT = int(sys.argv[3]) if len(sys.argv) > 3 else 90

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
EXE = os.path.join(ROOT, "src", "FocusNote", "bin", "x64", "Release",
                   "net9.0-windows10.0.19041.0", "win-x64", "FocusNote.exe")
TMPLIB = os.path.join(os.environ.get("TEMP", "."), "fn_runprobe_lib")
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

proc = subprocess.Popen([EXE, ARG], env=env,
                        stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
print("启动", ARG)

deadline = time.time() + TIMEOUT
text = ""
hit = False
while time.time() < deadline:
    try:
        text = open(LOG, "r", encoding="utf-8", errors="ignore").read()
    except OSError:
        pass
    if SUCCESS in text:
        hit = True
        break
    if proc.poll() is not None:
        print("APP EXITED code=", proc.returncode,
              "3221226107=合成层崩溃")
        break
    time.sleep(0.5)

for line in text.splitlines():
    if any(k in line for k in ("-STRESS", "TINT-DEMO", "PDF-NEW", "fail", "done", SUCCESS.split()[0])):
        print(line)

print("RESULT:", "OK" if hit else "NO-MARK")
proc.kill()
subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
sys.exit(0 if hit else 1)
