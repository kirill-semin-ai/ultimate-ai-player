"""Проверяет переключение автопрофилей mpv на синтетических клипах без GPU."""
import argparse
import json
from pathlib import Path
import shutil
import subprocess
import tempfile


ROOT = Path(__file__).resolve().parents[1]
OBSERVER = """
local mp = require 'mp'
local utils = require 'mp.utils'
mp.register_event('file-loaded', function()
    mp.add_timeout(.4, function()
        print('GUARD ' .. utils.format_json({
            file=mp.get_property('filename'),
            raw=mp.get_property_native('video-dec-params'),
            video=mp.get_property_native('video-params'),
            vf=mp.get_property_native('vf'),
            inverse=mp.get_property_native('options/inverse-tone-mapping'),
            peak=mp.get_property('options/target-peak'),
            deband=mp.get_property_native('options/deband'),
            shaders=mp.get_property_native('options/glsl-shaders'),
            target=mp.get_property_native('options/target-trc')
        }))
    end)
end)
"""

PLAN = r"""
param($ModulePath,$Profile,$Color,$Confirmed,$Destination,$Legacy)
$ErrorActionPreference = 'Stop'
Import-Module $ModulePath -Force
$module = Get-Module Config
$plan = & $module {
    param($Profile,$Color,$Confirmed,$Legacy)
    $catalog = Read-PackageJson 'profiles/catalog.json'
    $colors = Read-PackageJson 'profiles/colors.json'
    $definition = $catalog.$Profile
    $settings = $colors.$Color
    $base = "vf=@user:hflip,@aji:vflip`ntarget-peak=500`ndeband=yes`nglsl-shader=~~/grain.hook"
    $sdr = Get-SdrFilePath $Confirmed
    if ($Profile -in 'CinemaUltra','CinemaBalanced') {
        if ($Legacy -eq 'legacy') {
            $base = (New-MpvPlan $base $catalog.CinemaSmooth $colors.NaturalSDR 1 $null -Staging).Text
        }
        New-CinemaMpvPlan $base $definition $Profile 9 $sdr
    } else {
        New-MpvPlan $base $definition $settings 9 $sdr -Staging
    }
} $Profile $Color $Confirmed $Legacy
$text = [regex]::Replace($plan.Text, '(?m)^vf-add=@(aji|ultimate-ai-cinema):animejanai:[^\r\n]+', 'vf-add=@$1:vflip')
[IO.File]::WriteAllText($Destination, $text, [Text.UTF8Encoding]::new($false))
"""


def make_clips(ffmpeg, folder):
    # H.265 encodes PQ/HLG VUI explicitly. The SDR data uses H.264.
    clips = [("sdr", "1280x720", "bt709"),
             ("untagged", "1280x720", "unknown"),
             ("untagged-scope", "1920x800", "unknown"),
             ("untagged10", "1280x720", "unknown"),
             ("pq", "1280x720", "smpte2084"),
             ("hlg", "1280x720", "arib-std-b67"),
             ("uhd", "3840x2160", "bt709"),
             ("wide", "3840x500", "bt709"),
             ("scope", "1920x804", "bt709")]
    for name, size, transfer in clips:
        hdr = transfer in ("smpte2084", "arib-std-b67")
        untagged = transfer == "unknown"
        prim = "bt2020" if hdr else "unknown" if untagged else "bt709"
        matrix = "bt2020nc" if hdr else "unknown" if untagged else "bt709"
        args = [ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error", "-n",
                "-f", "lavfi", "-i", f"color=gray:size={size}:rate=24:duration=1",
                "-threads", "2", "-filter_threads", "1",
                "-colorspace", matrix, "-color_primaries", prim, "-color_trc", transfer,
                "-preset", "ultrafast"]
        if hdr or name == "untagged10":
            vui = (f":colorprim={prim}:transfer={transfer}:colormatrix={matrix}" if hdr else "")
            args += ["-pix_fmt", "yuv420p10le", "-c:v", "libx265", "-x265-params",
                     f"pools=none:frame-threads=1{vui}:log-level=error"]
        else:
            args += ["-pix_fmt", "yuv420p", "-c:v", "libx264"]
            if transfer == "bt709":
                args += ["-x264-params", "colorprim=bt709:transfer=bt709:colormatrix=bt709"]
        subprocess.run(args + [str(folder / f"{name}.mp4")], check=True, timeout=20)
    shutil.copyfile(folder / "untagged10.mp4", folder / "подтверждённый # ' SDR.mp4")


def write_config(pwsh, folder, profile, color, confirmed="", legacy=""):
    # Keep an independent user filter to check mpv's vf-remove and restoration
    # semantics. The placeholder @aji:vflip is an inexpensive CPU filter.
    script = folder / "generate.ps1"
    script.write_text(PLAN, encoding="utf-8")
    subprocess.run([pwsh, "-NoLogo", "-NoProfile", "-File", str(script),
                    str(ROOT / "scripts/Config.psm1"), profile, color, str(confirmed),
                    str(folder / "probe.conf"), legacy], check=True, timeout=30)


def run_playlist(mpv, folder, names, options=(), render=None):
    log_path = folder / "player.log"
    subprocess.run([mpv, "--no-config", "--include=" + str(folder / "probe.conf"),
                    "--vo=null", "--no-audio", "--no-terminal", "--log-file=" + str(log_path),
                    "--script=" + str(folder / "probe.lua"), *options, "--"] +
                   [str(folder / (name + ".mp4")) for name in names], check=True, timeout=30)
    log = log_path.read_text(encoding="utf-8")
    observations = [json.loads(line.split("GUARD ", 1)[1])
                    for line in log.splitlines() if "GUARD " in line]
    if [p["file"] for p in observations] != [name + ".mp4" for name in names]:
        raise AssertionError("Неполный журнал смены файлов.")
    if render is not None:
        actual = [(p["peak"], p["deband"], p["shaders"]) for p in observations]
        assert all(values == render for values in actual), (render, actual)
    return [(p["raw"]["gamma"], p["video"]["gamma"], [f.get("label") for f in p["vf"]],
             p["inverse"], p["target"]) for p in observations]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mpv", required=True, help="Путь к mpv точного форка 41868e1757")
    parser.add_argument("--pwsh", default="pwsh", help="Путь к PowerShell 7")
    parser.add_argument("--ffmpeg", default="ffmpeg", help="FFmpeg с libx264 и libx265")
    args = parser.parse_args()
    scratch = ROOT / "output"
    scratch.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="profile-qa-", dir=scratch) as tmp:
        folder = Path(tmp)
        make_clips(args.ffmpeg, folder)
        (folder / "probe.lua").write_text(OBSERVER, encoding="utf-8")
        confirmed = "подтверждённый # ' SDR"
        write_config(args.pwsh, folder, "CinemaSmooth", "EnhancedSDR", folder / f"{confirmed}.mp4")
        names = ["sdr", "untagged", "untagged-scope", "untagged10", confirmed,
                 "pq", "hlg", "uhd", "wide", "scope", "sdr"]
        actual = run_playlist(args.mpv, folder, names)
        tagged = ("bt.1886", "bt.1886", ["user", "aji"], True, "pq")
        inferred = ("auto", "bt.1886", ["user", "aji"], False, "auto")
        expected = [tagged, inferred, inferred, ("auto", "bt.1886", ["user"], False, "auto"),
                    ("auto", "bt.1886", ["user", "aji"], True, "pq"),
                    ("pq", "pq", ["user"], False, "auto"),
                    ("hlg", "hlg", ["user"], False, "auto"),
                    ("bt.1886", "bt.1886", ["user"], True, "pq"),
                    ("bt.1886", "bt.1886", ["user"], True, "pq"),
                    tagged, tagged]
        if actual != expected:
            raise AssertionError(f"Переключение CinemaSmooth / EnhancedSDR: {actual!r}")
        with (folder / f"{confirmed}.mp4").open("ab") as clip:
            clip.write(b"\x00\x00\x00\x08free")
        assert run_playlist(args.mpv, folder, [confirmed]) == [expected[3]]
        write_config(args.pwsh, folder, "CinemaNatural", "NaturalSDR", folder / "pq.mp4")
        assert run_playlist(args.mpv, folder, ["pq", "untagged-scope"]) == [expected[5], inferred]
        write_config(args.pwsh, folder, "Native4KHDR", "NativeHDR")
        native = run_playlist(args.mpv, folder, ["pq", "hlg", "uhd"])
        if native != [(gamma, gamma, ["user"], False, "auto") for gamma in ("pq", "hlg", "bt.1886")]:
            raise AssertionError(f"Переключение Native4KHDR / NativeHDR: {native!r}")
        grain = ["~~/grain.hook"]
        cinema = ("--script-opts-append=ultimate-ai-cinema=CinemaBalanced",
                  "--vf-remove=@aji", "--hwdec=no", "--deband=no", "--target-peak=700")
        write_config(args.pwsh, folder, "CinemaBalanced", "InstalledColor")
        normal_render = ("500", True, grain)
        cinema_render = ("700", False, grain)
        assert run_playlist(args.mpv, folder, ["sdr"], render=normal_render)[0][2] == ["user", "aji"]
        runs = run_playlist(args.mpv, folder, ["untagged-scope", "pq", "hlg", "sdr"], cinema, cinema_render)
        assert [x[2] for x in runs] == [["user", "ultimate-ai-cinema"], ["user"], ["user"], ["user", "ultimate-ai-cinema"]]
        named = ("--profile=ultimate-ai-cinema-balanced", "--hwdec=no")
        assert run_playlist(args.mpv, folder, ["sdr"], named, cinema_render)[0][2] == ["user", "ultimate-ai-cinema"]
        write_config(args.pwsh, folder, "CinemaBalanced", "InstalledColor", legacy="legacy")
        ordinary = run_playlist(args.mpv, folder, ["sdr"])
        assert ordinary[0][2] == ["user", "aji"]
        release = run_playlist(args.mpv, folder, ["sdr", "pq"], cinema)
        assert [x[2] for x in release] == [["user", "ultimate-ai-cinema"], ["user"]]
    print("PASS 17 загрузок: неразмеченный SDR 720p/1920x800, подтверждение одного файла, PQ/HLG и восстановление vf.")
    print("PASS 9 загрузок кино-сеансов: target-peak=700 и deband=no только для кино, сохранение grain shader и защита PQ/HLG.")


if __name__ == "__main__":
    main()
