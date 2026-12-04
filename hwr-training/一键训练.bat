@echo off
cd /d "%~dp0"
set PY=C:/Users/laoyu/.workbuddy/binaries/python/versions/3.13.12/python.exe

echo ============================================
echo   FocusNote handwriting finetune (local)
echo ============================================
echo.

if not exist "%PY%" (
  echo [ERROR] Python not found: %PY%
  pause
  exit /b 1
)

echo [1/3] Check sample data...
"%PY%" -c "import glob; fs=[f for f in glob.glob('userdata/*.json') if '_smoketest' not in f]; print('sample files:', len(fs)); exit(0 if fs else 1)"
if errorlevel 1 (
  echo.
  echo [HINT] No sample data found in userdata folder.
  echo   1. Open the sampler HTML file in a browser
  echo   2. Write with the pen, 5-10 times per character
  echo   3. Click Export JSON and put the file into userdata
  echo.
  pause
  exit /b 1
)

echo.
echo [2/3] Verify data and preprocessing...
"%PY%" finetune_local.py --verify
if errorlevel 1 (
  echo [ERROR] Verification failed
  pause
  exit /b 1
)

echo.
echo [3/3] Finetune on CPU, may take a few minutes...
"%PY%" finetune_local.py --epochs 12 --lr 1e-4
if errorlevel 1 (
  echo [ERROR] Training failed
  pause
  exit /b 1
)

echo.
echo ============================================
echo   Done. Model: checkpoints\ochwpro-finetuned.onnx
echo   Please send the val_acc numbers to the assistant.
echo ============================================
pause
