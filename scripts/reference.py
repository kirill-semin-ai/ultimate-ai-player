"""Контролируемый SDR-тест в исходной каденции. Нужны Python 3.9+, FFmpeg, ffprobe."""
import argparse
from array import array
from contextlib import contextmanager
from fractions import Fraction
import json
import math
from pathlib import Path
import re
import statistics
import subprocess
import sys
import uuid

ROOT = Path(__file__).resolve().parents[1]
COLOR = ("color_range", "color_space", "color_transfer", "color_primaries")
DIMS = (3840, 2160)
TAGS = ["-color_range", "tv", "-colorspace", "bt709", "-color_trc", "bt709",
        "-color_primaries", "bt709"]
BASE = ["ffmpeg", "-hide_banner", "-nostdin", "-n"]


def local_file(text):
    path = Path(text).resolve(strict=True)
    if not path.is_file():
        raise ValueError("Ожидался локальный файл.")
    return str(path)


def probe(path, frames=False):
    entries = ("stream=width,height,pix_fmt,avg_frame_rate,time_base,color_range,color_space,"
               "color_transfer,color_primaries,sample_aspect_ratio,field_order,chroma_location")
    if frames:
        entries += ":frame=best_effort_timestamp,width,height,pix_fmt,color_range,color_space,color_transfer,color_primaries,interlaced_frame"
    args = ["ffprobe", "-v", "error", "-select_streams", "v:0", "-show_entries",
            entries, "-of", "json", path]
    return json.loads(subprocess.check_output(args))


def compatible(stream):
    if (stream["width"], stream["height"]) != DIMS:
        raise ValueError("Для сравнения нужен полный растр UHD 3840×2160.")
    if tuple(stream.get(k) for k in COLOR) != ("tv", "bt709", "bt709", "bt709"):
        raise ValueError("Метод требует подтверждённого SDR BT.709 limited.")
    if stream["pix_fmt"] not in ("yuv420p", "yuv420p10le"):
        raise ValueError("Поддерживаются YUV 4:2:0 8/10 бит.")
    if stream.get("sample_aspect_ratio") != "1:1" or stream.get("field_order") != "progressive":
        raise ValueError("Требуется прогрессивное видео с квадратными пикселями.")
    if Fraction(stream["avg_frame_rate"]) <= 0:
        raise ValueError("Неизвестна частота исходника.")


def prepare(args):
    src = local_file(args.source)
    stream = probe(src)["streams"][0]
    compatible(stream)
    if args.start_frame < 0 or not 2 <= args.frames <= 1440:
        raise ValueError("Выберите от 2 до 1440 кадров с неотрицательным началом.")
    folder = ROOT / "output" / ("reference-" + uuid.uuid4().hex)
    folder.mkdir(parents=True)
    master = str(folder / "reference.mkv")
    segment = (f"trim=start_frame={args.start_frame}:end_frame={args.start_frame + args.frames},"
               "setpts=PTS-STARTPTS,setparams=range=limited:color_primaries=bt709:color_trc=bt709:colorspace=bt709")
    common = ["-map", "0:v:0", "-an", "-sn", "-dn", "-map_metadata", "-1",
              "-map_chapters", "-1", "-fps_mode", "passthrough", "-c:v", "ffv1",
              "-pix_fmt", stream["pix_fmt"]] + TAGS
    subprocess.run(BASE + ["-loglevel", "error", "-i", src, "-vf", segment] + common + [master], check=True)
    sample = inspect(master)
    if len(sample[1]) != args.frames:
        raise ValueError("До конца файла недостаточно кадров.")
    subprocess.run(BASE + ["-loglevel", "error", "-i", master, "-vf",
                           "scale=1920:1080:flags=lanczos+accurate_rnd,setparams=range=limited:color_primaries=bt709:color_trc=bt709:colorspace=bt709"] +
                   common + [str(folder / "input-1080.mkv")], check=True)
    print(folder)


def inspect(path):
    data = probe(path, frames=True)
    stream = data["streams"][0]
    compatible(stream)
    frames = data["frames"]
    if not 2 <= len(frames) <= 1440:
        raise ValueError("Сравнивайте короткие вырезки по 2–1440 кадров.")
    fps = Fraction(stream["avg_frame_rate"])
    tick = Fraction(stream["time_base"])
    if tick <= 0 or tick > Fraction(1, 4) / fps:
        raise ValueError("Слишком грубая шкала времени.")
    times = []
    for f in frames:
        if any(f.get(k, stream[k]) != stream[k] for k in ("width", "height", "pix_fmt", *COLOR)):
            raise ValueError("Формат меняется внутри фрагмента.")
        if f.get("interlaced_frame", 0):
            raise ValueError("Обнаружен чересстрочный кадр.")
        times.append(int(f["best_effort_timestamp"]) * tick)
    if any(abs(t - times[0] - i / fps) > tick for i, t in enumerate(times)):
        raise ValueError("Обнаружены разрывы PTS или переменная каденция.")
    return stream, times


@contextmanager
def samples(path):
    # Выбор одной точки на ячейку 16×16. extractplanes сохраняет коды Y.
    proc = subprocess.Popen(BASE + ["-loglevel", "error", "-i", path, "-map", "0:v:0",
                            "-vf", "extractplanes=y,scale=240:135:flags=neighbor,format=gray16le",
                            "-fps_mode", "passthrough", "-threads", "1", "-f", "rawvideo", "-"],
                            stdout=subprocess.PIPE)
    try:
        yield proc.stdout
        if proc.stdout.read(1) or proc.wait() != 0:
            raise ValueError("Ошибка декодирования или лишние кадры.")
    finally:
        proc.stdout.close()
        if proc.poll() is None:
            proc.kill()
        proc.wait()


def plane(pipe):
    buf = pipe.read(240 * 135 * 2)
    if len(buf) != 240 * 135 * 2:
        raise ValueError("Не удалось прочитать очередной кадр.")
    values = array("H", buf)
    if sys.byteorder != "little":
        values.byteswap()
    return values


def compare(args):
    paths = [local_file(args.reference), local_file(args.candidate)]
    a, ta = inspect(paths[0])
    b, tb = inspect(paths[1])
    if any(a.get(k) != b.get(k) for k in ("pix_fmt", "chroma_location")):
        raise ValueError("Не совпадают формат или положение цветовых отсчётов.")
    if len(ta) != len(tb):
        raise ValueError("Не совпадают каденция или число кадров.")
    tolerance = max(Fraction(a["time_base"]), Fraction(b["time_base"]))
    if any(abs((x - ta[0]) - (y - tb[0])) > tolerance for x, y in zip(ta, tb)):
        raise ValueError("PTS расходятся. Сравнение остановлено.")
    # После проверки исходных PTS сравниваем кадры по порядку. Это исключает
    # ошибочное смещение на один кадр из-за округления времени контейнером.
    graph = ("[0:v:0]settb=1/100,setpts=N,split[r1][r2];[1:v:0]settb=1/100,setpts=N,split[c1][c2];"
             "[c1][r1]psnr=shortest=1[p];[c2][r2]ssim=shortest=1[s]")
    run = subprocess.run(BASE + ["-i", paths[0], "-i", paths[1], "-filter_complex", graph,
                         "-map", "[p]", "-map", "[s]", "-f", "null", "-"],
                         check=True, stderr=subprocess.PIPE, text=True, errors="replace")
    p = re.search(r"PSNR [^\r\n]*?average:([\d.inf]+)", run.stderr)
    s = re.search(r"SSIM [^\r\n]*?All:([\d.]+)", run.stderr)
    if not p or not s:
        raise ValueError("FFmpeg не вернул итоговые метрики.")
    changes = []
    with samples(paths[0]) as ref, samples(paths[1]) as test:
        prev = None
        for _ in ta:
            current = [u - v for u, v in zip(plane(ref), plane(test))]
            if prev is not None:
                changes.append(math.sqrt(statistics.fmean((x-y)**2 for x, y in zip(current, prev))) / 65535)
            prev = current
    result = {"frames": len(ta), "fps": a["avg_frame_rate"],
              "psnrDb": "inf" if p.group(1) == "inf" else float(p.group(1)),
              "ssim": float(s.group(1)), "temporalLumaRmsMean": statistics.fmean(changes),
              "temporalLumaRmsMax": max(changes),
              "worstTransitionToFrameZeroBased": changes.index(max(changes)) + 1}
    print(json.dumps(result, indent=2, allow_nan=False))


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    sub = cli.add_subparsers(dest="action", required=True)
    build = sub.add_parser("prepare", help="Создать эталон и вход 1080p из локального UHD SDR")
    build.add_argument("source")
    build.add_argument("--start-frame", type=int, default=0)
    build.add_argument("--frames", type=int, default=120)
    score = sub.add_parser("compare", help="Сравнить синхронные UHD-фрагменты")
    score.add_argument("reference")
    score.add_argument("candidate")
    args = cli.parse_args()
    (prepare if args.action == "prepare" else compare)(args)


if __name__ == "__main__":
    try:
        main()
    except (IndexError, KeyError, ValueError, OSError, subprocess.SubprocessError) as exc:
        sys.exit(f"Сравнение остановлено. {exc}")
