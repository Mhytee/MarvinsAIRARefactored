"""
MAIRA XTTS Runtime Installer (Bootstrap)
=========================================
Launched by MAIRA after extracting the small bootstrap zip.

This script reads bootstrap_manifest.json from the runtime root and:
  1. Installs lightweight bootstrap requirements (websockets, huggingface_hub)
  2. Installs pinned torch + torchaudio from the PyTorch index
  3. Installs the pinned Coqui TTS package
  4. Installs the pinned transformers package
  5. Installs numpy (if not already present as a torch dependency)
  6. Downloads the XTTS v2 model from Hugging Face
  7. Verifies that all critical imports work
  8. Verifies the model directory contains config.json

Progress is printed to stdout with timestamps so MAIRA can capture and display it.
Exit code 0 = success, non-zero = failure.

Usage (called by MAIRA automatically):
  python/python.exe service/install_runtime.py
"""

import json
import os
import subprocess
import sys
import time

# ──────────────────────────────────────────────────────────────────────
# Helpers
# ──────────────────────────────────────────────────────────────────────

def log(message: str) -> None:
    """Print a timestamped log line to stdout (captured by MAIRA)."""
    ts = time.strftime("%H:%M:%S")
    print(f"[{ts}] {message}", flush=True)


def run_pip(python_exe: str, args: list[str], stage_label: str) -> None:
    """Run a pip command via the private python.exe and fail on error."""
    cmd = [python_exe, "-m", "pip", "install", "--no-warn-script-location"] + args

    log(f"  Command: {' '.join(cmd)}")

    result = subprocess.run(
        cmd,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
    )

    # Print pip output for diagnostics (MAIRA captures stdout)
    if result.stdout:
        for line in result.stdout.strip().splitlines():
            log(f"  [pip] {line}")

    if result.returncode != 0:
        log(f"[FATAL] {stage_label} failed with exit code {result.returncode}")
        sys.exit(1)


# ──────────────────────────────────────────────────────────────────────
# Main installer
# ──────────────────────────────────────────────────────────────────────

def main() -> None:
    log("=" * 60)
    log("MAIRA XTTS Runtime Installer – Bootstrap")
    log("=" * 60)

    # ── Resolve paths ──
    # This script lives in {RuntimeRoot}/service/install_runtime.py
    script_dir = os.path.dirname(os.path.abspath(__file__))
    runtime_root = os.path.normpath(os.path.join(script_dir, ".."))
    manifest_path = os.path.join(runtime_root, "bootstrap_manifest.json")

    log(f"Runtime root    : {runtime_root}")
    log(f"Manifest path   : {manifest_path}")

    # ── Load bootstrap manifest ──
    if not os.path.isfile(manifest_path):
        log(f"[FATAL] bootstrap_manifest.json not found at: {manifest_path}")
        sys.exit(1)

    with open(manifest_path, "r", encoding="utf-8") as f:
        manifest = json.load(f)

    log(f"Runtime version : {manifest.get('runtimeVersion', '?')}")
    log(f"Python version  : {manifest.get('pythonVersion', '?')}")

    # ── Resolve python.exe path ──
    python_exe_rel = manifest.get("pythonExePath", "python/python.exe")
    python_exe = os.path.join(runtime_root, python_exe_rel.replace("/", os.sep))

    if not os.path.isfile(python_exe):
        log(f"[FATAL] python.exe not found at: {python_exe}")
        sys.exit(1)

    log(f"Python exe      : {python_exe}")

    # ── Read pinned versions from manifest ──
    torch_version = manifest.get("torchVersion", "2.8.0+cu128")
    torchaudio_version = manifest.get("torchaudioVersion", "2.8.0+cu128")
    tts_package_name = manifest.get("ttsPackageName", "coqui-tts")
    tts_package_version = manifest.get("ttsPackageVersion", "0.25.3")
    transformers_version = manifest.get("transformersVersion", "4.46.2")
    torch_index_url = manifest.get("torchIndexUrl", "https://download.pytorch.org/whl/cu128")
    bootstrap_req_file = manifest.get("pipBootstrapRequirementsFile", "service/requirements_bootstrap.txt")
    hf_repo_id = manifest.get("huggingFaceRepoId", "coqui/XTTS-v2")
    hf_revision = manifest.get("huggingFaceRevision", "main")
    model_target_dir = manifest.get("modelTargetDir", "model")

    bootstrap_req_path = os.path.join(runtime_root, bootstrap_req_file.replace("/", os.sep))
    model_dir = os.path.join(runtime_root, model_target_dir)

    # ================================================================
    # Stage 1: Install bootstrap requirements (websockets, huggingface_hub)
    # ================================================================
    log("")
    log("[Stage 1/7] Installing bootstrap requirements...")

    if not os.path.isfile(bootstrap_req_path):
        log(f"[FATAL] requirements_bootstrap.txt not found at: {bootstrap_req_path}")
        sys.exit(1)

    run_pip(python_exe, ["-r", bootstrap_req_path], "Bootstrap requirements")
    log("[Stage 1/7] Bootstrap requirements installed.")

    # ================================================================
    # Stage 2: Install torch from the PyTorch index
    # ================================================================
    log("")
    log(f"[Stage 2/7] Installing torch=={torch_version}...")

    run_pip(
        python_exe,
        [f"torch=={torch_version}", "--index-url", torch_index_url],
        "torch",
    )
    log(f"[Stage 2/7] torch=={torch_version} installed.")

    # ================================================================
    # Stage 3: Install torchaudio from the PyTorch index
    # ================================================================
    log("")
    log(f"[Stage 3/7] Installing torchaudio=={torchaudio_version}...")

    run_pip(
        python_exe,
        [f"torchaudio=={torchaudio_version}", "--index-url", torch_index_url],
        "torchaudio",
    )
    log(f"[Stage 3/7] torchaudio=={torchaudio_version} installed.")

    # ================================================================
    # Stage 4: Install Coqui TTS package
    # ================================================================
    log("")
    log(f"[Stage 4/7] Installing {tts_package_name}=={tts_package_version}...")

    run_pip(python_exe, [f"{tts_package_name}=={tts_package_version}"], "Coqui TTS")
    log(f"[Stage 4/7] {tts_package_name}=={tts_package_version} installed.")

    # ================================================================
    # Stage 5: Install transformers + numpy
    # ================================================================
    log("")
    log(f"[Stage 5/7] Installing transformers=={transformers_version} and numpy...")

    run_pip(
        python_exe,
        [f"transformers=={transformers_version}", "numpy"],
        "transformers + numpy",
    )
    log(f"[Stage 5/7] transformers=={transformers_version} and numpy installed.")

    # ================================================================
    # Stage 6: Download XTTS v2 model from Hugging Face
    # ================================================================
    log("")
    log(f"[Stage 6/7] Downloading XTTS v2 model from {hf_repo_id}...")
    log(f"  Revision      : {hf_revision}")
    log(f"  Target dir    : {model_dir}")

    try:
        # huggingface_hub was installed in Stage 1
        from huggingface_hub import snapshot_download

        snapshot_download(
            repo_id=hf_repo_id,
            revision=hf_revision,
            local_dir=model_dir,
            local_dir_use_symlinks=False,
        )
    except Exception as exc:
        log(f"[FATAL] Model download failed: {exc}")
        sys.exit(1)

    log(f"[Stage 6/7] Model downloaded to {model_dir}.")

    # ================================================================
    # Stage 7: Verify runtime
    # ================================================================
    log("")
    log("[Stage 7/7] Verifying runtime...")

    # -- Verify critical imports by running a small check script --
    verify_script = (
        "import torch; "
        "import torchaudio; "
        "import TTS; "
        "import transformers; "
        "import websockets; "
        "print('All imports OK', flush=True)"
    )

    verify_result = subprocess.run(
        [python_exe, "-c", verify_script],
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
    )

    if verify_result.stdout:
        for line in verify_result.stdout.strip().splitlines():
            log(f"  [verify] {line}")

    if verify_result.returncode != 0:
        log("[FATAL] Import verification failed. One or more packages did not install correctly.")
        sys.exit(1)

    # -- Verify model directory contains config.json --
    model_config_path = os.path.join(model_dir, "config.json")

    if not os.path.isfile(model_config_path):
        log(f"[FATAL] Model config.json not found at: {model_config_path}")
        sys.exit(1)

    log("  Model config.json verified.")

    # ================================================================
    # Done
    # ================================================================
    log("")
    log("=" * 60)
    log("MAIRA XTTS Runtime installation completed successfully.")
    log("=" * 60)


if __name__ == "__main__":
    try:
        main()
    except SystemExit:
        raise
    except Exception as exc:
        log(f"[FATAL] Unexpected error: {exc}")
        sys.exit(1)
