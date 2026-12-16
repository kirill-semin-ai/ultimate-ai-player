using UltimateAiPlayer.Maintenance;
using System.IO;

namespace UltimateAiPlayer.Setup;

internal sealed record Asset(string Id, string Label, string Url, long Bytes, string Sha256)
{
    public string FileName => new Uri(Url).Segments[^1];
}

internal static class SetupCatalog
{
    private const string Anime = "https://github.com/the-database/mpv-AnimeJaNai/releases/download/3.13.0/";
    public static readonly Asset Extractor = new("7zip", "7-Zip 26.06",
        "https://github.com/ip7z/7zip/releases/download/26.06/7zr.exe", 600064,
        "e80db2dad715a6c5adabe292d31ed54e11f4e9b99ca349827b50573b175891bc");
    public static readonly Asset Player = new("player", "mpv-AnimeJaNai 3.13.0",
        Anime + "mpv-upscale-2x_animejanai-full-package-3.13.0.7z.001", 272335529,
        "0bb6d838d6800c76972315797fb4527a8cf59985f1325ba0ee1141a0127635be");
    public static readonly Asset PowerShell = new("powershell", "PowerShell 7.4.14",
        "https://github.com/PowerShell/PowerShell/releases/download/v7.4.14/PowerShell-7.4.14-win-x64.zip", 112082991,
        "eb678ecfcd1690f03a0bce9d06495c100ce57c3680cd8d2d011eb1f59ef153ae");
    public static readonly Asset YtDlp = new("yt-dlp", "yt-dlp 2026.12.12 + EJS",
        "https://github.com/yt-dlp/yt-dlp/releases/download/2026.12.12/yt-dlp.exe", 23676803,
        "4ecf269cf8d492df9a1e5c8b52658a2b531bb18cb7739045229707fa3d8c76b6");
    public static readonly Asset FFmpeg = new("ffmpeg", "FFmpeg / FFprobe 8.1",
        "https://github.com/GyanD/codexffmpeg/releases/download/8.1/ffmpeg-8.1-essentials_build.7z", 33541925,
        "9b299a21fc1ca36ac22e4911f8958404c228e4059583c4651743122a8d0a7e56");
    public static readonly Asset Deno = new("deno", "Deno 2.9.9",
        "https://github.com/denoland/deno/releases/download/v2.9.9/deno-x86_64-pc-windows-msvc.zip", 44360302,
        "efdeb5d780faba02b4af2dddaaae6b360c188f97f0e43774df56e0240b7aeade");
    public static readonly Asset Span = new("span", "LiveActionV1 SPAN",
        "https://raw.githubusercontent.com/jcj83429/upscaling/f73a3a02874360ec6ced18f8bdd8e43b5d7bba57/2xLiveActionV1_SPAN/2xLiveActionV1_SPAN_490000.onnx", 1654748,
        "bfa72f3c6347076aed140d0836cee30c27ea434c047beeaf9466469483836ecc");
    public static readonly Asset Rife = new("rife", "RIFE 4.26 Heavy",
        Anime + "component-rife.7z", 462444572,
        "9db22144e4ca1a60695dfdf34205e5773b6461481e006f1401860deb5d2b8c88");

    public const string SpanFile = "animejanai/onnx/2xLiveActionV1_SPAN_490000.onnx";
    public const string RifeFile = "animejanai/rife/rife_v4.26_heavy.onnx";
    public const string RifeHash = "418351da11dbb2ea39309fca0f444356e2a403e3854928d119777f9ac772c72f";
}

internal sealed class SetupFailure(string english, string russian, ComponentRepairReason reason = ComponentRepairReason.Archive) : IOException(english)
{
    public string Russian => russian;
    public ComponentRepairReason Reason => reason;
    public DateTimeOffset? RetryAtUtc { get; init; }
}
