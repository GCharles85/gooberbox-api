using System.Diagnostics;

namespace GooberBox.Api.Services;

// Builds the dream video with ffmpeg (ports the ffmpeg parts of interpolation/Utils/utils.php):
// each scene image becomes a clip held for its duration, then the clips are joined with the
// concat demuxer. Audio muxing (TTS/music) comes with those later steps. Requires the ffmpeg
// binary on PATH — locally, and installed on the EB instance for prod.
public class FfmpegService(ILogger<FfmpegService> logger)
{
    public async Task<(bool Available, string Version)> ProbeAsync(CancellationToken ct = default)
    {
        try
        {
            var (code, _, stdout) = await RunAsync("ffmpeg", ["-version"], ct);
            var firstLine = stdout.Split('\n').FirstOrDefault()?.Trim() ?? "";
            return (code == 0 && firstLine.Contains("ffmpeg version", StringComparison.OrdinalIgnoreCase), firstLine);
        }
        catch (Exception e)
        {
            logger.LogError(e, "ffmpeg probe failed");
            return (false, "");
        }
    }

    // Hold a still image for `seconds` as an H.264 clip.
    public Task ImageToClipAsync(string imagePath, int seconds, string outputPath, int fps = 24, CancellationToken ct = default)
        => RunCheckedAsync("ffmpeg",
            ["-nostdin", "-y", "-loop", "1", "-i", imagePath,
             "-c:v", "libx264", "-t", seconds.ToString(), "-pix_fmt", "yuv420p", "-r", fps.ToString(), outputPath],
            ct);

    // Join clips with the concat demuxer. The list uses forward slashes because ffmpeg's concat
    // parser treats backslashes as escapes (the bug that produced "Invalid data" before).
    public async Task ConcatAsync(IReadOnlyList<string> clipPaths, string outputPath, CancellationToken ct = default)
    {
        var listPath = Path.Combine(Path.GetDirectoryName(outputPath)!, $"concat_{Guid.NewGuid():N}.txt");
        await File.WriteAllLinesAsync(listPath, clipPaths.Select(p => $"file '{p.Replace('\\', '/')}'"), ct);
        try
        {
            await RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy", outputPath], ct);
        }
        finally
        {
            try { File.Delete(listPath); } catch { /* best effort */ }
        }
    }

    // Build a final video from (image, seconds) scenes into workingDir; returns the final mp4 path.
    public async Task<string> BuildVideoAsync(IReadOnlyList<(string Image, int Seconds)> scenes, string workingDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workingDir);
        var clips = new List<string>();
        for (var i = 0; i < scenes.Count; i++)
        {
            var clip = Path.Combine(workingDir, $"clip_{i + 1}.mp4");
            await ImageToClipAsync(scenes[i].Image, Math.Max(1, scenes[i].Seconds), clip, ct: ct);
            clips.Add(clip);
        }

        var final = Path.Combine(workingDir, "final.mp4");
        if (clips.Count == 1)
            File.Copy(clips[0], final, overwrite: true);
        else
            await ConcatAsync(clips, final, ct);
        return final;
    }

    private async Task RunCheckedAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var (code, stderr, _) = await RunAsync(exe, args, ct);
        if (code != 0)
        {
            var reason = stderr.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "unknown error";
            throw new InvalidOperationException($"{exe} failed (exit {code}): {reason}");
        }
    }

    private static async Task<(int Code, string Stderr, string Stdout)> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {exe}");
        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await stderrTask, await stdoutTask);
    }
}
