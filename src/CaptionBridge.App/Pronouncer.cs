using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Media;
using System.Speech.Synthesis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CaptionBridge.App;

/// <summary>
/// Reads English words and sentences aloud. Uses Piper (offline neural voice, tools\piper next to the exe,
/// fetched by tools\GetPiper.ps1) when it is there, otherwise an English voice built into Windows.
/// Each call stops whatever is still being read.
/// </summary>
public static class Pronouncer
{
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Dictionary<string, string> Cache = new(); // text → wav made by Piper this session
    private static readonly SoundPlayer Player = new();
    private static Process? _piper;
    private static bool _piperBroken;
    private static SpeechSynthesizer? _sapi;
    private static int _version; // bumped by every Speak/Stop: a slow synthesis that is no longer wanted is not played

    private static string PiperDir => Path.Combine(AppContext.BaseDirectory, "tools", "piper");
    private static string WavDir => Path.Combine(Path.GetTempPath(), "CaptionBridge-speech");

    /// <summary>Reads <paramref name="text"/> aloud; returns an error message, or null when it played.</summary>
    public static async Task<string?> SpeakAsync(string text)
    {
        text = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); // one line for Piper
        if (text.Length == 0) return null;
        var version = Interlocked.Increment(ref _version);
        StopPlayback();

        var wav = await SynthesizeAsync(text);
        if (version != Volatile.Read(ref _version)) return null; // another word was clicked meanwhile
        try
        {
            if (wav != null)
            {
                Player.SoundLocation = wav;
                Player.Play();
                return null;
            }
            var sapi = Sapi();
            if (sapi == null)
                return "Không phát âm được: chưa có Piper (tools\\GetPiper.ps1) và Windows chưa có giọng đọc tiếng Anh.";
            sapi.SpeakAsync(text);
            return null;
        }
        catch (Exception ex)
        {
            return $"Không phát âm được: {ex.Message}";
        }
    }

    /// <summary>Starts Piper in the background so the first word plays without the model-loading delay.</summary>
    public static void Warm() => _ = Task.Run(async () =>
    {
        if (_piperBroken) return;
        await Gate.WaitAsync();
        try { Piper(); } finally { Gate.Release(); }
    });

    public static void Stop()
    {
        Interlocked.Increment(ref _version);
        StopPlayback();
    }

    public static void Dispose()
    {
        Stop();
        try
        {
            if (_piper is { HasExited: false } p) p.Kill();
            _piper?.Dispose();
            _sapi?.Dispose();
        }
        catch (Exception) { }
        _piper = null;
        _sapi = null;
    }

    private static void StopPlayback()
    {
        try
        {
            Player.Stop();
            _sapi?.SpeakAsyncCancelAll();
        }
        catch (Exception) { }
    }

    /// <summary>Makes a wav of <paramref name="text"/> with Piper; null when Piper is missing or fails.</summary>
    private static async Task<string?> SynthesizeAsync(string text)
    {
        if (_piperBroken) return null;
        await Gate.WaitAsync();
        try
        {
            if (Cache.TryGetValue(text, out var cached) && File.Exists(cached)) return cached;
            var piper = Piper();
            if (piper == null) return null;

            // Piper reads one line per utterance from stdin and prints the path of the wav it wrote.
            await piper.StandardInput.WriteLineAsync(text);
            await piper.StandardInput.FlushAsync();
            var line = await piper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            if (string.IsNullOrWhiteSpace(line) || !File.Exists(line.Trim())) throw new IOException("Piper made no audio.");
            return Cache[text] = line.Trim();
        }
        catch (Exception)
        {
            // Restart Piper next time; after a failed start, stay on the Windows voice.
            try { _piper?.Kill(); } catch (Exception) { }
            _piper?.Dispose();
            _piper = null;
            return null;
        }
        finally
        {
            Gate.Release();
        }
    }

    private static Process? Piper()
    {
        if (_piper is { HasExited: false }) return _piper;
        var exe = Path.Combine(PiperDir, "piper.exe");
        var model = Directory.Exists(Path.Combine(PiperDir, "voices"))
            ? Directory.GetFiles(Path.Combine(PiperDir, "voices"), "*.onnx").OrderBy(f => f).FirstOrDefault()
            : null;
        if (!File.Exists(exe) || model == null)
        {
            _piperBroken = true;
            return null;
        }

        Directory.CreateDirectory(WavDir);
        foreach (var old in Directory.GetFiles(WavDir, "*.wav"))
            if (!Cache.ContainsValue(old)) try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }

        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = PiperDir,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var arg in new[] { "--model", model, "--output_dir", WavDir, "--length_scale", "1.1", "--quiet" })
            start.ArgumentList.Add(arg);
        try
        {
            var p = Process.Start(start) ?? throw new IOException("Piper did not start.");
            p.ErrorDataReceived += (_, _) => { }; // drain stderr so Piper never blocks on it
            p.BeginErrorReadLine();
            return _piper = p;
        }
        catch (Exception)
        {
            _piperBroken = true;
            return null;
        }
    }

    private static SpeechSynthesizer? Sapi()
    {
        if (_sapi != null) return _sapi;
        var synth = new SpeechSynthesizer();
        var english = synth.GetInstalledVoices()
            .Where(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "en")
            .OrderByDescending(v => v.VoiceInfo.Culture.Name == "en-US")
            .ThenByDescending(v => v.VoiceInfo.Gender == VoiceGender.Female)
            .FirstOrDefault();
        if (english == null)
        {
            synth.Dispose();
            return null;
        }
        synth.SelectVoice(english.VoiceInfo.Name);
        synth.Rate = -1; // a little slower than normal, for learners
        synth.SetOutputToDefaultAudioDevice();
        return _sapi = synth;
    }
}
