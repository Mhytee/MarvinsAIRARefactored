"""
MAIRA XTTS Service – Real v1
==============================
WebSocket service implementing the MAIRA <-> XTTS wire protocol
with REAL Coqui XTTS v2 inference (full synthesis, no streaming yet).

Binary audio contract (locked):
  Format:    PCM16 (signed 16-bit integer)
  Channels:  Mono (1 channel)
  Rate:      24000 Hz
  Endian:    Little-endian
  Header:    None (raw samples, no WAV/RIFF header)

  MAIRA must configure its playback pipeline to match these parameters
  exactly. Every binary WebSocket frame from this service contains raw
  PCM16 samples in this format with no framing or length prefix.

Wire protocol (JSON text frames, camelCase keys):
  MAIRA -> Service:
    { "type": "speak", "requestId": "…", "text": "…", "language": "…",
      "voiceSamplePath": "…", "streamChunkSize": N, "targetBufferAheadMs": N }
    { "type": "cancel" }
    { "type": "ping" }

  Service -> MAIRA (text):
    { "type": "pong" }
    { "type": "status", "requestId": "…" }
    { "type": "completed", "requestId": "…" }
    { "type": "error", "requestId": "…", "error": "…" }

  Service -> MAIRA (binary):
    Raw PCM16 mono 24000 Hz little-endian audio bytes (see contract above).

TODO (future passes):
  - Switch from full model.inference() to model.inference_stream() for
    chunked streaming so audio can begin playing before synthesis completes.
  - Implement chunked binary frame sending honoring streamChunkSize and
    targetBufferAheadMs for pacing.
  - Support request cancellation during active inference (cancel flag
    checked between stream chunks).
  - Run blocking inference in asyncio.to_thread() so the event loop stays
    responsive during synthesis.
  - Cache speaker conditioning latents for repeated voice sample paths.
  - Handle concurrent requests (queue or reject while busy).
  - GPU memory management and graceful model unloading.

Usage:
  python service/tts_service.py
  (launched automatically by MAIRA as: python/python.exe "service/tts_service.py")
"""

import asyncio
import json
import os
import sys
import time

# -- Force UTF-8 on stdout/stderr for Windows compatibility --------
os.environ["PYTHONIOENCODING"] = "utf-8"
if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8", errors="replace")
if hasattr(sys.stderr, "reconfigure"):
    sys.stderr.reconfigure(encoding="utf-8", errors="replace")

# ──────────────────────────────────────────────────────────────────────
# Dependencies – fail fast with clear messages
# ──────────────────────────────────────────────────────────────────────

try:
    import websockets
    from websockets.asyncio.server import serve
except ImportError:
    print(
        "[FATAL] 'websockets' package not found. "
        "Install with: pip install websockets>=14.0",
        file=sys.stderr,
    )
    sys.exit(1)

try:
    import torch
except ImportError:
    print(
        "[FATAL] 'torch' not found. "
        "It must be pre-installed in the embedded runtime.",
        file=sys.stderr,
    )
    sys.exit(1)

try:
    import numpy as np
except ImportError:
    print(
        "[FATAL] 'numpy' not found. "
        "It must be pre-installed in the embedded runtime.",
        file=sys.stderr,
    )
    sys.exit(1)

try:
    from TTS.tts.configs.xtts_config import XttsConfig
    from TTS.tts.models.xtts import Xtts
except ImportError:
    print(
        "[FATAL] 'TTS' (Coqui TTS) package not found. "
        "It must be pre-installed in the embedded runtime.",
        file=sys.stderr,
    )
    sys.exit(1)

HOST = "localhost"
PORT = 18989

# ──────────────────────────────────────────────────────────────────────
# Binary audio contract constants
# ──────────────────────────────────────────────────────────────────────
#
# LOCKED CONTRACT – both this service and MAIRA's playback pipeline
# must agree on these values. Do not change without updating both sides.
#
#   PCM16 · mono · 24000 Hz · little-endian · no WAV header
#
AUDIO_SAMPLE_RATE = 24000   # Hz – native XTTS v2 output rate
AUDIO_SAMPLE_WIDTH = 2      # bytes per sample (16-bit signed)
AUDIO_CHANNELS = 1          # mono

# ──────────────────────────────────────────────────────────────────────
# Globals (set once during startup by load_model)
# ──────────────────────────────────────────────────────────────────────

_xtts_model: "Xtts | None" = None
_xtts_config: "XttsConfig | None" = None
_device: str = "cpu"
_busy: bool = False

# ──────────────────────────────────────────────────────────────────────
# Helpers
# ──────────────────────────────────────────────────────────────────────

def log(message: str) -> None:
    """Print a timestamped log line to stdout (captured by MAIRA)."""
    ts = time.strftime("%H:%M:%S")
    print(f"[{ts}] {message}", flush=True)


def make_message(**kwargs) -> str:
    """Build a JSON text frame with camelCase keys."""
    return json.dumps(kwargs)


def waveform_to_pcm16_bytes(wav) -> bytes:
    """
    Convert a waveform to raw PCM16 little-endian bytes.

    Accepts torch.Tensor, numpy.ndarray, or any sequence.

    Locked contract:
      Input:  float waveform, shape (N,) or (1, N), values in ~[-1, 1]
      Output: bytes, signed 16-bit little-endian PCM, mono, no header

    On x86/x64 (the only platform MAIRA targets) native byte order IS
    little-endian, so numpy .tobytes() produces the correct format.
    """
    # -- Normalize to 1-D float32 numpy array --
    if isinstance(wav, torch.Tensor):
        arr = wav.detach().cpu().float().numpy()
    elif isinstance(wav, np.ndarray):
        arr = wav.astype(np.float32, copy=False)
    else:
        arr = np.asarray(wav, dtype=np.float32)

    if arr.ndim > 1:
        arr = arr.squeeze()
    arr = arr.ravel()

    arr = np.clip(arr, -1.0, 1.0)

    # float32 -> int16 via numpy to guarantee little-endian output
    pcm = (arr * 32767).astype(np.dtype("<i2"))
    return pcm.tobytes()


# ──────────────────────────────────────────────────────────────────────
# Model loading (called once at startup, before the server accepts)
# ──────────────────────────────────────────────────────────────────────

def load_model() -> None:
    """
    Load the XTTS v2 model from ../model/ relative to this script.

    Sets the module-level _xtts_model, _xtts_config, and _device.
    Exits the process on failure so MAIRA sees a non-zero exit code.
    """
    global _xtts_model, _xtts_config, _device

    script_dir = os.path.dirname(os.path.abspath(__file__))
    model_dir = os.path.normpath(os.path.join(script_dir, "..", "model"))
    config_path = os.path.join(model_dir, "config.json")

    log(f"Model directory : {model_dir}")
    log(f"Config path     : {config_path}")

    if not os.path.isdir(model_dir):
        log(f"[FATAL] Model directory not found: {model_dir}")
        sys.exit(1)

    if not os.path.isfile(config_path):
        log(f"[FATAL] Model config.json not found: {config_path}")
        sys.exit(1)

    # ── Device selection ──
    if torch.cuda.is_available():
        _device = "cuda"
    else:
        _device = "cpu"
    log(f"Device: {_device}")

    # ── Config ──
    log("Loading XTTS config...")
    _xtts_config = XttsConfig()
    _xtts_config.load_json(config_path)

    # ── Model ──
    log("Loading XTTS v2 model (this may take a moment)...")
    t0 = time.perf_counter()

    _xtts_model = Xtts.init_from_config(_xtts_config)
    _xtts_model.load_checkpoint(_xtts_config, checkpoint_dir=model_dir)
    _xtts_model.to(_device)
    _xtts_model.eval()

    elapsed = time.perf_counter() - t0
    log(f"XTTS v2 model loaded on {_device} in {elapsed:.1f}s.")


# ──────────────────────────────────────────────────────────────────────
# Message handlers
# ──────────────────────────────────────────────────────────────────────

async def handle_ping(ws) -> None:
    """Respond to a ping with a pong."""
    log("  -> pong")
    await ws.send(make_message(type="pong"))


async def handle_speak(ws, msg: dict) -> None:
    """
    Handle a speak request with REAL XTTS v2 synthesis.

    Current approach (v1 – full synthesis, single binary frame):
      1. Send a JSON status message (synthesizing).
      2. Compute speaker conditioning from voiceSamplePath.
      3. Run full model.inference() (blocking, single-shot).
      4. Convert the output waveform to PCM16 bytes.
      5. Send one binary frame containing the entire PCM16 payload.
      6. Send a JSON completed message.

    TODO: Switch to model.inference_stream() for chunked output.
    TODO: Send multiple smaller binary frames respecting streamChunkSize.
    TODO: Honour targetBufferAheadMs for pacing.
    TODO: Run inference in asyncio.to_thread() to keep the event loop alive.
    TODO: Support cancellation via a shared flag checked between chunks.
    TODO: Cache conditioning latents when voiceSamplePath is unchanged.
    """
    global _busy

    request_id = msg.get("requestId", "")

    # ── Busy guard ──
    if _busy:
        error_text = "Service is busy with another speak request."
        log(f"  -> error (busy): {error_text}")
        await ws.send(
            make_message(type="error", requestId=request_id, error=error_text)
        )
        return

    _busy = True

    try:
        text = msg.get("text", "")
        language = msg.get("language") or "en"
        voice_sample_path = msg.get("voiceSamplePath", "")
        # Pacing params – logged for visibility but not yet used.
        stream_chunk_size = msg.get("streamChunkSize")
        target_buffer_ahead_ms = msg.get("targetBufferAheadMs")

        log(f"  speak: id={request_id} lang={language} text={text!r}")
        log(f"         voice={voice_sample_path!r}")
        log(f"         chunkSize={stream_chunk_size} bufferAhead={target_buffer_ahead_ms}")

        # 1. Status
        await ws.send(make_message(type="status", requestId=request_id))
        log("  -> status (synthesizing)")

        # ── Pre-checks ──
        if _xtts_model is None or _xtts_config is None:
            raise RuntimeError("XTTS model is not loaded.")

        if not text.strip():
            raise ValueError("Empty text in speak request.")

        if not voice_sample_path or not os.path.isfile(voice_sample_path):
            raise FileNotFoundError(
                f"Voice sample not found: {voice_sample_path!r}"
            )

        # 2. Speaker conditioning
        # TODO: Cache latents when the same voice sample is used repeatedly.
        log("  Computing speaker conditioning...")
        t0 = time.perf_counter()

        gpt_cond_latent, speaker_embedding = (
            _xtts_model.get_conditioning_latents(audio_path=[voice_sample_path])
        )

        cond_time = time.perf_counter() - t0
        log(f"  Conditioning done in {cond_time:.2f}s.")

        # 3. Full inference (blocking)
        # TODO: Move to asyncio.to_thread() once stable.
        # TODO: Switch to inference_stream() for chunked output.
        log("  Running XTTS inference...")
        t0 = time.perf_counter()

        out = _xtts_model.inference(
            text=text,
            language=language,
            gpt_cond_latent=gpt_cond_latent,
            speaker_embedding=speaker_embedding,
        )

        infer_time = time.perf_counter() - t0
        wav = out["wav"]  # torch.Tensor, numpy.ndarray, or list

        # Normalize to 1-D numpy array for safe sample counting.
        if isinstance(wav, torch.Tensor):
            wav_arr = wav.detach().cpu().float().numpy()
        elif isinstance(wav, np.ndarray):
            wav_arr = wav
        else:
            wav_arr = np.asarray(wav, dtype=np.float32)
        if wav_arr.ndim > 1:
            wav_arr = wav_arr.squeeze()
        num_samples = wav_arr.shape[-1]
        duration_s = num_samples / AUDIO_SAMPLE_RATE
        rtf = infer_time / max(duration_s, 0.001)
        log(
            f"  Inference done: {infer_time:.2f}s wall, "
            f"{duration_s:.2f}s audio, RTF={rtf:.2f}"
        )

        # 4. Convert to PCM16
        pcm_bytes = waveform_to_pcm16_bytes(wav)
        log(
            f"  PCM16: {len(pcm_bytes)} bytes "
            f"({duration_s:.2f}s @ {AUDIO_SAMPLE_RATE} Hz mono 16-bit LE)"
        )

        # 5. Send one binary frame with the full audio payload
        # TODO: Split into multiple frames sized by streamChunkSize.
        await ws.send(pcm_bytes)
        log(f"  -> binary audio ({len(pcm_bytes)} bytes)")

        # 6. Completed
        await ws.send(make_message(type="completed", requestId=request_id))
        log(f"  -> completed id={request_id}")

    except Exception as exc:
        error_text = f"Speak failed: {exc}"
        log(f"  -> error: {error_text}")
        await ws.send(
            make_message(type="error", requestId=request_id, error=error_text)
        )
    finally:
        _busy = False


async def handle_cancel(ws) -> None:
    """
    Acknowledge a cancel request.
    TODO: Set a cancellation flag checked between stream chunks once
          inference_stream() is implemented.
    """
    log("  -> completed (cancel acknowledged)")
    await ws.send(make_message(type="completed", requestId=""))


async def handle_unknown(ws, msg_type: str) -> None:
    """Send an error for unrecognised message types."""
    error_text = f"Unknown message type: {msg_type}"
    log(f"  -> error: {error_text}")
    await ws.send(make_message(type="error", error=error_text))


# ──────────────────────────────────────────────────────────────────────
# Connection handler
# ──────────────────────────────────────────────────────────────────────

async def handle_connection(ws) -> None:
    """Process messages from a single MAIRA client."""
    remote = ws.remote_address
    log(f"Client connected: {remote}")

    try:
        async for raw in ws:
            if isinstance(raw, bytes):
                log(f"  Ignoring unexpected binary frame ({len(raw)} bytes)")
                continue

            log(f"  <- {raw}")

            try:
                msg = json.loads(raw)
            except json.JSONDecodeError as exc:
                log(f"  Bad JSON: {exc}")
                await ws.send(
                    make_message(type="error", error=f"Invalid JSON: {exc}")
                )
                continue

            msg_type = msg.get("type", "")

            if msg_type == "ping":
                await handle_ping(ws)
            elif msg_type == "speak":
                await handle_speak(ws, msg)
            elif msg_type == "cancel":
                await handle_cancel(ws)
            else:
                await handle_unknown(ws, msg_type)

    except websockets.exceptions.ConnectionClosed as exc:
        log(f"Client disconnected: {remote} ({exc})")
    except Exception as exc:
        log(f"Unexpected error for {remote}: {exc}")


# ──────────────────────────────────────────────────────────────────────
# Entry point
# ──────────────────────────────────────────────────────────────────────

async def main() -> None:
    log(f"Starting MAIRA XTTS Service on ws://{HOST}:{PORT}")

    # Load the model BEFORE the server starts accepting connections.
    # This is intentionally blocking – nothing else runs yet.
    load_model()

    async with serve(handle_connection, HOST, PORT) as server:
        # ── READY LINE ──
        # Printed ONLY after the model is loaded and the server is listening.
        # MAIRA captures stdout; this line confirms the service is usable.
        log(f"MAIRA XTTS Service ready on ws://{HOST}:{PORT}")
        await server.serve_forever()


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        log("Shutting down (KeyboardInterrupt).")
