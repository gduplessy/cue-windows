"""Local, one-session worker. Only timestamped measurements leave this process."""
from contextlib import ExitStack
import json
import math
import os
from pathlib import Path
import sys
import threading

import mediapipe as mp
import numpy as np

vision = mp.tasks.vision
LIMIT_MS = 2 * 60 * 60 * 1000


def emit(ms, kind, **data):
    print(json.dumps(dict(Ms=max(0, int(ms)), Kind=kind, **data), allow_nan=False), flush=True)


def landmarks(root, kind):
    return dict(base_options=mp.tasks.BaseOptions(model_asset_buffer=(root / (kind + ".task")).read_bytes()),
                running_mode=vision.RunningMode.VIDEO)


class Tracker:
    def __init__(self, root, stack):
        self.face = stack.enter_context(vision.FaceLandmarker.create_from_options(
            vision.FaceLandmarkerOptions(**landmarks(root, "face"), num_faces=2,
                                         output_face_blendshapes=True, output_facial_transformation_matrixes=True)))
        self.pose = stack.enter_context(vision.PoseLandmarker.create_from_options(
            vision.PoseLandmarkerOptions(**landmarks(root, "pose"), num_poses=2)))
        self.last_pose = -1000
        self.last = -1000
        self.previous = {}
        self.cooldown = {}

    def detect(self, ms, label, active):
        if active and not self.previous.get(label) and ms >= self.cooldown.get(label, 0):
            emit(ms, "event", Text=label)
            self.cooldown[label] = ms + 2500
        self.previous[label] = active

    def frame(self, rgb, ms):
        if ms < self.last + 125:
            return
        if ms - self.last > 800:
            self.previous.clear()
        self.last = ms
        image = mp.Image(image_format=mp.ImageFormat.SRGB, data=np.ascontiguousarray(rgb))
        result = self.face.detect_for_video(image, ms)
        if len(result.face_landmarks) != 1:
            self.previous.clear()
            emit(ms, "gap", Text="Multiple faces" if result.face_landmarks else "No face tracked")
            return
        nose = result.face_landmarks[0][1]
        scores = {b.category_name: b.score for b in result.face_blendshapes[0]}
        smile = (scores["mouthSmileLeft"] + scores["mouthSmileRight"]) / 2
        emit(ms, "face", X=round(nose.x, 4), Y=round(nose.y, 4), Value=round(smile, 3))
        self.detect(ms, "Smile movement", smile > .62)
        self.detect(ms, "Jaw opens", scores["jawOpen"] > .36)
        self.detect(ms, "Brows lift", scores["browInnerUp"] > .55)
        # Horizontal eye movement from paired blendshapes, excluding blinks.
        if max(scores["eyeBlinkLeft"], scores["eyeBlinkRight"]) < .5:
            eyes = (scores["eyeLookInLeft"] + scores["eyeLookOutRight"]
                    - scores["eyeLookOutLeft"] - scores["eyeLookInRight"]) / 2
            self.detect(ms, "Eyes shift", abs(eyes - self.previous.get("eyes", eyes)) > .22)
            self.previous["eyes"] = eyes
        m = result.facial_transformation_matrixes[0]
        self.detect(ms, "Head turned", abs(m[0, 2]) > .38)
        pitch = math.atan2(m[1, 2], m[2, 2])
        previous = self.previous.get("pitch", pitch)
        self.previous["pitch"] = pitch
        tilt_at, change = self.previous.get("tilt", (0, 0))
        if abs(pitch - previous) > .11:
            self.previous["tilt"] = (ms, pitch - previous)
        # A reversal within a second is a movement, never a claim of agreement.
        self.detect(ms, "Nod motion", ms - tilt_at < 1000 and (pitch - previous) * change < -.006)
        if ms - self.last_pose >= 400:
            self.last_pose = ms
            poses = self.pose.detect_for_video(image, ms).pose_landmarks
            if len(poses) == 1:
                p = poses[0]
                if min(p[11].visibility, p[12].visibility) > .65 and math.hypot(p[0].x - nose.x, p[0].y - nose.y) < .14:
                    self.detect(ms, "Shoulder tilt", abs(p[11].y - p[12].y) > .09)
                    self.detect(ms, "Hand raised", any(p[i].visibility > .7 and p[i].y < p[i-4].y for i in (15, 16)))


def pitch_hz(samples):
    # Short-window autocorrelation. Suppress unvoiced or ambiguous frames.
    x = samples[:800] - samples[:800].mean()
    corr = np.correlate(x, x, "full")[len(x)-1:]
    lag = np.argmax(corr[40:230]) + 40
    return round(16000 / lag) if corr[lag] > .45 * corr[0] else 0


class Audio:
    def __init__(self, root):
        import av
        self.convert = av.AudioResampler(format="flt", layout="mono", rate=16000, frame_size=1600)
        self.silent = None
        self.heard = False
        self.rec = None
        directory = root.parent / "models" / "zipformer-en-2023-06-21"
        if not all((directory / name).is_file() for name in
                   ["tokens.txt"] + [f"{part}-epoch-99-avg-1.int8.onnx" for part in ("encoder", "decoder", "joiner")]):
            emit(0, "notice", Text="Install English Zipformer in Cue for captions.")
            return
        import sherpa_onnx
        self.rec = sherpa_onnx.OnlineRecognizer.from_transducer(
            tokens=str(directory / "tokens.txt"), enable_endpoint_detection=True,
            rule2_min_trailing_silence=.65, rule3_min_utterance_length=6,
            **{part: str(directory / f"{part}-epoch-99-avg-1.int8.onnx") for part in ("encoder", "decoder", "joiner")})
        self.stream = self.rec.create_stream()
        self.start = None

    def process(self, frame, origin):
        for data in self.convert.resample(frame):
            ms = max(0, round(data.time * 1000) - origin)
            x = data.to_ndarray().reshape(-1)
            rms = float(np.sqrt(np.mean(x*x)))
            hz = pitch_hz(x) if rms > .012 and len(x) >= 800 else 0
            emit(ms, "audio", Value=round(min(1, rms * 5), 3), Pitch=hz)
            if rms < .009:
                if self.silent is None:
                    self.silent = ms
            else:
                if self.heard and self.silent is not None and ms - self.silent >= 1200:
                    emit(ms, "event", Text="Quiet interval", Value=(ms - self.silent) / 1000)
                self.silent = None
                self.heard = True
            if self.rec:
                if self.start is None:
                    self.start = ms
                self.stream.accept_waveform(16000, x)
                self.decode(ms + len(x) // 16)
        if frame is None and self.rec and self.start is not None:
            self.stream.accept_waveform(16000, np.zeros(8000, np.float32))
            self.stream.input_finished()
            self.decode(self.end, True)

    def decode(self, end, final=False):
        self.end = end
        while self.rec.is_ready(self.stream):
            self.rec.decode_stream(self.stream)
        if final or self.rec.is_endpoint(self.stream):
            result = self.rec.get_result_all(self.stream)
            if result.text.strip():
                first = round(result.timestamps[0] * 1000) if len(result.timestamps) else 0
                emit(min(self.start + first, end), "speech", Text=result.text.strip(), End=end)
            self.stream = self.rec.create_stream()
            self.start = None


def recording(root, source):
    import av
    # A file object plus an allowlist prevents playlist/network inputs.
    with ExitStack() as stack:
        stream = stack.enter_context(open(source, "rb"))
        media = stack.enter_context(av.open(stream, options={"protocol_whitelist": "pipe", "format_whitelist": "mov,matroska,webm,avi,asf"}))
        video = media.streams.video[0]
        origin = (media.start_time or 0) // 1000
        duration = (media.duration or 0) // 1000
        if duration > LIMIT_MS:
            raise ValueError("Over two hours")
        emit(duration, "duration")
        tracker = Tracker(root, stack)
        audio = Audio(root) if media.streams.audio else None
        if not audio:
            emit(0, "notice", Text="No audio track.")
        for frame in media.decode(video=0, **({"audio": 0} if audio else {})):
            if frame.pts is None:
                continue
            ms = max(0, round(frame.time * 1000) - origin)
            if ms > LIMIT_MS:
                raise ValueError("Over two hours")
            if isinstance(frame, av.VideoFrame):
                if ms >= tracker.last + 125:
                    scale = min(1, 960 / max(frame.width, frame.height))
                    tracker.frame(frame.reformat(width=max(1, round(frame.width * scale)),
                                                 height=max(1, round(frame.height * scale)), format="rgb24").to_ndarray(), ms)
            else:
                audio.process(frame, origin)
        if audio:
            audio.process(None, origin)
        if tracker.last < 0:
            raise ValueError("No video frames")


def live(root, hwnd, pid, region):
    import ctypes
    import time
    import cv2
    from windows_capture import WindowsCapture

    def valid():
        owner = ctypes.c_ulong()
        ctypes.windll.user32.GetWindowThreadProcessId(ctypes.c_void_p(hwnd), ctypes.byref(owner))
        return owner.value == pid and pid > 0 and hwnd > 0

    with ExitStack() as stack:
        tracker = Tracker(root, stack)
        if not valid():
            raise ValueError("Window closed")
        capture = WindowsCapture(window_hwnd=hwnd, cursor_capture=False)
        start = time.monotonic()
        emit(0, "ready")
        latest = [start]

        @capture.event
        def on_frame_arrived(frame, control):
            now = time.monotonic()
            ms = int((now - start) * 1000)
            if not valid() or ms >= LIMIT_MS:
                control.stop()
                return
            latest[0] = now
            if ms < tracker.last + 160:
                return
            pixels = frame.frame_buffer
            if region:
                # One quadrant of a 2x2 meeting grid. Crop before inference.
                row, col = divmod(region - 1, 2)
                h, w = frame.height // 2, frame.width // 2
                pixels = pixels[row*h:(row+1)*h, col*w:(col+1)*w]
            scale = min(1, 960 / max(pixels.shape[:2]))
            if scale < 1:
                pixels = cv2.resize(pixels, None, fx=scale, fy=scale)
            tracker.frame(cv2.cvtColor(pixels, cv2.COLOR_BGRA2RGB), ms)

        @capture.event
        def on_closed():
            pass

        session = capture.start_free_threaded()
        while not session.is_finished():
            time.sleep(.25)
            if not valid() or time.monotonic() - latest[0] > 12 or time.monotonic() - start >= LIMIT_MS / 1000:
                session.stop()
                break
        session.wait()


def parent_watch():
    os.read(0, 1)
    os._exit(0)


if __name__ == "__main__":
    if "--watch" in sys.argv:
        threading.Thread(target=parent_watch, daemon=True).start()
    if sys.argv[2] == "--window":
        live(Path(sys.argv[1]), *map(int, sys.argv[3:6]))
    else:
        recording(Path(sys.argv[1]), sys.argv[2])
    emit(0, "done")
