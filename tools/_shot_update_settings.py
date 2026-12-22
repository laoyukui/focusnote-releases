# 用自包含产物打开设置面板并抓屏，核对「检查更新」这一行没有把设置页挤坏。
#   python tools/_shot_update_settings.py <exe> <out.png>
import os
import subprocess
import sys
import time

from PIL import ImageGrab

EXE = sys.argv[1]
OUT = sys.argv[2]

subprocess.run(["taskkill", "/F", "/IM", "FocusNote.exe"], capture_output=True)
time.sleep(1.0)
env = os.environ.copy()
env["FOCUSNOTE_LIBRARY"] = os.path.join(os.environ["TEMP"], "fn-margin-lib")
env["FOCUSNOTE_PROBE_LOG"] = os.path.join(os.environ["TEMP"], "fn-update-settings.log")
proc = subprocess.Popen([EXE, "--settings-dialog"], env=env)
time.sleep(10)
if proc.poll() is not None:
    print("APP EXITED", proc.returncode)
    sys.exit(1)
ImageGrab.grab().save(OUT)
print("saved", OUT)
