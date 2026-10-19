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

    // Like BuildVideoAsync but each scene can carry a narration track, with one shared music track
    // mixed under all scenes. Ports create_scene_with_audio + combine_videos.
    public async Task<string> BuildVideoWithAudioAsync(
        IReadOnlyList<(string Image, int Seconds, string? Voice)> scenes, string? musicPath, string workingDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workingDir);
        var clips = new List<string>();
        for (var i = 0; i < scenes.Count; i++)
        {
            var clip = Path.Combine(workingDir, $"clip_{i + 1}.mp4");
            await CreateSceneWithAudioAsync(scenes[i].Image, scenes[i].Voice, musicPath, clip, Math.Max(1, scenes[i].Seconds), ct: ct);
            clips.Add(clip);
        }

        var final = Path.Combine(workingDir, "final.mp4");
        if (clips.Count == 1)
            File.Copy(clips[0], final, overwrite: true);
        else
            await ConcatAsync(clips, final, ct);
        return final;
    }

    // Like BuildVideoWithAudioAsync but each scene carries its OWN music track (or none). Used by the
    // auto-narration/music path, where the model may score scenes individually. The existing per-scene
    // assembly (CreateSceneWithAudioAsync) already accepts a per-scene music path, so this just threads it.
    public async Task<string> BuildVideoWithAudioAsync(
        IReadOnlyList<(string Image, int Seconds, string? Voice, string? Music)> scenes, string workingDir, CancellationToken ct = default)
    {
        Directory.CreateDirectory(workingDir);
        var clips = new List<string>();
        for (var i = 0; i < scenes.Count; i++)
        {
            var clip = Path.Combine(workingDir, $"clip_{i + 1}.mp4");
            await CreateSceneWithAudioAsync(scenes[i].Image, scenes[i].Voice, scenes[i].Music, clip, Math.Max(1, scenes[i].Seconds), ct: ct);
            clips.Add(clip);
        }

        var final = Path.Combine(workingDir, "final.mp4");
        if (clips.Count == 1)
            File.Copy(clips[0], final, overwrite: true);
        else
            await ConcatAsync(clips, final, ct);
        return final;
    }

    // Port of create_scene_with_audio: hold the image for max(sceneDuration, voice+1.5)s, build the
    // audio (voice+music / music / voice) with the same fades/delays/volumes, then mux. No audio -> silent clip.
    public async Task CreateSceneWithAudioAsync(string imagePath, string? voicePath, string? musicPath, string outputPath, int sceneDuration, int fps = 24, CancellationToken ct = default)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        const double silenceBefore = 0.5;
        var hasVoice = !string.IsNullOrEmpty(voicePath) && File.Exists(voicePath);
        var hasMusic = !string.IsNullOrEmpty(musicPath) && File.Exists(musicPath);

        var voiceDuration = hasVoice ? await ProbeDurationAsync(voicePath!, ct) : 0;
        var totalDuration = Math.Max(sceneDuration, voiceDuration + silenceBefore + 1);

        var dir = Path.GetDirectoryName(outputPath)!;
        var tempVideo = Path.Combine(dir, "temp_" + Path.GetFileName(outputPath));
        var tempAudio = Path.Combine(dir, "temp_audio_" + Path.GetFileName(outputPath) + ".wav");

        await RunCheckedAsync("ffmpeg",
            ["-nostdin", "-y", "-loop", "1", "-i", imagePath, "-c:v", "libx264",
             "-t", totalDuration.ToString(inv), "-pix_fmt", "yuv420p", "-r", fps.ToString(), tempVideo], ct);

        var delayMs = ((int)(silenceBefore * 1000)).ToString();
        var fadeOutStart = (totalDuration - 1.0).ToString(inv);
        if (hasVoice && hasMusic)
        {
            var filter =
                $"[0:a]afade=t=in:st=0:d=1,afade=t=out:st={fadeOutStart}:d=1,volume=0.15[music];" +
                $"[1:a]adelay={delayMs}|{delayMs}[voice];" +
                "[music][voice]amix=inputs=2:duration=longest";
            await RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-i", musicPath!, "-i", voicePath!, "-filter_complex", filter, tempAudio], ct);
        }
        else if (hasMusic)
        {
            await RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-i", musicPath!, "-af",
                $"afade=t=in:st=0:d=1,afade=t=out:st={fadeOutStart}:d=1,volume=0.25", tempAudio], ct);
        }
        else if (hasVoice)
        {
            await RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-i", voicePath!, "-af", $"adelay={delayMs}|{delayMs}", tempAudio], ct);
        }

        if (File.Exists(tempAudio))
        {
            await RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-i", tempVideo, "-i", tempAudio, "-c:v", "copy", "-c:a", "aac", "-shortest", outputPath], ct);
            try { File.Delete(tempVideo); File.Delete(tempAudio); } catch { /* best effort */ }
        }
        else
        {
            File.Move(tempVideo, outputPath, overwrite: true);
        }
    }

    // Concatenate per-line narration clips (different speakers) into one scene dialogue track, with a
    // short silence between turns. Each input is normalized (44.1k mono, fltp) so the concat filter
    // accepts clips from different voices/codecs. Returns the output path, or null if no usable inputs.
    // Used by the multi-narrator path; the combined track is then fed to CreateSceneWithAudioAsync as the
    // scene's voice (which stretches the scene to fit it and mixes any music under it).
    public async Task<string?> CombineDialogueAsync(IReadOnlyList<string> linePaths, string outputPath, double gapSeconds = 0.35, CancellationToken ct = default)
    {
        var lines = linePaths.Where(p => !string.IsNullOrEmpty(p) && File.Exists(p)).ToList();
        if (lines.Count == 0) return null;
        if (lines.Count == 1) { File.Copy(lines[0], outputPath, overwrite: true); return outputPath; }

        var dir = Path.GetDirectoryName(outputPath)!;
        var gap = Path.Combine(dir, $"gap_{Guid.NewGuid():N}.wav");
        await SynthSilenceAsync(gapSeconds, gap, ct);

        // line0, gap, line1, gap, …, lineN
        var inputs = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            inputs.Add(lines[i]);
            if (i < lines.Count - 1) inputs.Add(gap);
        }

        var args = new List<string> { "-nostdin", "-y" };
        foreach (var f in inputs) { args.Add("-i"); args.Add(f); }
        var filter = new System.Text.StringBuilder();
        for (var i = 0; i < inputs.Count; i++)
            filter.Append($"[{i}:a]aformat=sample_fmts=fltp:sample_rates=44100:channel_layouts=mono[a{i}];");
        for (var i = 0; i < inputs.Count; i++) filter.Append($"[a{i}]");
        filter.Append($"concat=n={inputs.Count}:v=0:a=1[out]");
        args.Add("-filter_complex"); args.Add(filter.ToString());
        args.Add("-map"); args.Add("[out]");
        args.Add(outputPath);

        try { await RunCheckedAsync("ffmpeg", args, ct); }
        finally { try { File.Delete(gap); } catch { /* best effort */ } }
        return File.Exists(outputPath) ? outputPath : null;
    }

    public async Task<double> ProbeDurationAsync(string path, CancellationToken ct = default)
    {
        try
        {
            var (code, _, stdout) = await RunAsync("ffprobe",
                ["-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", path], ct);
            return code == 0 && double.TryParse(stdout.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : 0;
        }
        catch { return 0; }
    }

    // A silent wav of the given length (used to exercise the audio-mux path without external APIs).
    public Task SynthSilenceAsync(double seconds, string outputPath, CancellationToken ct = default)
        => RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=mono",
            "-t", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture), outputPath], ct);

    public async Task<bool> HasAudioStreamAsync(string path, CancellationToken ct = default)
    {
        var (code, _, stdout) = await RunAsync("ffprobe",
            ["-v", "error", "-select_streams", "a", "-show_entries", "stream=codec_type", "-of", "csv=p=0", path], ct);
        return code == 0 && stdout.Contains("audio", StringComparison.OrdinalIgnoreCase);
    }

    // Boost volume 25% and move the moov atom to the front (+faststart) so browsers can play the
    // video over progressive HTTP (ports the finalize step in dream2img_actual.php). No audio -> just
    // faststart. Returns the finalized path, or the original on failure.
    public async Task<string> FinalizeAsync(string inputPath, CancellationToken ct = default)
    {
        var output = Path.Combine(Path.GetDirectoryName(inputPath)!, "final_" + Path.GetFileName(inputPath));
        try
        {
            if (await HasAudioStreamAsync(inputPath, ct))
                await RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-i", inputPath, "-c:v", "copy", "-filter:a", "volume=1.25,alimiter", "-movflags", "+faststart", output], ct);
            else
                await RunCheckedAsync("ffmpeg", ["-nostdin", "-y", "-i", inputPath, "-c", "copy", "-movflags", "+faststart", output], ct);
            return output;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "finalize failed; using original video");
            return inputPath;
        }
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
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // On cancel (e.g. the user hit Stop) kill the ffmpeg process instead of orphaning it.
            try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            throw;
        }
        return (process.ExitCode, await stderrTask, await stdoutTask);
    }
}
