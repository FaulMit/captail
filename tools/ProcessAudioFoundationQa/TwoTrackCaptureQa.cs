using Captail;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.IO;
using System.Diagnostics;
using System.Text.Json;

namespace ProcessAudioFoundationQa;

internal static class TwoTrackCaptureQa
{
    internal static void Run(string output)
    {
        output = Path.GetFullPath(output);
        Directory.CreateDirectory(output);
        var app = new System.Windows.Application();
        app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Captail;component/Languages/Strings.en.xaml"),
        });
        DirectoryInfo? repository = new(AppContext.BaseDirectory);
        while (repository is not null && !File.Exists(Path.Combine(repository.FullName, "Captail.sln")))
            repository = repository.Parent;
        var ffmpeg = new FfmpegAdapter(repository is null
            ? null : Path.Combine(repository.FullName, "runtime", "ffmpeg"));
        var results = new List<object>();
        foreach (string codec in new[] { "aac", "opus" })
        foreach (string source in new[] { "desktop", "game" })
        {
            var config = new Config
            {
                CaptureMode = "recording", CaptureSource = source,
                RecordingResolution = "720p", FrameRate = 30, BitrateMbps = 5,
                Codec = "h264", AudioCodec = codec, CaptureSystemAudio = true,
                CaptureMicrophone = true, SeparateAudioTracks = true,
                MicrophoneVolume = 0,
                OutputDirectory = Path.Combine(output, $"{codec}-{source}"),
            };
            config.Normalize();
            string path;
            using (var engine = new ObsReplayEngine(config, windowsGraphicsCaptureReady: false))
            {
                engine.Start();
                if (engine.RequiresProcessAudioMonitoring)
                    throw new InvalidOperationException("Separate mode requested process audio monitoring.");
                path = engine.RecordingPath;
                using var tone = new WaveOutEvent();
                tone.Init(new SignalGenerator(48000, 2)
                {
                    Frequency = 997, Gain = 0.05, Type = SignalGeneratorType.Sin,
                });
                tone.Play();
                Thread.Sleep(3500);
            }
            var tracks = ffmpeg.ReadAudioTracksAsync(path).GetAwaiter().GetResult();
            string[] expected = ["System / Game", "Microphone"];
            if (tracks.Count != 2 || !tracks.Select(track => track.Title).SequenceEqual(expected))
                throw new InvalidOperationException($"Unexpected separate track layout: {JsonSerializer.Serialize(tracks)}");
            string executable = Path.Combine(repository?.FullName ?? AppContext.BaseDirectory,
                repository is null ? "ffmpeg" : "runtime/ffmpeg", "ffmpeg.exe");
            double systemRms = ReadRms(executable, path, 0);
            double microphoneRms = ReadRms(executable, path, 1);
            if (systemRms <= 0.0001 || microphoneRms >= 0.000001)
                throw new InvalidOperationException($"Separate mixer isolation failed: system={systemRms}, muted microphone={microphoneRms}");
            results.Add(new { Path = path, Codec = codec, Source = source, Tracks = tracks, SystemRms = systemRms, MicrophoneRms = microphoneRms });
            Console.WriteLine($"TWO_TRACK_CAPTURE PASS {codec}/{source}: {path}");
        }
        File.WriteAllText(Path.Combine(output, "capture.json"), JsonSerializer.Serialize(results));
    }

    private static double ReadRms(string ffmpeg, string path, int track)
    {
        var start = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "-v", "error", "-i", path, "-map", $"0:a:{track}",
                     "-f", "f32le", "-ac", "1", "-ar", "48000", "-" })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg did not start.");
        Task<string> error = process.StandardError.ReadToEndAsync();
        using var decoded = new MemoryStream();
        process.StandardOutput.BaseStream.CopyTo(decoded);
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(error.GetAwaiter().GetResult());
        byte[] samples = decoded.ToArray();
        if (samples.Length == 0)
            throw new InvalidOperationException("Recorded audio decoded to no samples.");
        double squares = 0;
        for (int offset = 0; offset < samples.Length; offset += sizeof(float))
        {
            float value = BitConverter.ToSingle(samples, offset);
            squares += value * value;
        }
        return Math.Sqrt(squares / (samples.Length / sizeof(float)));
    }
}
