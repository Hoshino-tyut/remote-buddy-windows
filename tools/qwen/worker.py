"""Local, unprivileged Qwen3-ASR worker. One private pipe per app process."""
import contextlib
import importlib
import logging
import os
from pathlib import Path
import re
import struct
import sys
import threading
import types
from multiprocessing.connection import Listener


def load_engine(engines, model):
    # Use CapsWriter's matching shared llama bindings, without starting its
    # client, logging, clipboard, server or audio recording subsystems.
    package = engines / "qwen_asr_gguf"
    sys.path.append(str(package / "export"))
    for name, folder in [("rb_asr", package / "inference"), ("rb_native", engines / "llama")]:
        module = types.ModuleType(name)
        module.__path__ = [str(folder)]
        module.logger = logging.getLogger(name)
        sys.modules[name] = module
    sys.modules["rb_asr.llama"] = importlib.import_module("rb_native.llama")
    from rb_asr.asr import QwenASREngine, ASREngineConfig
    return QwenASREngine(ASREngineConfig(
        model_dir=str(model), encoder_frontend_fn="qwen3_asr_encoder_frontend.onnx",
        encoder_backend_fn="qwen3_asr_encoder_backend.onnx", llm_fn="qwen3_asr_llm.gguf",
        onnx_provider="CPU", llm_use_gpu=True, enable_aligner=False, verbose=False))


def serve(pipe, engines, model):
    # Scheduled jobs normally run below normal priority. Speech is interactive.
    import ctypes
    kernel = ctypes.WinDLL("kernel32")
    kernel.SetPriorityClass(ctypes.c_void_p(-1), 0x20)  # NORMAL_PRIORITY_CLASS
    import numpy as np
    engine = load_engine(engines, model)
    engine.asr(np.zeros(16000, dtype=np.float32), "", "Chinese", chunk_size_sec=1, temperature=0)
    # Warm a larger prefill as well. The Vulkan driver can compile different
    # kernels for a hotword prompt than for a one-second empty utterance.
    engine.asr(np.zeros(5*16000, dtype=np.float32), "常用词：" + "语音、"*90,
               "Chinese", chunk_size_sec=5, temperature=0)
    pipe.send_bytes(b"ready")
    while True:
        data = pipe.recv_bytes(20 * 16000 * 4 + 4096)
        n, = struct.unpack_from("<I", data)
        if n > 3072 or not 0 < len(data)-4-n <= 20*16000*4:
            raise ValueError("bad frame")
        context = data[4:4+n].decode("utf8")
        samples = np.frombuffer(data, dtype="<f4", offset=4+n)
        seconds = (len(samples)+15999)//16000
        # A stalled native backend must not hold the GPU after the app falls back.
        watchdog = threading.Timer(12, os._exit, args=(2,))
        watchdog.daemon = True
        watchdog.start()
        try:
            result = engine.asr(samples, context, "Chinese", chunk_size_sec=seconds, temperature=0)
        finally:
            watchdog.cancel()
        pipe.send_bytes(result.text.strip().encode("utf8") or b" ")


def main():
    token, engines, model = sys.argv[1:]
    if not re.fullmatch("[a-f0-9]{32}", token):
        raise ValueError("bad session")
    # Do not leave a worker waiting if the parent exits before connecting.
    timer = threading.Timer(45, os._exit, args=(1,))
    timer.daemon = True
    timer.start()
    with Listener(r"\\.\pipe\RemoteBuddyQwen_" + token, family="AF_PIPE") as listener:
        with listener.accept() as pipe:
            timer.cancel()
            serve(pipe, Path(engines), Path(model))


if __name__ == "__main__":
    if Path(sys.executable).name.lower() == "pythonw.exe":
        # Match the GPU profile of the benchmark interpreter without a console.
        import subprocess
        cmd = [str(Path(sys.executable).with_name("python.exe")), "-I", "-B", "-X", "utf8", *sys.argv]
        sys.exit(subprocess.call(cmd, creationflags=subprocess.CREATE_NO_WINDOW,
                                 stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL))
    logging.disable(logging.CRITICAL)
    with open(os.devnull, "w") as sink, contextlib.redirect_stdout(sink):
        try:
            main()
        except (BrokenPipeError, EOFError):
            pass
