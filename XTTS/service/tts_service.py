"""
MAIRA XTTS Service – v2 (streaming)
=====================================
WebSocket service implementing the MAIRA <-> XTTS wire protocol
with Coqui XTTS v2 streaming inference.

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
      "voiceSamplePath": "…", "streamChunkSize": N, "targetBufferAheadMs": N,
      "enableTextSplitting": bool, "temperature": float, "speed": float }
    { "type": "cancel" }
    { "type": "ping" }

  Service -> MAIRA (text):
    { "type": "pong" }
    { "type": "status", "requestId": "…" }
    { "type": "completed", "requestId": "…" }
    { "type": "error", "requestId": "…", "error": "…" }

  Service -> MAIRA (binary):
    Raw PCM16 mono 24000 Hz little-endian audio bytes (see contract above).

Implemented in v2:
  - inference_stream() for chunked streaming (audio plays before synthesis completes).
  - Chunked binary frame sending, one PCM16 frame per stream chunk.
  - Request cancellation via cancel flag checked between stream chunks.
  - Blocking inference runs in executor to keep event loop responsive.
  - Speaker conditioning latent cache (small LRU, keyed by path + file identity).
  - Per-request telemetry logging (cache hit, conditioning time, TTFC, RTF, etc.).
  - Chunk pacing based on targetBufferAheadMs (wall-clock vs audio-duration tracking).

TODO (future passes):
  - Handle concurrent requests (queue or reject while busy).
  - GPU memory management and graceful model unloading.
  - Optional DeepSpeed support behind a config flag.

Usage:
  python service/tts_service.py
  (launched automatically by MAIRA as: python/python.exe "service/tts_service.py")
"""

import asyncio
import json
import os
import sys
import time
import queue
import threading
from collections import OrderedDict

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
# Internal quality / latency profile defaults
# ──────────────────────────────────────────────────────────────────────
#
# Tuning knobs for the XTTS inference pipeline.  These defaults are
# used when the MAIRA speak request does not provide overrides.
# All new request fields are optional and backward-compatible.
#
STREAM_CHUNK_SIZE_DEFAULT = 20        # tokens per streaming chunk
ENABLE_TEXT_SPLITTING_DEFAULT = False  # safe for short race calls
TEMPERATURE_DEFAULT = 0.65            # XTTS default sampling temperature
SPEED_DEFAULT = 1.0                   # playback speed multiplier

# ──────────────────────────────────────────────────────────────────────
# Globals (set once during startup by load_model)
# ──────────────────────────────────────────────────────────────────────

_xtts_model: "Xtts | None" = None
_xtts_config: "XttsConfig | None" = None
_device: str = "cpu"
_busy: bool = False
_cancel_requested: bool = False

# ──────────────────────────────────────────────────────────────────────
# Speaker conditioning cache (small LRU)
# ──────────────────────────────────────────────────────────────────────
#
# Key:   (normalized_path, last_write_time_ns, file_size)
# Value: (gpt_cond_latent, speaker_embedding, cached_at_timestamp)
#
_CONDITIONING_CACHE_MAX = 4
_conditioning_cache: OrderedDict = OrderedDict()
_conditioning_cache_lock = threading.Lock()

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
# Speaker conditioning (cached)
# ──────────────────────────────────────────────────────────────────────

def _make_conditioning_cache_key(voice_sample_path: str) -> tuple:
    """Build a cache key from the normalized path, mtime, and size."""
    norm = os.path.normcase(os.path.normpath(voice_sample_path))
    stat = os.stat(norm)
    return (norm, stat.st_mtime_ns, stat.st_size)


def get_or_compute_conditioning(voice_sample_path: str):
    """
    Return conditioning latents for the given voice sample.

    Uses a small LRU cache keyed by (path, mtime_ns, size) so repeated
    requests with the same unchanged file skip the expensive computation.

    Returns: (gpt_cond_latent, speaker_embedding, cache_hit, elapsed_s)
    """
    key = _make_conditioning_cache_key(voice_sample_path)
    basename = os.path.basename(voice_sample_path)

    with _conditioning_cache_lock:
        if key in _conditioning_cache:
            entry = _conditioning_cache[key]
            _conditioning_cache.move_to_end(key)
            log(f"  Conditioning cache HIT for {basename}")
            return entry[0], entry[1], True, 0.0

    log(f"  Conditioning cache MISS for {basename}")
    t0 = time.perf_counter()

    gpt_cond_latent, speaker_embedding = _xtts_model.get_conditioning_latents(
        audio_path=[voice_sample_path]
    )

    elapsed = time.perf_counter() - t0
    log(f"  Conditioning computed in {elapsed:.2f}s")

    with _conditioning_cache_lock:
        _conditioning_cache[key] = (gpt_cond_latent, speaker_embedding, time.time())
        while len(_conditioning_cache) > _CONDITIONING_CACHE_MAX:
            evicted_key, _ = _conditioning_cache.popitem(last=False)
            log(f"  Conditioning cache evicted: {evicted_key[0]}")

    return gpt_cond_latent, speaker_embedding, False, elapsed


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
    Handle a speak request with streaming XTTS v2 synthesis.

    Flow:
      1. Send a JSON status frame.
      2. Resolve speaker conditioning (cached or computed, off event loop).
      3. Run inference_stream() in a worker thread, piping PCM16 chunks
         through a queue back to the event loop.
      4. Send each PCM16 chunk as a separate binary WebSocket frame.
         If targetBufferAheadMs is set, pace sends so the buffered audio
         lead at MAIRA stays near the requested target.
      5. Send a JSON completed frame with per-request telemetry.
    """
    global _busy, _cancel_requested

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
    _cancel_requested = False

    try:
        text = msg.get("text", "")
        language = msg.get("language") or "en"
        voice_sample_path = msg.get("voiceSamplePath", "")
        stream_chunk_size = msg.get("streamChunkSize") or STREAM_CHUNK_SIZE_DEFAULT
        target_buffer_ahead_ms = msg.get("targetBufferAheadMs")
        enable_text_splitting = msg.get("enableTextSplitting", ENABLE_TEXT_SPLITTING_DEFAULT)
        temperature = msg.get("temperature") or TEMPERATURE_DEFAULT
        speed = msg.get("speed") or SPEED_DEFAULT

        log(f"  speak: id={request_id} lang={language} text={text!r}")
        log(f"         voice={voice_sample_path!r}")
        log(f"         chunkSize={stream_chunk_size} bufferAhead={target_buffer_ahead_ms}")
        log(f"         textSplit={enable_text_splitting} temp={temperature} speed={speed} device={_device}")

        request_t0 = time.perf_counter()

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

        # 2. Speaker conditioning (off event loop, cached)
        gpt_cond_latent, speaker_embedding, cache_hit, cond_elapsed = (
            await asyncio.to_thread(
                get_or_compute_conditioning, voice_sample_path
            )
        )

        # 3. Streaming inference in worker thread -> queue -> websocket
        chunk_q: queue.Queue[bytes | None] = queue.Queue()
        inference_error: list[Exception] = []
        total_pcm_bytes = 0
        total_samples = 0

        def produce_chunks() -> None:
            """Run inference_stream in a background thread, push PCM16 chunks."""
            nonlocal total_pcm_bytes, total_samples
            try:
                chunks = _xtts_model.inference_stream(
                    text=text,
                    language=language,
                    gpt_cond_latent=gpt_cond_latent,
                    speaker_embedding=speaker_embedding,
                    stream_chunk_size=stream_chunk_size,
                    enable_text_splitting=enable_text_splitting,
                    temperature=temperature,
                    speed=speed,
                )
                for wav_chunk in chunks:
                    if _cancel_requested:
                        log("  Inference cancelled by client.")
                        break
                    pcm = waveform_to_pcm16_bytes(wav_chunk)
                    total_pcm_bytes += len(pcm)
                    total_samples += len(pcm) // AUDIO_SAMPLE_WIDTH
                    chunk_q.put(pcm)
            except Exception as exc:
                inference_error.append(exc)
            finally:
                chunk_q.put(None)  # sentinel

        loop = asyncio.get_running_loop()
        producer_future = loop.run_in_executor(None, produce_chunks)

        # 4. Consume chunks, pace sending, and send binary frames
        #
        # Pacing algorithm (active when targetBufferAheadMs > 0):
        #   chunk_duration_s    = PCM bytes / (sample_rate * sample_width)
        #   total_audio_sent_s  = cumulative audio duration of all sent chunks
        #   elapsed_wall_s      = wall time since first chunk send
        #   buffer_ahead_s      = total_audio_sent_s - elapsed_wall_s
        #
        # After each send, if buffer_ahead_s exceeds the target we sleep
        # the difference.  If buffer is at or below target, send immediately.
        # When targetBufferAheadMs is None or 0, pacing is disabled.

        pacing_enabled = bool(target_buffer_ahead_ms)
        target_ahead_s = (target_buffer_ahead_ms / 1000.0) if pacing_enabled else 0.0
        first_chunk_sent = False
        time_to_first_chunk = 0.0
        chunks_sent = 0
        total_audio_sent_s = 0.0
        send_start_time = 0.0
        total_pacing_sleep_s = 0.0
        paced_chunk_count = 0

        while True:
            pcm_chunk = await asyncio.to_thread(chunk_q.get)
            if pcm_chunk is None:
                break
            if _cancel_requested:
                break

            # Audio duration of this chunk (PCM16 mono at AUDIO_SAMPLE_RATE)
            chunk_duration_s = len(pcm_chunk) / (AUDIO_SAMPLE_RATE * AUDIO_SAMPLE_WIDTH)

            if not first_chunk_sent:
                time_to_first_chunk = time.perf_counter() - request_t0
                send_start_time = time.perf_counter()
                first_chunk_sent = True

            await ws.send(pcm_chunk)
            chunks_sent += 1
            total_audio_sent_s += chunk_duration_s

            # Pace: if buffer lead exceeds target, sleep the overshoot
            if pacing_enabled:
                elapsed_wall_s = time.perf_counter() - send_start_time
                buffer_ahead_s = total_audio_sent_s - elapsed_wall_s
                sleep_s = 0.0

                if buffer_ahead_s > target_ahead_s:
                    sleep_s = buffer_ahead_s - target_ahead_s
                    total_pacing_sleep_s += sleep_s
                    paced_chunk_count += 1
                    await asyncio.sleep(sleep_s)

                log(
                    f"  chunk[{chunks_sent - 1}] "
                    f"dur={chunk_duration_s:.3f}s "
                    f"wall={elapsed_wall_s:.3f}s "
                    f"ahead={buffer_ahead_s:.3f}s "
                    f"sleep={sleep_s:.3f}s"
                )

        await producer_future

        if inference_error:
            raise inference_error[0]

        # 5. Telemetry
        total_wall = time.perf_counter() - request_t0
        audio_duration = total_samples / AUDIO_SAMPLE_RATE if total_samples else 0.0
        rtf = total_wall / max(audio_duration, 0.001)

        log(f"  Telemetry: cacheHit={cache_hit} condTime={cond_elapsed:.2f}s")
        log(f"             firstChunk={time_to_first_chunk:.3f}s wallTime={total_wall:.2f}s")
        log(f"             audio={audio_duration:.2f}s pcm={total_pcm_bytes}B chunks={chunks_sent}")
        log(f"             RTF={rtf:.2f} device={_device}")
        if pacing_enabled:
            log(
                f"             pacing: target={target_ahead_s:.3f}s "
                f"totalSleep={total_pacing_sleep_s:.3f}s "
                f"pacedChunks={paced_chunk_count}/{chunks_sent}"
            )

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
        _cancel_requested = False


async def handle_cancel(ws) -> None:
    """Signal cancellation of the active speak request."""
    global _cancel_requested
    _cancel_requested = True
    log("  -> completed (cancel requested)")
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
