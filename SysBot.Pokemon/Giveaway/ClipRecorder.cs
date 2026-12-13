using SysBot.Base;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SysBot.Pokemon.Giveaway;

/// <summary>
/// FORK ADDITION: Keeps a rolling recording of the SysDVR stream using ffmpeg, and saves the last N seconds
/// as an .mp4 when a trade finishes. No capture card needed: SysDVR streams the Switch screen over the network.
///
/// How it works: ffmpeg copies the stream (no re-encoding, so it is light on the PC) into 10-second pieces in a
/// buffer folder, reusing the same file names so the folder never grows. Saving a clip joins the newest pieces.
/// </summary>
public sealed class ClipRecorder : IDisposable
{
    private const int SegmentSeconds = 10;

    private readonly GiveawaySettings Settings;
    private readonly string BufferFolder;
    private readonly object Gate = new();
    private Process? Ffmpeg;
    private DateTime LastStartAttempt = DateTime.MinValue;

    public ClipRecorder(GiveawaySettings settings, string bufferFolder)
    {
        Settings = settings;
        BufferFolder = bufferFolder;
    }

    public bool IsRunning => Ffmpeg is { HasExited: false };

    /// <summary>Starts ffmpeg if it is not already running. Retries at most once a minute.</summary>
    public void EnsureRunning()
    {
        lock (Gate)
        {
            if (IsRunning || !Settings.RecordingEnabled)
                return;
            if (DateTime.Now - LastStartAttempt < TimeSpan.FromMinutes(1))
                return;
            LastStartAttempt = DateTime.Now;

            try
            {
                Directory.CreateDirectory(BufferFolder);
                foreach (var old in Directory.GetFiles(BufferFolder, "seg*.ts"))
                    File.Delete(old);

                // Keep enough pieces to cover the clip length plus one spare.
                var wrap = Math.Max(3, (Settings.ClipSeconds / SegmentSeconds) + 2);
                var args = $"-hide_banner -loglevel error -rtsp_transport tcp -i \"{Settings.SysDvrUrl}\" " +
                           $"-c copy -f segment -segment_time {SegmentSeconds} -segment_wrap {wrap} -reset_timestamps 1 " +
                           $"\"{Path.Combine(BufferFolder, "seg%03d.ts")}\"";
                Ffmpeg = Start(Settings.FfmpegPath, args);
                LogUtil.LogInfo($"Recording the Switch screen from {Settings.SysDvrUrl}.", "Giveaway");
            }
            catch (Exception ex)
            {
                LogUtil.LogError($"Could not start recording. Check the ffmpeg path and that SysDVR is in Simple network mode. ({ex.Message})", "Giveaway");
            }
        }
    }

    /// <summary>
    /// Saves the last <see cref="GiveawaySettings.ClipSeconds"/> seconds to an .mp4 in <paramref name="outputFile"/>.
    /// Waits a few seconds first so the end of the trade animation is included.
    /// </summary>
    public async Task<string?> SaveClipAsync(string outputFile, CancellationToken token = default)
    {
        if (!Settings.RecordingEnabled)
            return null;
        if (!IsRunning)
        {
            EnsureRunning();
            return null;
        }

        await Task.Delay(TimeSpan.FromSeconds(SegmentSeconds + 2), token).ConfigureAwait(false);

        // The piece being written right now is the newest; leave it out because it is incomplete.
        var pieces = new DirectoryInfo(BufferFolder).GetFiles("seg*.ts")
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .Skip(1)
            .Take(Math.Max(1, (int)Math.Ceiling(Settings.ClipSeconds / (double)SegmentSeconds)))
            .OrderBy(f => f.LastWriteTimeUtc)
            .ToList();
        if (pieces.Count == 0)
        {
            LogUtil.LogError("No video recorded yet. Is SysDVR streaming?", "Giveaway");
            return null;
        }

        var dir = Path.GetDirectoryName(outputFile)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $"_parts_{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            // Copy the pieces first, so ffmpeg can't overwrite them while we join them.
            var list = Path.Combine(temp, "list.txt");
            var lines = pieces.Select((p, i) =>
            {
                var copy = Path.Combine(temp, $"{i:D3}.ts");
                File.Copy(p.FullName, copy, true);
                return $"file '{copy.Replace("'", "'\\''")}'";
            });
            await File.WriteAllLinesAsync(list, lines, token).ConfigureAwait(false);

            var args = $"-hide_banner -loglevel error -y -f concat -safe 0 -i \"{list}\" -c copy -movflags +faststart \"{outputFile}\"";
            using var join = Start(Settings.FfmpegPath, args);
            await join.WaitForExitAsync(token).ConfigureAwait(false);
            if (join.ExitCode != 0 || !File.Exists(outputFile))
            {
                LogUtil.LogError($"Could not save the trade clip (ffmpeg exit code {join.ExitCode}).", "Giveaway");
                return null;
            }
            return outputFile;
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { /* leftover temp folder is harmless */ }
        }
    }

    private static Process Start(string exe, string args)
    {
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) LogUtil.LogInfo($"ffmpeg: {e.Data}", "Giveaway"); };
        p.Start();
        p.BeginErrorReadLine();
        p.BeginOutputReadLine();
        return p;
    }

    public void Dispose()
    {
        lock (Gate)
        {
            try
            {
                if (IsRunning)
                {
                    // Ask ffmpeg to stop cleanly, then make sure it is gone.
                    Ffmpeg!.StandardInput.Write('q');
                    Ffmpeg.StandardInput.Flush();
                    if (!Ffmpeg.WaitForExit(3000))
                        Ffmpeg.Kill(true);
                }
            }
            catch { /* already stopped */ }
            Ffmpeg?.Dispose();
            Ffmpeg = null;
        }
    }
}
