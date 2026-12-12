"""Exercise the real mpv IPC protocol and guard with a CPU-only filter on Linux."""
import argparse
import json
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time


ROOT = Path(__file__).resolve().parents[1]


def run(mpv, ffmpeg, folder):
    video = folder / "video.mp4"
    audio = folder / "audio.m4a"
    subprocess.run([ffmpeg, "-v", "error", "-f", "lavfi", "-i", "testsrc2=s=1280x720:r=24",
                    "-t", "3", "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                    "-color_primaries", "bt709", "-colorspace", "bt709", "-color_trc", "bt709",
                    str(video)], check=True, timeout=30)
    subprocess.run([ffmpeg, "-v", "error", "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
                    "-c:a", "aac", str(audio)], check=True, timeout=15)
    cinema = json.loads((ROOT / "profiles/catalog.json").read_text(encoding="utf-8"))["CinemaBalanced"]
    properties = json.dumps({
        "policySource": (ROOT / "scripts/sdr_guard.lua").read_text(encoding="utf-8"),
        "cinemaFilter": {"name": "vflip", "label": "ultimate-ai-cinema", "enabled": True, "params": {}},
        "cinemaOptions": cinema["cinemaSessionOptions"],
        "eligibility": cinema["eligibility"],
    })
    address = str(folder / "ipc")
    log = folder / "mpv.log"
    with log.open("w", encoding="utf-8") as output, subprocess.Popen(
        [mpv, "--no-config", "--pause=yes", "--idle=yes", "--ao=null", "--vo=null",
         "--input-ipc-server=" + address, "--load-scripts=no", "--load-auto-profiles=no",
         "--scripts=", "--vf-clr", "--ytdl=no", "--demuxer-lavf-o-set=protocol_whitelist=file"],
        env={**os.environ, "ULTIMATE_AI_SESSION_CONFIG": properties}, stdout=output, stderr=output,
    ) as process:
        try:
            verify_session(address, video, audio)
        except Exception:
            print(log.read_text(encoding="utf-8"))
            raise
        finally:
            process.terminate()
            process.wait(timeout=8)


def verify_session(address, video, audio):
    with socket.socket(socket.AF_UNIX) as client:
        for _ in range(80):
            try:
                client.connect(address)
                break
            except (FileNotFoundError, ConnectionRefusedError):
                time.sleep(.05)
        else:
            raise AssertionError("mpv did not open IPC")
        client.settimeout(4)
        stream = client.makefile("rwb")
        request_id = 0

        def send(*command):
            nonlocal request_id
            request_id += 1
            stream.write(json.dumps({"command": command, "request_id": request_id}).encode() + b"\n")
            stream.flush()
            for line in stream:
                message = json.loads(line)
                if message.get("request_id") == request_id:
                    return message
            raise AssertionError("mpv closed IPC")

        def prop(name):
            return send("get_property", name).get("data")

        def wait_until(check, description):
            for _ in range(60):
                if check():
                    return
                time.sleep(.05)
            raise AssertionError(description)

        def ok(*command):
            assert send(*command)["error"] == "success", command[0]

        ok("load-script", str(ROOT / "launcher/Data/ultimate_ai_session.lua"))
        wait_until(lambda: prop("user-data/ultimate-ai/ready"), "Guard handshake")
        assert prop("vf") == []
        ok("set_property", "audio-files", [str(audio)])
        ok("loadfile", str(video), "replace", -1, {"start": "1.2"})
        wait_until(lambda: any(track.get("type") == "audio" and track.get("selected") and track.get("external")
                               for track in prop("track-list") or []), "External audio did not load")

        def resumed():
            pos = prop("time-pos")
            return pos is not None and abs(pos - 1.2) < .12

        wait_until(resumed, "Playback did not seek to requested position")
        ok("script-message-to", "ultimate_ai_session", "profile", "CinemaBalanced")
        profile = "user-data/ultimate-ai/profile"
        wait_until(lambda: prop(profile) == "CinemaBalanced", "CPU stand-in filter not active")
        assert prop("vf")[0]["label"] == "ultimate-ai-cinema"
        assert resumed()
        ok("script-message-to", "ultimate_ai_session", "profile", "Original")
        wait_until(lambda: prop(profile) == "Original" and prop("vf") == [], "Original did not clear the filter")
        assert resumed()
        print("PASS Linux mpv IPC, external audio, seek and in-place guard transition")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mpv", default="mpv")
    parser.add_argument("--ffmpeg", default="ffmpeg")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(prefix="uai-session-") as folder:
        run(args.mpv, args.ffmpeg, Path(folder))
